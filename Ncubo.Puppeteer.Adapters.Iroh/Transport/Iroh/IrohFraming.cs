using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;

namespace Choreography.Transport.Iroh
{
    // Length-prefixed frames over an IrohStream, shared by every kind of stream
    // the transport carries (Stage channels, the tell bus, the handshake):
    //
    //   int32 little-endian payload length
    //   byte[length] payload
    //
    // QUIC already delivers in order and intact, so the prefix is all the framing
    // a stream needs. Reads poll the stream in short windows and consult a stop
    // predicate between polls, which is how a reader thread is asked to leave
    // without freeing the stream under it.
    internal static class IrohFraming
    {
        // Upper bound on a single frame. A corrupt or hostile length prefix must
        // not turn into an arbitrary allocation; the largest legitimate frames are
        // catch-up chunks, far below this.
        internal const int MaxFrameBytes = 64 * 1024 * 1024;

        internal static readonly TimeSpan PollWindow = TimeSpan.FromMilliseconds(250);

        internal static void WriteFrame(IrohStream stream, ReadOnlySpan<byte> payload, TimeSpan timeout)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (payload.Length > MaxFrameBytes) throw new ArgumentException($"Frame exceeds {MaxFrameBytes} bytes", nameof(payload));

            byte[] frame = new byte[4 + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
            payload.CopyTo(frame.AsSpan(4));
            stream.Write(frame, timeout);
        }

        // The next frame's payload, or null when the stream ended, failed, the stop
        // predicate asked to leave, or the prefix was not a plausible length.
        internal static byte[] ReadFrame(IrohStream stream, Func<bool> stop)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (stop == null) throw new ArgumentNullException(nameof(stop));

            byte[] prefix = new byte[4];
            if (!ReadExact(stream, prefix, stop)) return null;
            int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            if (length <= 0 || length > MaxFrameBytes) return null;
            byte[] payload = new byte[length];
            return ReadExact(stream, payload, stop) ? payload : null;
        }

        // False when the stream ended, failed, or the stop predicate fired.
        internal static bool ReadExact(IrohStream stream, byte[] buffer, Func<bool> stop)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (stop == null) throw new ArgumentNullException(nameof(stop));

            int offset = 0;
            while (offset < buffer.Length)
            {
                if (stop()) return false;
                int read = stream.Read(buffer.AsSpan(offset), PollWindow);
                if (read == IrohStream.ReadTimedOut) continue;
                if (read <= 0) return false;
                offset += read;
            }
            return true;
        }

        // Fills the buffer completely or throws: an EOF or error mid-handshake is
        // a failed handshake, and so is running past the deadline.
        internal static void ReadExactOrThrow(IrohStream stream, byte[] buffer, TimeSpan timeout)
        {
            if (stream == null) throw new ArgumentNullException(nameof(stream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));

            var clock = Stopwatch.StartNew();
            int offset = 0;
            while (offset < buffer.Length)
            {
                if (clock.Elapsed > timeout)
                    throw new IOException("Timed out waiting for the stream handshake");
                int read = stream.Read(buffer.AsSpan(offset), PollWindow);
                if (read == IrohStream.ReadTimedOut) continue;
                if (read == IrohStream.EndOfStream) throw new IOException("The peer closed the stream during the handshake");
                if (read < 0) throw new IOException("The stream failed during the handshake");
                offset += read;
            }
        }
    }
}
