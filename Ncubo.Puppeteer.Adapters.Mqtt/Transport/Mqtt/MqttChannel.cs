using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Choreography.StageManager;
using Puppeteer;

namespace Choreography.Transport.Mqtt
{
    // One IStageManagerChannel = one pair of topics on the broker, one per direction,
    // and the cipher that seals every frame on them. The broker holds the frames
    // a peer publishes while this side is away and hands them over on the next
    // subscription, so the channel is connected for as long as the broker
    // session lives, not for as long as the peer is online.
    //
    // Frames that fail to authenticate (a foreign publisher on the topic, a key
    // mismatch after a stale resume) are dropped and logged; they do not tear
    // down the channel, because on a shared broker an unrelated client can reach
    // any topic it can name.
    internal sealed class MqttChannel : IStageManagerChannel
    {
        private readonly MqttConnection connection;
        private readonly ChannelCipher cipher;
        private readonly string inboundTopic;
        private readonly string outboundTopic;
        private readonly IPuppeteerLogger logger;
        private readonly Channel<StageManagerMessage> incoming = Channel.CreateUnbounded<StageManagerMessage>();
        private int connectedFlag = 1;
        private int disposedFlag;

        public PerformerId RemotePerformerId { get; }
        public ChannelPurpose Purpose { get; }
        public bool IsConnected => Volatile.Read(ref connectedFlag) == 1;
        public event Action<IStageManagerChannel> OnDisconnected;

        internal string InboundTopic => inboundTopic;
        internal string OutboundTopic => outboundTopic;

        internal MqttChannel(PerformerId remotePerformerId, ChannelPurpose purpose, MqttConnection connection,
            ChannelCipher cipher, string inboundTopic, string outboundTopic, IPuppeteerLogger logger)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            if (cipher == null) throw new ArgumentNullException(nameof(cipher));
            if (string.IsNullOrWhiteSpace(inboundTopic)) throw new ArgumentNullException(nameof(inboundTopic));
            if (string.IsNullOrWhiteSpace(outboundTopic)) throw new ArgumentNullException(nameof(outboundTopic));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            RemotePerformerId = remotePerformerId;
            Purpose = purpose;
            this.connection = connection;
            this.cipher = cipher;
            this.inboundTopic = inboundTopic;
            this.outboundTopic = outboundTopic;
            this.logger = logger;
        }

        // Attaches the frame handler and (re)subscribes the inbound topic. The
        // broker replays whatever it queued for the session once the
        // subscription is confirmed.
        internal Task StartAsync(CancellationToken ct)
        {
            return connection.SubscribeAsync(inboundTopic, OnFrame, ct);
        }

        internal Task OnFrame(byte[] payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (!IsConnected) return Task.CompletedTask;
            if (MqttWire.IsHello(payload))
            {
                // A redelivered hello after the channel is up: nothing to do.
                return Task.CompletedTask;
            }

            StageManagerMessage message;
            try
            {
                byte[] plaintext = cipher.Open(payload, inboundTopic);
                message = StageManagerMessage.Deserialize(plaintext);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is ArgumentException)
            {
                logger.Debug($"[MqttChannel] Dropping a frame on {inboundTopic} ({Purpose} from {RemotePerformerId}): {ex.Message}");
                return Task.CompletedTask;
            }
            incoming.Writer.TryWrite(message);
            return Task.CompletedTask;
        }

        public async Task SendAsync(StageManagerMessage message, CancellationToken ct = default)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!IsConnected) throw new InvalidOperationException("Channel is disconnected");

            byte[] frame = cipher.Seal(message.Serialize(), outboundTopic);
            await connection.PublishAsync(outboundTopic, frame, ct).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<StageManagerMessage> Receive([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (StageManagerMessage message in incoming.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return message;
            }
        }

        // Detaches from the connection. The broker subscription is NOT removed:
        // the session keeps queuing for this channel so that a later resume
        // drains it. A channel that must never be resumed is forgotten when its
        // session expires on the broker.
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposedFlag, 1) == 1) return ValueTask.CompletedTask;
            connection.Detach(inboundTopic);
            Disconnect();
            return ValueTask.CompletedTask;
        }

        // The connection this channel rides is gone (transport disposed).
        internal void Disconnect()
        {
            if (Interlocked.Exchange(ref connectedFlag, 0) == 0) return;
            incoming.Writer.TryComplete();
            OnDisconnected?.Invoke(this);
        }
    }
}
