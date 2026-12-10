using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Choreography.StageManager;
using Puppeteer;
using Puppeteer.EventSourcing;

namespace Choreography.Transport.Iroh
{
    // Stage transport over iroh: QUIC connections dialed by public key, with
    // hole punching and relay fallback provided by the iroh network.
    //
    // Handshake, per invitation:
    //
    //   1. Inviter: CreateInvitationAsync(purpose) -> Address
    //      iroh://{ticket}/{purpose}/{nonce}. The ticket is the inviter's own
    //      dialing information; the nonce is fresh per invitation.
    //   2. Inviter: WaitForConnectionAsync registers the nonce as pending and
    //      makes sure the accept loop is running.
    //   3. Joiner: AcceptInvitationAsync dials the ticket (or reuses the pooled
    //      connection to that EndpointId), opens a bidirectional stream, writes
    //      the StreamHello (purpose, nonce, its PerformerId) and reads one ack
    //      byte.
    //   4. Inviter: the accept loop hands each inbound connection to a thread
    //      that accepts streams on it; each stream's hello is matched against
    //      the pending nonces. Match: ack Accepted, both sides wrap the stream in
    //      an IrohChannel. No match: ack Rejected and the stream is dropped.
    //
    // One connection per peer pair per direction: the joiner opens one stream per
    // ChannelPurpose on the same connection, so Coordination, Replication, Command
    // and Usher between two Stages share one hole-punched path; the tell bus
    // (IrohMessageBroker) is one more stream on that same connection. The inviter
    // never dials back on an inbound connection: the FFI does not expose the
    // remote's authenticated EndpointId, and pooling an inbound connection under
    // the EndpointId its hello claims would let any peer that knows a public key
    // hijack the streams meant for its owner. So when roles reverse (the former
    // joiner invites), a second connection is opened in the other direction.
    //
    // Not resumable: IResumableTransport is deliberately not implemented. Relays
    // are stateless forwarders, nothing is stored for an absent peer, so the
    // contract "reopen without re-handshake after a process death" cannot be
    // honoured; Stage.ResumeChannelAsync returns null and the host pairs again.
    public sealed class IrohTransport : IStageManagerTransport, IAsyncDisposable
    {
        // Application protocol name negotiated in the QUIC handshake. Any other
        // ALPN reaching this endpoint is refused before a stream ever opens.
        public const string Alpn = "puppeteer-stage/1";
        private static readonly byte[] AlpnBytes = Encoding.ASCII.GetBytes(Alpn);

        private readonly PerformerId localId;
        private readonly IrohTransportOptions options;
        private readonly IPuppeteerLogger logger;
        private readonly SemaphoreSlim startupLock = new SemaphoreSlim(1, 1);
        private readonly object acceptGate = new object();
        private readonly ConcurrentDictionary<Guid, PendingStream> pending = new();
        // Remote EndpointId -> the dial that produced (or is producing) the pooled
        // connection. Populated under dialGate so a burst of AcceptInvitationAsync
        // calls for the four purposes dials exactly once.
        private readonly ConcurrentDictionary<string, Task<IrohConnection>> outbound = new(StringComparer.Ordinal);
        private readonly object dialGate = new object();
        private readonly ConcurrentDictionary<IrohConnection, Thread> inbound = new();
        private IrohEndpoint endpoint;
        private Thread acceptThread;
        private volatile bool disposing;

        public IrohTransport(PerformerId localId, IrohTransportOptions options)
            : this(localId, options, new ConsoleLogger())
        {
        }

        public IrohTransport(PerformerId localId, IrohTransportOptions options, IPuppeteerLogger logger)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (logger == null) throw new ArgumentNullException(nameof(logger));
            options.Validate();
            this.localId = localId;
            this.options = options;
            this.logger = logger;
        }

        internal IPuppeteerLogger Logger => logger;
        internal IrohTransportOptions Options => options;
        internal PerformerId LocalId => localId;

        // Base32 public key of the local endpoint. Available once the endpoint is
        // bound (StartAsync, or the first invitation issued or accepted).
        public string LocalEndpointId
        {
            get
            {
                IrohEndpoint bound = endpoint;
                if (bound == null) throw new InvalidOperationException("The transport has not started; call StartAsync first");
                return bound.EndpointId;
            }
        }

