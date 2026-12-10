using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Choreography.StageManager;
using Puppeteer;
using Puppeteer.EventSourcing;

namespace Choreography.Transport.Mqtt
{
    // Stage transport over an MQTT 5 broker: store-and-forward with persistent
    // sessions, encrypted end to end between the two Stages.
    //
    // Handshake, per invitation:
    //
    //   1. Inviter: CreateInvitationAsync(purpose) mints a channel nonce and an
    //      X25519 key pair, subscribes {root}/{nonce}/i and publishes the
    //      Address mqtt://broker/{root}/{nonce}/{purpose}/{inviterKey}.
    //   2. Joiner: AcceptInvitationAsync mints its own key pair, derives the
    //      channel keys from the inviter's public key, subscribes
    //      {root}/{nonce}/j, publishes its hello on {root}/{nonce}/i and returns
    //      a channel AT ONCE: it can already send, the broker keeps the frames
    //      until the inviter reads them. No round trip, so the inviter may be
    //      offline.
    //   3. Inviter: the hello arrives on its topic (now, or when it next
    //      connects), it derives the same keys from the joiner's public key and
    //      the channel is up. WaitForConnectionAsync completes with it.
    //
    // Resume (IResumableTransport): the two topics, the two keys and the broker
    // are persisted per (peer, purpose) when the channel is established. After a
    // process death, ResumeChannelAsync rebuilds the channel from that record
    // and re-subscribes; the broker session, which outlived the process, hands
    // over everything the peer published meanwhile. Unilateral: the peer does
    // nothing.
    //
    // What the broker sees: topics (a random nonce per channel, no identities),
    // hashed client ids, ciphertext, and timing. What it does not see: any frame.
    public sealed class MqttStageManagerTransport : IStageManagerTransport, IResumableTransport, IAsyncDisposable
    {
        private readonly PerformerId localId;
        private readonly MqttTransportOptions options;
        private readonly IPuppeteerLogger logger;
        private readonly MqttConnection connection;
        private readonly MqttChannelStore store;
        private readonly ConcurrentDictionary<Guid, PendingInvitation> pending = new();
        private readonly ConcurrentDictionary<MqttChannel, byte> channels = new();
        private volatile bool disposed;

        public MqttStageManagerTransport(PerformerId localId, MqttTransportOptions options)
            : this(localId, options, new ConsoleLogger())
        {
        }

        public MqttStageManagerTransport(PerformerId localId, MqttTransportOptions options, IPuppeteerLogger logger)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (logger == null) throw new ArgumentNullException(nameof(logger));
            options.Validate();
            this.localId = localId;
            this.options = options;
            this.logger = logger;
            connection = new MqttConnection(localId, options, logger);
            store = options.HasPersistence ? new MqttChannelStore(options.PersistenceDirectory) : MqttChannelStore.Disabled;
        }

        internal MqttConnection Connection => connection;
        internal IPuppeteerLogger Logger => logger;
        internal MqttTransportOptions Options => options;

        // The client id the broker sees for this Stage.
        public string ClientId => connection.ClientId;

        // Connects to the configured broker. Idempotent; the other operations
        // connect on demand.
        public Task StartAsync(CancellationToken ct = default)
        {
            ThrowIfDisposed();
            return connection.EnsureConnectedAsync(ct);
        }

        public async Task<ConnectionInvitation> CreateInvitationAsync(ChannelPurpose purpose)
        {
            ThrowIfDisposed();
            if (!options.HasBroker)
                throw new InvalidOperationException("BrokerHost is required to issue invitations; a transport without one can only accept them");

            Guid nonce = Guid.NewGuid();
            (byte[] publicKey, byte[] privateKey) = ChannelCipher.GenerateKeyPair();
            var entry = new PendingInvitation(purpose, publicKey, privateKey);
            pending[nonce] = entry;
            store.SavePending(nonce, new MqttChannelStore.PendingRecord { Purpose = purpose, PublicKey = publicKey, PrivateKey = privateKey });

            // Subscribe now so a hello that arrives before WaitForConnectionAsync
            // is queued by the broker rather than lost.
            string inbound = MqttWire.ToInviter(options.TopicRoot, nonce);
            await connection.SubscribeAsync(inbound, payload => OnInviterTopic(nonce, payload), CancellationToken.None).ConfigureAwait(false);

            var address = new MqttInvitationAddress(connection.Broker, options.TopicRoot, nonce, purpose, publicKey);
            return new ConnectionInvitation(localId, purpose, address.Format());
        }

