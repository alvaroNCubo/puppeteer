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
using Puppeteer.EventSourcing;

namespace Choreography.Transport.Mqtt
{
    // IMessageBroker over MQTT: the tell bus of the brokered tell machinery
    // (BrokerTellTransport on the origin, ToldListener or BrokerTellConsumer on
    // the hearer) running on a real broker. A logical topic maps to
    // {root}/bus/{topic}; records go out with QoS 1 and land, with their
    // headers, on every subscriber of that topic, this node included when it
    // subscribed. With a persistent session, a hearer that was down receives the
    // tells published meanwhile, and an origin that was down receives its acks.
    //
    // A Stage shares the MqttStageManagerTransport it replicates through, so its tells
    // ride the same broker session; a Performance without a Stage gets a
    // connection of its own from the options.
    //
    // Records are NOT end-to-end encrypted here: the payload is the tell's
    // ordered values as the sender's codec renders them, the same bytes a Kafka
    // record would carry. Wrap them in a codec if the broker must not read them.
    public sealed class MqttMessageBroker : IMessageBroker, IAsyncDisposable
    {
        private readonly MqttConnection connection;
        private readonly bool ownsConnection;
        private readonly IPuppeteerLogger logger;
        private readonly TimeSpan subscribeTimeout;
        private readonly ConcurrentDictionary<string, List<Action<BrokerRecord>>> handlers = new(StringComparer.Ordinal);
        private volatile bool disposed;

        // Shares the Stage transport's broker session.
        public MqttMessageBroker(MqttStageManagerTransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            connection = transport.Connection;
            ownsConnection = false;
            logger = transport.Logger;
            subscribeTimeout = transport.Options.PublishTimeout;
        }

        public MqttMessageBroker(PerformerId localId, MqttTransportOptions options)
            : this(localId, options, new ConsoleLogger())
        {
        }

        // A connection of its own; the options must name the broker.
        public MqttMessageBroker(PerformerId localId, MqttTransportOptions options, IPuppeteerLogger logger)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (logger == null) throw new ArgumentNullException(nameof(logger));
            options.Validate();
            if (!options.HasBroker) throw new ArgumentException("BrokerHost is required for a stand-alone bus", nameof(options));
            connection = new MqttConnection(localId, options, logger);
            ownsConnection = true;
            this.logger = logger;
            subscribeTimeout = options.PublishTimeout;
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
            return connection.PublishAsync(MqttWire.BusTopic(connection.TopicRoot, topic), RecordWire.Encode(record), cancellationToken);
        }

        // Synchronous by contract; the subscription round trip with the broker is
        // waited for here, bounded, so the caller knows the topic is armed when
        // this returns.
        public IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(topic);
            ArgumentNullException.ThrowIfNull(onRecord);
            ThrowIfDisposed();

            List<Action<BrokerRecord>> list = handlers.GetOrAdd(topic, _ => new List<Action<BrokerRecord>>());
            bool first;
            lock (list)
            {
                first = list.Count == 0;
                list.Add(onRecord);
            }
            if (first)
            {
                using var timeout = new CancellationTokenSource(subscribeTimeout);
                connection.SubscribeAsync(MqttWire.BusTopic(connection.TopicRoot, topic), payload => OnRecord(topic, payload), timeout.Token)
                    .GetAwaiter().GetResult();
            }
            return new Subscription(this, topic, onRecord);
        }

        private Task OnRecord(string topic, byte[] payload)
        {
            BrokerRecord record;
            try { record = RecordWire.Decode(topic, payload); }
            catch (Exception ex) when (ex is IOException || ex is EndOfStreamException)
            {
                logger.Debug($"[MqttMessageBroker] Malformed record on {topic}; dropped: {ex.Message}");
                return Task.CompletedTask;
            }
            if (!handlers.TryGetValue(topic, out List<Action<BrokerRecord>> list)) return Task.CompletedTask;
            Action<BrokerRecord>[] snapshot;
            lock (list) { snapshot = list.ToArray(); }
            foreach (Action<BrokerRecord> handler in snapshot)
            {
                try { handler(record); }
                catch (Exception ex) { logger.Error($"[MqttMessageBroker] Subscriber of '{topic}' threw", ex); }
            }
            return Task.CompletedTask;
        }

        private void Unsubscribe(string topic, Action<BrokerRecord> onRecord)
        {
            if (!handlers.TryGetValue(topic, out List<Action<BrokerRecord>> list)) return;
            bool last;
            lock (list)
            {
                list.Remove(onRecord);
                last = list.Count == 0;
            }
            if (last)
            {
                handlers.TryRemove(topic, out _);
                _ = connection.UnsubscribeAsync(MqttWire.BusTopic(connection.TopicRoot, topic));
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            handlers.Clear();
            if (ownsConnection) await connection.DisposeAsync().ConfigureAwait(false);
        }

        private void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(MqttMessageBroker));
        }

        // The medium keeps no position for this subscriber, so stopping is unsubscribing.
        private sealed class Subscription : IInputSubscription
        {
            private readonly MqttMessageBroker owner;
            private readonly string topic;
            private readonly Action<BrokerRecord> handler;
            private bool disposed;

            internal Subscription(MqttMessageBroker owner, string topic, Action<BrokerRecord> handler)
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

        // Record layout, BinaryWriter conventions (length-prefixed UTF-8 strings):
        //   byte version, bool hasKey, [string key], int headerCount,
        //   headerCount x (string name, string value), string value
        // The topic is not repeated: it is the MQTT topic the record arrived on.
        private static class RecordWire
        {
            private const byte Version = 1;

            internal static byte[] Encode(BrokerRecord record)
            {
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(Version);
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

            internal static BrokerRecord Decode(string topic, byte[] payload)
            {
                using var buffer = new MemoryStream(payload);
                using var reader = new BinaryReader(buffer, Encoding.UTF8);
                if (reader.ReadByte() != Version) throw new IOException("Unsupported bus record version");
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
