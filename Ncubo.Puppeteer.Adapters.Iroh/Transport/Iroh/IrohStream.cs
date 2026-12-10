using System;
using System.IO;
using N0.IrohNet;

namespace Choreography.Transport.Iroh
{
    // One QUIC bidirectional stream: a send half and a receive half, each its own
    // Rust Box. The two halves are independent objects on the FFI side, so one
    // thread may block reading while another writes.
    //
    // Reads are always bounded by a timeout. The FFI has no way to interrupt a
    // blocked read from another thread without freeing the stream under it, so
    // the owner polls in short windows and checks its own stop flag in between.
    // That is what lets a single channel be disposed while its siblings on the
    // same connection keep flowing.
    internal sealed unsafe class IrohStream : IDisposable
    {
        internal const int EndOfStream = 0;
        internal const int ReadFailed = -1;
        internal const int ReadTimedOut = -2;

        private SendStream* send;
        private RecvStream* recv;
        private bool finished;
        private bool disposed;

        internal IrohStream(SendStream* send, RecvStream* recv)
        {
            if (send == null) throw new ArgumentNullException(nameof(send));
            if (recv == null) throw new ArgumentNullException(nameof(recv));
            this.send = send;
            this.recv = recv;
        }

        // Blocks the calling thread until the bytes are handed to QUIC or the
        // timeout elapses. Callers run it off the async context (Task.Run) and
        // serialise it with a lock: the send half is a single writer object.
        internal void Write(ReadOnlySpan<byte> data, TimeSpan timeout)
        {
            ThrowIfDisposed();
            if (finished) throw new InvalidOperationException("The send half of the stream is finished");
            if (data.Length == 0) return;

            SendStream* local = send;
            EndpointResult result;
            fixed (byte* pointer = data)
            {
                result = iroh.send_stream_write_timeout(&local, IrohNative.Slice(pointer, data.Length),
                    (ulong)timeout.TotalMilliseconds);
            }
            IrohNative.ThrowIfFailed(result, "send_stream_write");
        }

        // Returns the number of bytes read, EndOfStream when the peer finished,
        // ReadFailed when the stream or its connection is gone, ReadTimedOut when
        // the window elapsed with nothing to read. Never throws: the caller's loop
        // decides what each outcome means.
        internal int Read(Span<byte> buffer, TimeSpan timeout)
        {
            if (disposed) return ReadFailed;
            if (buffer.Length == 0) return 0;

            RecvStream* local = recv;
            long read;
            fixed (byte* pointer = buffer)
            {
                read = iroh.recv_stream_read_timeout(&local, IrohNative.MutableSlice(pointer, buffer.Length),
                    (ulong)timeout.TotalMilliseconds);
            }
            return (int)read;
        }

        // Signals end-of-stream to the peer. Consumes the send half on the FFI
        // side, so it is a one-shot and Dispose must not free it again.
        internal void Finish()
        {
            if (disposed || finished || send == null) return;
            finished = true;
            SendStream* local = send;
            send = null;
            iroh.send_stream_finish(local);
        }

        // Precondition: no thread is blocked in Read or Write on this stream. The
        // owning channel guarantees it by joining its reader and holding its send
        // lock before calling here.
        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (send != null)
            {
                iroh.send_stream_free(send);
                send = null;
            }
            if (recv != null)
            {
                iroh.recv_stream_free(recv);
                recv = null;
            }
        }

        private void ThrowIfDisposed()
        {
            if (disposed) throw new ObjectDisposedException(nameof(IrohStream));
        }
    }
}
