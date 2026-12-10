using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Choreography.StageManager;
using Puppeteer;

namespace Choreography.Transport.Iroh
{
    // One IStageManagerChannel = one QUIC bidirectional stream on the connection to the
    // peer, carrying StageMessages in IrohFraming frames. The message's own CRC32
    // stays inside the payload because StageManagerMessage is shared with transports
    // that do need it.
    //
    // Threads: one dedicated reader per channel, polling the stream in short
    // windows so a dispose is honoured within one window without touching the
    // sibling streams of the same connection. Sends run on the thread pool under
    // a lock, one frame at a time.
    internal sealed class IrohChannel : IStageManagerChannel
    {
        private readonly IrohStream stream;
        private readonly IrohTransportOptions options;
        private readonly IPuppeteerLogger logger;
        private readonly Channel<StageManagerMessage> incoming = Channel.CreateUnbounded<StageManagerMessage>();
        private readonly SemaphoreSlim sendLock = new SemaphoreSlim(1, 1);
        private readonly Thread reader;
        private volatile bool stopReading;
        private int connectedFlag = 1;
        private int disposedFlag;

        public PerformerId RemotePerformerId { get; }
        public ChannelPurpose Purpose { get; }
        public bool IsConnected => Volatile.Read(ref connectedFlag) == 1;
        public event Action<IStageManagerChannel> OnDisconnected;

        internal IrohChannel(PerformerId remotePerformerId, ChannelPurpose purpose, IrohStream stream,
            IrohTransportOptions options, IPuppeteerLogger logger)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            RemotePerformerId = remotePerformerId;
            Purpose = purpose;
            this.stream = stream;
            this.options = options;
            this.logger = logger;
            reader = new Thread(ReadLoop)
            {
                IsBackground = true,
                Name = $"iroh-recv-{purpose}"
            };
        }

        // Separate from the constructor so the transport can finish the handshake
        // bookkeeping before frames start flowing into the inbox.
        internal void Start()
        {
            reader.Start();
        }

        public async Task SendAsync(StageManagerMessage message, CancellationToken ct = default)
        {
            if (message == null) throw new ArgumentNullException(nameof(message));
            if (!IsConnected) throw new InvalidOperationException("Channel is disconnected");

            byte[] payload = message.Serialize();

            await sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!IsConnected) throw new InvalidOperationException("Channel is disconnected");
                await Task.Run(() => IrohFraming.WriteFrame(stream, payload, options.SendTimeout), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException)
            {
                logger.Debug($"[IrohChannel] Send failed on {Purpose} to {RemotePerformerId}: {ex.Message}");
                Disconnect();
                throw;
            }
            finally
            {
                sendLock.Release();
            }
        }

        public async IAsyncEnumerable<StageManagerMessage> Receive([EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (StageManagerMessage message in incoming.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                yield return message;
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

                    StageManagerMessage message;
                    try
                    {
                        message = StageManagerMessage.Deserialize(payload);
                    }
                    catch (Exception ex)
                    {
                        // A frame that does not parse leaves no way to know where
                        // the next one starts, so the stream is abandoned rather
                        // than resynchronised.
                        logger.Error($"[IrohChannel] Malformed frame on {Purpose} from {RemotePerformerId}; dropping the channel", ex);
                        break;
                    }
                    incoming.Writer.TryWrite(message);
                }
            }
            finally
            {
                Disconnect();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposedFlag, 1) == 1) return;
            stopReading = true;
            Disconnect();

            // The reader leaves within one poll window. Joining from the reader
            // itself (a disconnect handler disposing the channel inline) would
            // wait on itself, so that case skips the join.
            if (reader.IsAlive && Thread.CurrentThread != reader)
                await Task.Run(() => reader.Join(TimeSpan.FromSeconds(5))).ConfigureAwait(false);

            // No frame write may be in flight when the send half is released.
            bool acquired = await sendLock.WaitAsync(options.SendTimeout + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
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

        private void Disconnect()
        {
            if (Interlocked.Exchange(ref connectedFlag, 0) == 0) return;
            incoming.Writer.TryComplete();
            OnDisconnected?.Invoke(this);
        }
    }
}
