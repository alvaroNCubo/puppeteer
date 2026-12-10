using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Input;
using Choreography.StageManager;
using Choreography.Transport.Brokered;
using Puppeteer;

namespace Choreography.Transport.Iroh
{
    // An IMessageBroker with no broker: the topics live on the peers themselves
    // and records travel over iroh streams. It is the substrate that lets two
    // actors that reach each other by EndpointId exchange tells with the
    // brokered machinery unchanged: the origin plugs a BrokerTellTransport over
    // this broker, the hearer listens with PerformanceV2.ListenAs (or a
    // BrokerTellConsumer) over its own instance, and the ack topic closes the
    // loop the same way it would over a real broker. A Stage can share the
    // IrohTransport it already replicates through, so its tells ride the same
    // QUIC connection as its Coordination and Replication streams; a Performance
    // with no Stage builds an IrohTransport for the bus alone.
    //
    // Semantics: a record produced here is delivered to the local subscribers of
    // its topic and forwarded to every linked peer, which delivers it to ITS
    // subscribers of that topic. Delivery is at-most-once and in order per link;
    // there is no retained log, no redelivery, no partitioning. A produce with
    // nobody to hear it (no live link and no local subscriber) faults, which the
    // tell transport turns into a non-delivery verdict.
    //
    // Links are established like Stage channels: one side waits on a rendezvous
    // (AcceptLinkAsync), the other dials it (LinkAsync); the stream's hello
    // carries the tell-bus purpose so the transport's accept loop routes it here
    // and never to a Stage channel.
    public sealed class IrohMessageBroker : IMessageBroker, IAsyncDisposable
    {
        private readonly IrohTransport transport;
        private readonly IPuppeteerLogger logger;
        private readonly ConcurrentDictionary<string, List<Action<BrokerRecord>>> handlers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<Link, byte> links = new();
        private volatile bool disposed;

        public IrohMessageBroker(IrohTransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            this.transport = transport;
            this.logger = transport.Logger;
        }

        // The number of peers currently linked.
        public int LinkCount => links.Count;

        // The address a peer dials to link its broker with this one, built from
        // this endpoint's EndpointId only (DNS discovery on both sides) and an
        // agreed nonce. Both peers can compute it; neither has to send it.
        public static string RendezvousAddress(string inviterEndpointId, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(inviterEndpointId)) throw new ArgumentNullException(nameof(inviterEndpointId));
            return IrohInvitationAddress.Format(IrohEndpointIdentity.TicketOf(inviterEndpointId), IrohStreamPurpose.TellBus, nonce);
        }

