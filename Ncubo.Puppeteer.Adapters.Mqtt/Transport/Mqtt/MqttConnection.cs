using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Choreography.StageManager;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;
using Puppeteer;

namespace Choreography.Transport.Mqtt
{
    // One MQTT 5 client with a persistent session, shared by the Stage transport
    // and the tell bus of the same node. It owns three things:
    //
    //   - The connection and its recovery. A dropped broker link is redialed
    //     with backoff; with CleanStart=false and a session expiry the broker
    //     keeps the subscriptions and queues what arrives meanwhile, so nothing
    //     above this class learns about the gap except as latency. A broker that
    //     answers the reconnect without the session (it restarted without
    //     persistence, or the session expired) has forgotten the subscriptions:
    //     they are sent again before the connection is used.
    //   - The topic router: a handler per exact topic. Incoming messages are
    //     queued and dispatched on a task of their own, in order, NEVER on the
    //     client's receive loop: a handler that publishes with QoS 1 (an ack, a
    //     forwarded frame) would otherwise wait for a PUBACK that the blocked
    //     receive loop can no longer read.
    //   - Publishing with QoS 1, awaiting the broker's acknowledgement, bounded
    //     by the publish timeout including any reconnection in progress.
    //
    // The client id is derived from the PerformerId by hashing, so the broker
    // sees a stable opaque identity rather than the Stage's own id.
    internal sealed class MqttConnection : IAsyncDisposable
    {
        private readonly MqttTransportOptions options;
        private readonly IPuppeteerLogger logger;
        private readonly string clientId;
        private readonly IMqttClient client;
        private readonly ConcurrentDictionary<string, Func<byte[], Task>> handlers = new(StringComparer.Ordinal);
        // Topics this client asked the broker for. Kept apart from the handlers, since a
        // detached topic stays subscribed so the session keeps queuing for it.
        private readonly ConcurrentDictionary<string, byte> subscribed = new(StringComparer.Ordinal);
        private readonly Channel<(string Topic, byte[] Payload)> inbox = Channel.CreateUnbounded<(string, byte[])>();
        private readonly SemaphoreSlim connectLock = new SemaphoreSlim(1, 1);
        private readonly object brokerGate = new object();
        private readonly Task dispatcher;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private MqttBrokerEndpoint broker;
        private volatile bool disposed;
        private int reconnecting;
        // Set while the subscriptions the broker lost are not all back. The next connect
        // may find a session (the one opened by the connect that failed to restore them),
        // so it is this flag, not the broker's answer, that says they are still missing.
        private bool restorePending;

        internal MqttConnection(PerformerId localId, MqttTransportOptions options, IPuppeteerLogger logger)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (logger == null) throw new ArgumentNullException(nameof(logger));
            this.options = options;
            this.logger = logger;
            clientId = ClientIdFor(localId, options.TopicRoot);
            client = new MqttClientFactory().CreateMqttClient();
            client.ApplicationMessageReceivedAsync += OnReceived;
            client.DisconnectedAsync += OnDisconnected;
            if (options.HasBroker) broker = MqttBrokerEndpoint.FromOptions(options);
            dispatcher = Task.Run(DispatchLoop);
        }