        public async Task<IStageManagerChannel> WaitForConnectionAsync(ConnectionInvitation invitation, CancellationToken ct)
        {
            if (invitation == null) throw new ArgumentNullException(nameof(invitation));
            ThrowIfDisposed();
            MqttInvitationAddress address = MqttInvitationAddress.Parse(invitation.Address);
            if (address.Purpose != invitation.Purpose)
                throw new ArgumentException("The invitation's purpose does not match the purpose encoded in its address", nameof(invitation));

            PendingInvitation entry = await RecoverPendingAsync(address, ct).ConfigureAwait(false);
            if (entry == null)
                throw new InvalidOperationException("This transport did not issue the invitation (or no longer holds its key), so it cannot wait on it");

            using CancellationTokenRegistration registration = ct.Register(() =>
            {
                if (entry.Completion.TrySetCanceled(ct) && pending.TryRemove(address.Nonce, out _))
                {
                    store.RemovePending(address.Nonce);
                    _ = connection.UnsubscribeAsync(MqttWire.ToInviter(options.TopicRoot, address.Nonce));
                }
            });
            IStageManagerChannel channel = await entry.Completion.Task.ConfigureAwait(false);
            pending.TryRemove(address.Nonce, out _);
            return channel;
        }

        // The invitation was issued by this process, or by a previous incarnation
        // of this node whose pending record survived on disk.
        private async Task<PendingInvitation> RecoverPendingAsync(MqttInvitationAddress address, CancellationToken ct)
        {
            if (pending.TryGetValue(address.Nonce, out PendingInvitation entry)) return entry;
            if (!store.TryLoadPending(address.Nonce, out MqttChannelStore.PendingRecord record)) return null;
            if (record.Purpose != address.Purpose) return null;

            connection.AdoptBroker(address.Broker);
            entry = pending.GetOrAdd(address.Nonce, _ => new PendingInvitation(record.Purpose, record.PublicKey, record.PrivateKey));
            await connection.SubscribeAsync(MqttWire.ToInviter(options.TopicRoot, address.Nonce),
                payload => OnInviterTopic(address.Nonce, payload), ct).ConfigureAwait(false);
            return entry;
        }

        // Runs on the connection's dispatcher for the inviter-side topic of a
        // pending invitation. The first hello turns the invitation into a channel;
        // anything else before that is dropped.
        private Task OnInviterTopic(Guid nonce, byte[] payload)
        {
            if (!pending.TryGetValue(nonce, out PendingInvitation entry)) return Task.CompletedTask;
            if (!MqttWire.IsHello(payload))
            {
                logger.Debug($"[MqttStageTransport] Dropping a non-hello frame on a pending invitation ({nonce:N})");
                return Task.CompletedTask;
            }

            (ChannelPurpose purpose, Guid helloNonce, PerformerId joinerId, byte[] joinerKey) hello;
            try { hello = MqttWire.DecodeHello(payload); }
            catch (IOException ex)
            {
                logger.Debug($"[MqttStageTransport] Malformed hello on {nonce:N}: {ex.Message}");
                return Task.CompletedTask;
            }
            if (hello.helloNonce != nonce || hello.purpose != entry.Purpose)
            {
                logger.Debug($"[MqttStageTransport] Hello on {nonce:N} names another invitation; ignored");
                return Task.CompletedTask;
            }
            // The entry stays registered until WaitForConnectionAsync collects the
            // channel, so a hello that lands before anyone waits is not lost.
            if (!entry.TryClaim()) return Task.CompletedTask;

            ChannelCipher cipher = ChannelCipher.Derive(entry.PrivateKey, hello.joinerKey, nonce, isInviter: true);
            string inbound = MqttWire.ToInviter(options.TopicRoot, nonce);
            string outbound = MqttWire.ToJoiner(options.TopicRoot, nonce);
            var channel = new MqttChannel(hello.joinerId, entry.Purpose, connection, cipher, inbound, outbound, logger);
            // The channel takes over the topic's handler; the subscription already
            // exists, so frames queued behind the hello flow straight into it.
            connection.Attach(inbound, channel.OnFrame);
            channels[channel] = 0;
            store.Save(hello.joinerId, entry.Purpose, new MqttChannelStore.ChannelRecord
            {
                IsInviter = true, Nonce = nonce, InboundTopic = inbound, OutboundTopic = outbound,
                SendKey = cipher.SendKey, ReceiveKey = cipher.ReceiveKey, Broker = connection.Broker
            });
            store.RemovePending(nonce);
            logger.Debug($"[MqttStageTransport] {entry.Purpose} channel established with {hello.joinerId} on {nonce:N}");
            entry.Completion.TrySetResult(channel);
            return Task.CompletedTask;
        }