        // The address a peer dials when it holds this endpoint's full ticket
        // (LocalTicket, handed over out of band) rather than relying on discovery.
        public static string LinkAddress(string inviterTicket, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(inviterTicket)) throw new ArgumentNullException(nameof(inviterTicket));
            return IrohInvitationAddress.Format(inviterTicket, IrohStreamPurpose.TellBus, nonce);
        }

        // Waits for a peer to dial the given rendezvous and links the two brokers.
        public async Task AcceptLinkAsync(Guid nonce, CancellationToken ct)
        {
            ThrowIfDisposed();
            (IrohStream stream, PerformerId peerId) = await transport.WaitForStreamAsync(IrohStreamPurpose.TellBus, nonce, ct).ConfigureAwait(false);
            AddLink(stream, $"performer {peerId}");
        }

        // Dials a peer's rendezvous (RendezvousAddress or LinkAddress) and links
        // the two brokers.
        public async Task LinkAsync(string address, CancellationToken ct = default)
        {
            ThrowIfDisposed();
            IrohInvitationAddress parsed = IrohInvitationAddress.Parse(address);
            if (parsed.Purpose != IrohStreamPurpose.TellBus)
                throw new ArgumentException("The address does not name a tell-bus rendezvous", nameof(address));
            ct.ThrowIfCancellationRequested();
            IrohStream stream = await transport.OpenStreamAsync(parsed).ConfigureAwait(false);
            AddLink(stream, $"endpoint {IrohEndpoint.EndpointIdOfTicket(parsed.Ticket)}");
        }

        // The label names the peer for logs only: the inviter side knows the
        // PerformerId the hello asserted, the dialing side knows the EndpointId it
        // dialed.
        private void AddLink(IrohStream stream, string peerLabel)
        {
            var link = new Link(this, stream, peerLabel);
            links[link] = 0;
            link.Start();
            logger.Debug($"[IrohMessageBroker] Linked with {peerLabel}; {links.Count} link(s)");
        }

        public Task ProduceAsync(string topic, string key, IReadOnlyDictionary<string, string> headers, string value,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);
            ArgumentNullException.ThrowIfNull(value);
            ThrowIfDisposed();
            cancellationToken.ThrowIfCancellationRequested();

            var record = new BrokerRecord(topic, key,
                headers == null ? new Dictionary<string, string>(0) : new Dictionary<string, string>(headers, StringComparer.Ordinal),
                value);

            bool heardLocally = Dispatch(record);
            byte[] frame = RecordWire.Encode(record);
            var sends = new List<Task>();
            foreach (Link link in links.Keys)
                sends.Add(link.SendAsync(frame, cancellationToken));

            if (sends.Count == 0 && !heardLocally)
                return Task.FromException(new IOException($"No linked peer and no local subscriber can hear topic '{topic}'"));
            return Task.WhenAll(sends);
        }

        public IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);
            ArgumentNullException.ThrowIfNull(onRecord);
            ThrowIfDisposed();

            List<Action<BrokerRecord>> list = handlers.GetOrAdd(topic, _ => new List<Action<BrokerRecord>>());
            lock (list) { list.Add(onRecord); }
            return new Subscription(this, topic, onRecord);
        }

        // Delivers a record to the local subscribers of its topic. A handler that
        // throws is logged and skipped; the others still run. True when at least
        // one subscriber heard it.
        private bool Dispatch(BrokerRecord record)
        {
            if (!handlers.TryGetValue(record.Topic, out List<Action<BrokerRecord>> list)) return false;
            Action<BrokerRecord>[] snapshot;
            lock (list) { snapshot = list.ToArray(); }
            foreach (Action<BrokerRecord> handler in snapshot)
            {
                try { handler(record); }
                catch (Exception ex) { logger.Error($"[IrohMessageBroker] Subscriber of '{record.Topic}' threw", ex); }
            }
            return snapshot.Length > 0;
        }

        private void Unsubscribe(string topic, Action<BrokerRecord> onRecord)
        {
            if (!handlers.TryGetValue(topic, out List<Action<BrokerRecord>> list)) return;
            lock (list) { list.Remove(onRecord); }
        }

        private void OnLinkClosed(Link link)
        {
            links.TryRemove(link, out _);
            logger.Debug($"[IrohMessageBroker] Link with {link.PeerLabel} closed; {links.Count} link(s) left");
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            foreach (Link link in links.Keys)
                await link.DisposeAsync().ConfigureAwait(false);
            links.Clear();
            handlers.Clear();
        }

        private void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(IrohMessageBroker));
        }

        // The medium keeps no position for this subscriber, so stopping is unsubscribing.
        private sealed class Subscription : IInputSubscription
        {
            private readonly IrohMessageBroker owner;
            private readonly string topic;
            private readonly Action<BrokerRecord> handler;
            private bool disposed;

            internal Subscription(IrohMessageBroker owner, string topic, Action<BrokerRecord> handler)
            {
                this.owner = owner;
                this.topic = topic;
                this.handler = handler;
            }

            public void Stop() => Dispose();

            public void Dispose()
            {
                if (disposed) return;
                disposed = true;
                owner.Unsubscribe(topic, handler);
            }
        }

        // One stream to one peer's broker: a reader thread that dispatches every
        // inbound record locally, and a locked writer for outbound frames.
        private sealed class Link : IAsyncDisposable
        {
            private readonly IrohMessageBroker owner;
            private readonly IrohStream stream;
            private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
            private readonly Thread reader;
            private volatile bool stopReading;
            private int closedFlag;
            private int disposedFlag;

            internal string PeerLabel { get; }

            internal Link(IrohMessageBroker owner, IrohStream stream, string peerLabel)
            {
                this.owner = owner;
                this.stream = stream;
                PeerLabel = peerLabel;
                reader = new Thread(ReadLoop) { IsBackground = true, Name = "iroh-tell-bus" };
            }

            internal void Start()
            {
                reader.Start();
            }

            internal async Task SendAsync(byte[] frame, CancellationToken ct)
            {
                if (Volatile.Read(ref closedFlag) == 1) throw new IOException("The link is closed");
                await sendLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    await Task.Run(() => IrohFraming.WriteFrame(stream, frame, owner.transport.Options.SendTimeout), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
                {
                    Close();
                    throw;
                }
                finally
                {
                    sendLock.Release();
                }
            }

            private void ReadLoop()
            {
                try
                {
                    while (!stopReading)
                    {
                        byte[] payload = IrohFraming.ReadFrame(stream, () => stopReading);
                        if (payload == null) break;
                        BrokerRecord record;
                        try { record = RecordWire.Decode(payload); }
                        catch (Exception ex)
                        {
                            owner.logger.Error($"[IrohMessageBroker] Malformed record from {PeerLabel}; dropping the link", ex);
                            break;
                        }
                        owner.Dispatch(record);
                    }
                }
                finally
                {
                    Close();
                }
            }

            private void Close()
            {
                if (Interlocked.Exchange(ref closedFlag, 1) == 1) return;
                owner.OnLinkClosed(this);
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref disposedFlag, 1) == 1) return;
                stopReading = true;
                Close();
                if (reader.IsAlive && Thread.CurrentThread != reader)
                    await Task.Run(() => reader.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);
                bool acquired = await sendLock.WaitAsync(owner.transport.Options.SendTimeout + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                try
                {
                    try { stream.Finish(); }
                    catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is ObjectDisposedException) { }
                    stream.Dispose();
                }
                finally
                {
                    if (acquired) sendLock.Release();
                }
            }
        }

        // Record layout inside an IrohFraming frame, BinaryWriter conventions
        // (length-prefixed UTF-8 strings):
        //   string topic, bool hasKey, [string key], int headerCount,
        //   headerCount x (string name, string value), string value
        private static class RecordWire
        {
            internal static byte[] Encode(BrokerRecord record)
            {
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(record.Topic);
                    writer.Write(record.Key != null);
                    if (record.Key != null) writer.Write(record.Key);
                    writer.Write(record.Headers.Count);
                    foreach (KeyValuePair<string, string> header in record.Headers)
                    {
                        writer.Write(header.Key);
                        writer.Write(header.Value ?? string.Empty);
                    }
                    writer.Write(record.Value);
                }
                return buffer.ToArray();
            }

            internal static BrokerRecord Decode(byte[] payload)
            {
                using var buffer = new MemoryStream(payload);
                using var reader = new BinaryReader(buffer, Encoding.UTF8);
                string topic = reader.ReadString();
                string key = reader.ReadBoolean() ? reader.ReadString() : null;
                int count = reader.ReadInt32();
                if (count < 0 || count > 1024) throw new IOException("Implausible header count in a bus record");
                var headers = new Dictionary<string, string>(count, StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                {
                    string name = reader.ReadString();
                    headers[name] = reader.ReadString();
                }
                string value = reader.ReadString();
                return new BrokerRecord(topic, key, headers, value);
            }
        }
    }
}