        // The local endpoint's full dialing information as of the last refresh:
        // EndpointId, relay URL and direct addresses. What a peer without DNS
        // discovery needs to dial us.
        public string LocalTicket
        {
            get
            {
                IrohEndpoint bound = endpoint;
                if (bound == null) throw new InvalidOperationException("The transport has not started; call StartAsync first");
                return bound.Ticket;
            }
        }

        // Number of connections this side dialed and keeps pooled by peer, and of
        // connections peers dialed to us. Diagnostics and tests: the invariant
        // "four purposes, one connection" is observed through them.
        internal int OutboundConnectionCount => outbound.Count;
        internal int InboundConnectionCount => inbound.Count;

        // An invitation both peers can construct on their own, without the inviter
        // ever issuing it: the ticket names the inviter's EndpointId only, and the
        // nonce is whatever the two sides agreed on (or derived from their two
        // identities). The inviter waits on it with WaitForConnectionAsync, the
        // joiner dials it with AcceptInvitationAsync; both endpoints must run with
        // UseDnsDiscovery so the EndpointId resolves. Where the Usher flow hands a
        // freshly issued ticket over a QR, this is how two Stages that already
        // know each other's identity meet again.
        public static ConnectionInvitation CreateRendezvousInvitation(PerformerId inviterId, string inviterEndpointId,
            ChannelPurpose purpose, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(inviterEndpointId)) throw new ArgumentNullException(nameof(inviterEndpointId));
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));

            string ticket = IrohEndpointIdentity.TicketOf(inviterEndpointId);
            return new ConnectionInvitation(inviterId, purpose, IrohInvitationAddress.Format(ticket, purpose, nonce));
        }

        // Binds the endpoint (and waits for a home relay when the relay is on).
        // Idempotent; the other operations call it on demand, so a host may skip
        // it and pay the bind on the first invitation instead.
        public Task StartAsync(CancellationToken ct = default)
        {
            return EnsureStartedAsync(ct);
        }

        private async Task EnsureStartedAsync(CancellationToken ct = default)
        {
            if (endpoint != null) return;
            await startupLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (endpoint != null) return;
                if (disposing) throw new ObjectDisposedException(nameof(IrohTransport));
                endpoint = await Task.Run(() => IrohEndpoint.Bind(options, AlpnBytes, logger), ct).ConfigureAwait(false);
            }
            finally
            {
                startupLock.Release();
            }
        }

        public async Task<ConnectionInvitation> CreateInvitationAsync(ChannelPurpose purpose)
        {
            string ticket = await RefreshTicketAsync().ConfigureAwait(false);
            string address = IrohInvitationAddress.Format(ticket, purpose, Guid.NewGuid());
            return new ConnectionInvitation(localId, purpose, address);
        }

        // Re-reads the ticket: the direct addresses follow the host's network, and
        // a stale one only costs the joiner a relay hop, but a fresh one costs
        // nothing.
        internal async Task<string> RefreshTicketAsync()
        {
            await EnsureStartedAsync().ConfigureAwait(false);
            return await Task.Run(() => endpoint.RefreshTicket()).ConfigureAwait(false);
        }

        public async Task<IStageManagerChannel> AcceptInvitationAsync(ConnectionInvitation invitation)
        {
            if (invitation == null) throw new ArgumentNullException(nameof(invitation));
            IrohInvitationAddress address = IrohInvitationAddress.Parse(invitation.Address);
            if (address.Purpose != IrohStreamPurpose.Of(invitation.Purpose))
                throw new ArgumentException("The invitation's purpose does not match the purpose encoded in its address", nameof(invitation));

            IrohStream stream = await OpenStreamAsync(address).ConfigureAwait(false);
            var channel = new IrohChannel(invitation.InviterId, invitation.Purpose, stream, options, logger);
            channel.Start();
            return channel;
        }

        // Dials the address's ticket (reusing the pooled connection to that
        // EndpointId), opens a stream and runs the hello/ack exchange. The stream
        // is handed over accepted, with nothing but the ack consumed from it.
        internal async Task<IrohStream> OpenStreamAsync(IrohInvitationAddress address)
        {
            await EnsureStartedAsync().ConfigureAwait(false);

            string remoteEndpointId = IrohEndpoint.EndpointIdOfTicket(address.Ticket);
            IrohConnection connection = await GetOrDialAsync(remoteEndpointId, address.Ticket).ConfigureAwait(false);
            IrohStream stream;
            try
            {
                stream = await Task.Run(() => connection.OpenBi()).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                // The pooled connection died since its last use (peer restarted,
                // network changed). Evict it and dial once more before failing.
                logger.Debug($"[IrohTransport] Pooled connection to {remoteEndpointId} is gone ({ex.Message}); redialing");
                EvictOutbound(remoteEndpointId);
                connection = await GetOrDialAsync(remoteEndpointId, address.Ticket).ConfigureAwait(false);
                stream = await Task.Run(() => connection.OpenBi()).ConfigureAwait(false);
            }

            byte ack;
            try
            {
                ack = await Task.Run(() =>
                {
                    stream.Write(StreamHello.Encode(address.Purpose, address.Nonce, localId), options.SendTimeout);
                    byte[] reply = new byte[1];
                    IrohFraming.ReadExactOrThrow(stream, reply, options.HandshakeTimeout);
                    return reply[0];
                }).ConfigureAwait(false);
            }
            catch
            {
                stream.Dispose();
                throw;
            }

            if (ack != StreamHello.Accepted)
            {
                stream.Dispose();
                throw new InvalidOperationException(
                    "The inviter rejected the invitation: nobody is waiting on its nonce (expired, consumed, or never issued)");
            }
            return stream;
        }

        private async Task<IrohConnection> GetOrDialAsync(string remoteEndpointId, string ticket)
        {
            Task<IrohConnection> dial;
            lock (dialGate)
            {
                if (!outbound.TryGetValue(remoteEndpointId, out dial))
                {
                    dial = Task.Run(() => endpoint.Connect(ticket));
                    outbound[remoteEndpointId] = dial;
                }
            }
            try
            {
                return await dial.ConfigureAwait(false);
            }
            catch
            {
                outbound.TryRemove(remoteEndpointId, out _);
                throw;
            }
        }

        private void EvictOutbound(string remoteEndpointId)
        {
            Task<IrohConnection> dial;
            lock (dialGate)
            {
                if (!outbound.TryRemove(remoteEndpointId, out dial)) return;
            }
            if (dial.Status == TaskStatus.RanToCompletion)
                dial.Result.Close();
        }

        public async Task<IStageManagerChannel> WaitForConnectionAsync(ConnectionInvitation invitation, CancellationToken ct)
        {
            if (invitation == null) throw new ArgumentNullException(nameof(invitation));
            IrohInvitationAddress address = IrohInvitationAddress.Parse(invitation.Address);

            (IrohStream stream, PerformerId peerId) = await WaitForStreamAsync(address.Purpose, address.Nonce, ct).ConfigureAwait(false);
            var channel = new IrohChannel(peerId, IrohStreamPurpose.ToChannelPurpose(address.Purpose), stream, options, logger);
            channel.Start();
            return channel;
        }

        // Registers the nonce and waits for a peer's stream whose hello names it
        // with this purpose. Returns the accepted stream and the PerformerId the
        // peer asserted in its hello.
        internal async Task<(IrohStream Stream, PerformerId PeerId)> WaitForStreamAsync(byte purpose, Guid nonce, CancellationToken ct)
        {
            await EnsureStartedAsync(ct).ConfigureAwait(false);

            var entry = new PendingStream(purpose);
            if (!pending.TryAdd(nonce, entry))
                throw new InvalidOperationException("Already waiting for a connection on this invitation");
            EnsureAcceptLoop();

            using CancellationTokenRegistration registration = ct.Register(() =>
            {
                if (pending.TryRemove(nonce, out PendingStream removed))
                    removed.Completion.TrySetCanceled(ct);
            });
            return await entry.Completion.Task.ConfigureAwait(false);
        }

        private void EnsureAcceptLoop()
        {
            lock (acceptGate)
            {
                if (acceptThread != null) return;
                acceptThread = new Thread(AcceptLoop)
                {
                    IsBackground = true,
                    Name = "iroh-accept"
                };
                acceptThread.Start();
            }
        }

        // Owns the endpoint's Accept for the transport's life. Each accepted
        // connection gets its own thread for stream acceptance, because both
        // calls block and neither can be interrupted.
        private void AcceptLoop()
        {
            int consecutiveFailures = 0;
            while (!disposing)
            {
                IrohConnection connection = endpoint.Accept();
                if (connection == null)
                {
                    if (disposing) break;
                    // Unsolicited datagrams and ALPN mismatches surface here and
                    // are harmless; a dead endpoint would surface as an endless
                    // run of them, so the loop backs off and eventually stops.
                    if (++consecutiveFailures > 50)
                    {
                        logger.Debug("[IrohTransport] Accept loop stopping after repeated failures");
                        break;
                    }
                    Thread.Sleep(100);
                    continue;
                }
                consecutiveFailures = 0;
                if (disposing)
                {
                    // The wake-up dial from DisposeAsync, or a late peer.
                    connection.Release();
                    break;
                }
                var streams = new Thread(() => InboundStreamLoop(connection))
                {
                    IsBackground = true,
                    Name = "iroh-accept-bi"
                };
                inbound[connection] = streams;
                streams.Start();
            }
        }

        private void InboundStreamLoop(IrohConnection connection)
        {
            try
            {
                while (true)
                {
                    IrohStream stream = connection.AcceptBi();
                    if (stream == null) break;
                    _ = Task.Run(() => HandleInboundStream(stream));
                }
            }
            finally
            {
                // The peer closed the connection or the endpoint shut down. This
                // thread is the sole owner of the connection Box and AcceptBi has
                // returned, so this is the one place it may be released.
                inbound.TryRemove(connection, out _);
                connection.Release();
            }
        }

        private void HandleInboundStream(IrohStream stream)
        {
            try
            {
                byte[] hello = new byte[StreamHello.Length];
                IrohFraming.ReadExactOrThrow(stream, hello, options.HandshakeTimeout);
                (byte purpose, Guid nonce, PerformerId peerId) = StreamHello.Decode(hello);

                if (pending.TryGetValue(nonce, out PendingStream entry) && entry.Purpose == purpose
                    && pending.TryRemove(nonce, out entry))
                {
                    stream.Write(new[] { StreamHello.Accepted }, options.SendTimeout);
                    if (!entry.Completion.TrySetResult((stream, peerId)))
                    {
                        // Cancelled between the lookup and the completion.
                        stream.Finish();
                        stream.Dispose();
                    }
                    return;
                }

                logger.Debug($"[IrohTransport] Rejected a stream for purpose {purpose} from {peerId}: no pending invitation for its nonce");
                stream.Write(new[] { StreamHello.Rejected }, options.SendTimeout);
                stream.Finish();
                stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                logger.Debug($"[IrohTransport] Inbound stream handshake failed: {ex.Message}");
                stream.Dispose();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposing) return;
            disposing = true;

            foreach (Guid nonce in pending.Keys)
            {
                if (pending.TryRemove(nonce, out PendingStream entry))
                    entry.Completion.TrySetException(new ObjectDisposedException(nameof(IrohTransport)));
            }

            IrohEndpoint bound = endpoint;
            if (bound == null) return;

            await Task.Run(() =>
            {
                // Connections this side dialed: closing them makes every stream
                // reader on them observe the closure and unwind on its own.
                foreach (string remote in outbound.Keys)
                    EvictOutbound(remote);

                // The accept loop can only be released by a connection arriving.
                Thread accepting = acceptThread;
                if (accepting != null && accepting.IsAlive)
                {
                    IrohEndpoint.WakeAcceptLoop(bound.RefreshTicket(), AlpnBytes, logger);
                    if (!accepting.Join(TimeSpan.FromSeconds(10)))
                        logger.Debug("[IrohTransport] Accept loop did not exit; skipping endpoint close to avoid blocking forever");
                    else
                        bound.Close();
                }
                else
                {
                    bound.Close();
                }

                // Inbound connections were closed by the endpoint; their owner
                // threads release them as AcceptBi returns.
                foreach (Thread owner in inbound.Values)
                    owner.Join(TimeSpan.FromSeconds(5));
            }).ConfigureAwait(false);

            startupLock.Dispose();
        }

        private sealed class PendingStream
        {
            internal byte Purpose { get; }
            internal TaskCompletionSource<(IrohStream Stream, PerformerId PeerId)> Completion { get; } =
                new TaskCompletionSource<(IrohStream, PerformerId)>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal PendingStream(byte purpose)
            {
                Purpose = purpose;
            }
        }
    }
}