        public async Task<IStageManagerChannel> AcceptInvitationAsync(ConnectionInvitation invitation)
        {
            if (invitation == null) throw new ArgumentNullException(nameof(invitation));
            ThrowIfDisposed();
            MqttInvitationAddress address = MqttInvitationAddress.Parse(invitation.Address);
            if (address.Purpose != invitation.Purpose)
                throw new ArgumentException("The invitation's purpose does not match the purpose encoded in its address", nameof(invitation));

            connection.AdoptBroker(address.Broker);
            await connection.EnsureConnectedAsync(CancellationToken.None).ConfigureAwait(false);

            (byte[] publicKey, byte[] privateKey) = ChannelCipher.GenerateKeyPair();
            ChannelCipher cipher = ChannelCipher.Derive(privateKey, address.InviterPublicKey, address.Nonce, isInviter: false);
            string inbound = MqttWire.ToJoiner(address.TopicRoot, address.Nonce);
            string outbound = MqttWire.ToInviter(address.TopicRoot, address.Nonce);
            var channel = new MqttChannel(invitation.InviterId, address.Purpose, connection, cipher, inbound, outbound, logger);
            await channel.StartAsync(CancellationToken.None).ConfigureAwait(false);
            await connection.PublishAsync(outbound, MqttWire.EncodeHello(address.Purpose, address.Nonce, localId, publicKey), CancellationToken.None).ConfigureAwait(false);
            channels[channel] = 0;
            store.Save(invitation.InviterId, address.Purpose, new MqttChannelStore.ChannelRecord
            {
                IsInviter = false, Nonce = address.Nonce, InboundTopic = inbound, OutboundTopic = outbound,
                SendKey = cipher.SendKey, ReceiveKey = cipher.ReceiveKey, Broker = address.Broker
            });
            logger.Debug($"[MqttStageTransport] Joined {address.Purpose} channel {address.Nonce:N} to {invitation.InviterId}");
            return channel;
        }

        public async Task<IStageManagerChannel> ResumeChannelAsync(PerformerId peer, ChannelPurpose purpose, CancellationToken ct)
        {
            ThrowIfDisposed();
            if (!store.TryLoad(peer, purpose, out MqttChannelStore.ChannelRecord record)) return null;

            connection.AdoptBroker(record.Broker);
            ChannelCipher cipher = ChannelCipher.FromKeys(record.SendKey, record.ReceiveKey);
            var channel = new MqttChannel(peer, purpose, connection, cipher, record.InboundTopic, record.OutboundTopic, logger);
            await channel.StartAsync(ct).ConfigureAwait(false);
            channels[channel] = 0;
            logger.Debug($"[MqttStageTransport] Resumed {purpose} channel to {peer} from persisted state (no handshake)");
            return channel;
        }

        // Disconnects from the broker keeping the session, so what peers publish
        // meanwhile waits for a resume. Live channels are told they are gone.
        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            foreach (Guid nonce in pending.Keys)
            {
                if (pending.TryRemove(nonce, out PendingInvitation entry))
                    entry.Completion.TrySetException(new ObjectDisposedException(nameof(MqttStageManagerTransport)));
            }
            foreach (MqttChannel channel in channels.Keys)
                channel.Disconnect();
            channels.Clear();
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        private void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(MqttStageManagerTransport));
        }

        private sealed class PendingInvitation
        {
            internal ChannelPurpose Purpose { get; }
            internal byte[] PublicKey { get; }
            internal byte[] PrivateKey { get; }
            internal TaskCompletionSource<IStageManagerChannel> Completion { get; } =
                new TaskCompletionSource<IStageManagerChannel>(TaskCreationOptions.RunContinuationsAsynchronously);
            private int claimed;

            // The first hello wins; redelivered hellos are ignored.
            internal bool TryClaim()
            {
                return Interlocked.Exchange(ref claimed, 1) == 0;
            }

            internal PendingInvitation(ChannelPurpose purpose, byte[] publicKey, byte[] privateKey)
            {
                if (publicKey == null) throw new ArgumentNullException(nameof(publicKey));
                if (privateKey == null) throw new ArgumentNullException(nameof(privateKey));
                Purpose = purpose;
                PublicKey = publicKey;
                PrivateKey = privateKey;
            }
        }
    }
}