        internal static string ClientIdFor(PerformerId localId, string topicRoot)
        {
            if (topicRoot == null) throw new ArgumentNullException(nameof(topicRoot));
            byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes($"puppeteer-mqtt-client\n{topicRoot}\n{localId}"));
            return "pp-" + Convert.ToHexString(digest.AsSpan(0, 12)).ToLowerInvariant();
        }

        internal string ClientId => clientId;
        internal bool IsConnected => client.IsConnected;
        internal string TopicRoot => options.TopicRoot;

        // The broker this connection speaks to, once known (configured, or
        // adopted from the first invitation).
        internal MqttBrokerEndpoint Broker
        {
            get { lock (brokerGate) return broker; }
        }

        // Adopts the broker of an invitation when none was configured, or checks
        // that the invitation names the configured one.
        internal void AdoptBroker(MqttBrokerEndpoint fromInvitation)
        {
            if (fromInvitation == null) throw new ArgumentNullException(nameof(fromInvitation));
            lock (brokerGate)
            {
                if (broker == null)
                {
                    broker = fromInvitation;
                    return;
                }
                if (!broker.Equals(fromInvitation))
                    throw new InvalidOperationException(
                        $"The invitation names broker {fromInvitation} but this transport speaks to {broker}; one transport speaks to one broker");
            }
        }

        internal async Task EnsureConnectedAsync(CancellationToken ct)
        {
            if (disposed) throw new ObjectDisposedException(nameof(MqttConnection));
            if (client.IsConnected) return;
            await connectLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (client.IsConnected) return;
                MqttBrokerEndpoint target = Broker;
                if (target == null) throw new InvalidOperationException("No broker is known yet: configure BrokerHost or accept an invitation first");
                MqttClientConnectResult result;
                using (var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    attempt.CancelAfter(options.ConnectTimeout);
                    try
                    {
                        result = await client.ConnectAsync(BuildOptions(target), attempt.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new IOException($"Connecting to {target} timed out after {options.ConnectTimeout}");
                    }
                }
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                    throw new IOException($"The broker refused the connection: {result.ResultCode} {result.ReasonString}");
                logger.Debug($"[MqttConnection] Connected to {target} as {clientId}; session present: {result.IsSessionPresent}");
                if (!result.IsSessionPresent || restorePending) await RestoreSubscriptionsAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                connectLock.Release();
            }
        }

        // The broker holds no session for this client, so it holds none of its
        // subscriptions either: without them it would deliver nothing, and nothing would
        // say so. Runs under connectLock, before the connection is handed to a caller.
        private async Task RestoreSubscriptionsAsync(CancellationToken ct)
        {
            if (subscribed.IsEmpty) return;
            string[] topics = subscribed.Keys.ToArray();
            logger.Debug($"[MqttConnection] The broker holds no session for {clientId}; subscribing again to {topics.Length} topic(s)");
            restorePending = true;
            foreach (string topic in topics)
                await SendSubscribeAsync(topic, ct).ConfigureAwait(false);
            restorePending = false;
        }

        private MqttClientOptions BuildOptions(MqttBrokerEndpoint target)
        {
            var builder = new MqttClientOptionsBuilder()
                .WithTcpServer(target.Host, target.Port)
                .WithClientId(clientId)
                .WithProtocolVersion(MqttProtocolVersion.V500)
                .WithCleanStart(false)
                .WithSessionExpiryInterval((uint)options.SessionExpiry.TotalSeconds)
                .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
                .WithTimeout(options.PublishTimeout);
            if (options.Username.Length > 0)
                builder = builder.WithCredentials(options.Username, options.Password);
            if (target.UseTls)
            {
                string pinned = target.CertificateFingerprintSha256;
                builder = builder.WithTlsOptions(tls =>
                {
                    tls.UseTls();
                    if (pinned.Length > 0)
                    {
                        // Trust on first use: the invitation carried the broker's
                        // fingerprint; the system trust store is not consulted.
                        tls.WithCertificateValidationHandler(context =>
                            context.Certificate != null
                            && string.Equals(Convert.ToHexString(SHA256.HashData(context.Certificate.GetRawCertData())), pinned, StringComparison.OrdinalIgnoreCase));
                    }
                });
            }
            return builder.Build();
        }

        // Registers the handler for an exact topic and subscribes with QoS 1. The
        // subscription lives in the broker session, so it survives this process;
        // re-registering after a restart is what re-attaches the handler.
        internal async Task SubscribeAsync(string topic, Func<byte[], Task> handler, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentNullException(nameof(topic));
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            handlers[topic] = handler;
            // Recorded before the round trip, so a reconnect that loses the session while
            // it is in flight subscribes it again too.
            subscribed[topic] = 0;
            try
            {
                await EnsureConnectedAsync(ct).ConfigureAwait(false);
                await SendSubscribeAsync(topic, ct).ConfigureAwait(false);
            }
            catch
            {
                subscribed.TryRemove(topic, out _);
                throw;
            }
        }

        private async Task SendSubscribeAsync(string topic, CancellationToken ct)
        {
            MqttClientSubscribeResult result = await client.SubscribeAsync(
                new MqttClientSubscribeOptionsBuilder().WithTopicFilter(topic, MqttQualityOfServiceLevel.AtLeastOnce).Build(), ct).ConfigureAwait(false);
            foreach (MqttClientSubscribeResultItem item in result.Items)
            {
                if (item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS1 && item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS0
                    && item.ResultCode != MqttClientSubscribeResultCode.GrantedQoS2)
                    throw new IOException($"The broker refused the subscription to {topic}: {item.ResultCode}");
            }
        }

        // Replaces the handler of a topic that is already subscribed (the
        // invitation's pending handler hands over to the channel).
        internal void Attach(string topic, Func<byte[], Task> handler)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentNullException(nameof(topic));
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            handlers[topic] = handler;
        }

        // Forgets the handler without touching the broker subscription, so the
        // session keeps queuing for the topic until a resume re-attaches.
        internal void Detach(string topic)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentNullException(nameof(topic));
            handlers.TryRemove(topic, out _);
        }

        internal async Task UnsubscribeAsync(string topic)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentNullException(nameof(topic));
            handlers.TryRemove(topic, out _);
            subscribed.TryRemove(topic, out _);
            if (!client.IsConnected) return;
            try
            {
                await client.UnsubscribeAsync(new MqttClientUnsubscribeOptionsBuilder().WithTopicFilter(topic).Build()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is OperationCanceledException || ex is MQTTnet.Exceptions.MqttCommunicationException)
            {
                logger.Debug($"[MqttConnection] Unsubscribe from {topic} failed: {ex.Message}");
            }
        }

        // Publishes with QoS 1 and waits for the broker's acknowledgement. Bounded
        // by PublishTimeout, reconnection included.
        internal async Task PublishAsync(string topic, byte[] payload, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(topic)) throw new ArgumentNullException(nameof(topic));
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            if (disposed) throw new ObjectDisposedException(nameof(MqttConnection));

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(options.PublishTimeout);
            try
            {
                await EnsureConnectedAsync(timeout.Token).ConfigureAwait(false);
                MqttApplicationMessage message = new MqttApplicationMessageBuilder()
                    .WithTopic(topic)
                    .WithPayload(payload)
                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                    .Build();
                MqttClientPublishResult result = await client.PublishAsync(message, timeout.Token).ConfigureAwait(false);
                if (!result.IsSuccess)
                    throw new IOException($"The broker refused the publish to {topic}: {result.ReasonCode} {result.ReasonString}");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException($"Publish to {topic} timed out after {options.PublishTimeout}");
            }
            catch (MQTTnet.Exceptions.MqttCommunicationException ex)
            {
                throw new IOException($"Publish to {topic} failed: {ex.Message}", ex);
            }
        }

        private Task OnReceived(MqttApplicationMessageReceivedEventArgs e)
        {
            // Copy out of the client's buffer and leave the receive loop at once.
            inbox.Writer.TryWrite((e.ApplicationMessage.Topic, e.ApplicationMessage.Payload.ToArray()));
            return Task.CompletedTask;
        }

        private async Task DispatchLoop()
        {
            try
            {
                await foreach ((string topic, byte[] payload) in inbox.Reader.ReadAllAsync(lifetime.Token).ConfigureAwait(false))
                {
                    if (!handlers.TryGetValue(topic, out Func<byte[], Task> handler))
                    {
                        logger.Debug($"[MqttConnection] No handler for topic {topic}; dropping a message of {payload.Length} bytes");
                        continue;
                    }
                    try
                    {
                        await handler(payload).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.Error($"[MqttConnection] Handler for topic {topic} threw", ex);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private Task OnDisconnected(MqttClientDisconnectedEventArgs e)
        {
            if (disposed || !e.ClientWasConnected) return Task.CompletedTask;
            logger.Debug($"[MqttConnection] Disconnected from {Broker}: {e.Reason}; reconnecting");
            if (Interlocked.Exchange(ref reconnecting, 1) == 0)
                _ = Task.Run(ReconnectLoop);
            return Task.CompletedTask;
        }

        private async Task ReconnectLoop()
        {
            try
            {
                TimeSpan delay = TimeSpan.FromMilliseconds(500);
                while (!disposed && !client.IsConnected)
                {
                    await Task.Delay(delay, lifetime.Token).ConfigureAwait(false);
                    try
                    {
                        await EnsureConnectedAsync(lifetime.Token).ConfigureAwait(false);
                    }
                    // Any failed attempt is retried: the loop is the only thing that brings a
                    // listening client back, so it ends only when the connection is disposed.
                    catch (Exception ex) when (!lifetime.IsCancellationRequested)
                    {
                        logger.Debug($"[MqttConnection] Reconnect attempt failed: {ex.Message}");
                        delay = TimeSpan.FromMilliseconds(Math.Min(delay.TotalMilliseconds * 2, 30_000));
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.Exchange(ref reconnecting, 0);
            }
        }

        // Disconnects WITHOUT ending the session: the broker keeps the
        // subscriptions and queues what arrives, which is what a later resume
        // drains. Ending the session is the broker's job when SessionExpiry runs
        // out.
        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            inbox.Writer.TryComplete();
            client.ApplicationMessageReceivedAsync -= OnReceived;
            client.DisconnectedAsync -= OnDisconnected;
            if (client.IsConnected)
            {
                try
                {
                    await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder()
                        .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
                        .WithSessionExpiryInterval((uint)options.SessionExpiry.TotalSeconds)
                        .Build()).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException || ex is MQTTnet.Exceptions.MqttCommunicationException || ex is OperationCanceledException)
                {
                    logger.Debug($"[MqttConnection] Disconnect failed: {ex.Message}");
                }
            }
            try { await dispatcher.ConfigureAwait(false); } catch (OperationCanceledException) { }
            client.Dispose();
            connectLock.Dispose();
            lifetime.Dispose();
        }
    }
}
