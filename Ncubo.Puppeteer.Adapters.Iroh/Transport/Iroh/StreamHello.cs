using System;
using System.IO;
using Choreography.StageManager;

namespace Choreography.Transport.Iroh
{
    // The first bytes on every stream, joiner to inviter:
    //
    //   byte[2]  magic "PS"
    //   byte     version (1)
    //   byte     stream purpose (a ChannelPurpose, or the tell bus)
    //   byte[16] invitation nonce
    //   byte[16] joiner PerformerId
    //
    // followed by one byte back, inviter to joiner: Accepted or Rejected. A
    // connection multiplexes one stream per purpose, so the purpose has to be
    // declared per stream, not per connection; the nonce binds the stream to the
    // invitation the inviter is waiting on; the PerformerId names the peer for
    // the channel, self-asserted here exactly as the HTTPS transport does because
    // the C FFI does not yet expose the authenticated remote EndpointId.
    internal static class StreamHello
    {
        internal const int Length = 2 + 1 + 1 + 16 + 16;
        internal const byte Accepted = 1;
        internal const byte Rejected = 0;

        private const byte Magic0 = (byte)'P';
        private const byte Magic1 = (byte)'S';
        private const byte Version = 1;

        internal static byte[] Encode(byte purpose, Guid nonce, PerformerId performerId)
        {
            if (!IrohStreamPurpose.IsKnown(purpose)) throw new ArgumentException($"Unknown stream purpose {purpose}", nameof(purpose));
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));
            byte[] hello = new byte[Length];
            hello[0] = Magic0;
            hello[1] = Magic1;
            hello[2] = Version;
            hello[3] = purpose;
            nonce.TryWriteBytes(hello.AsSpan(4, 16));
            performerId.ToBytes().CopyTo(hello, 20);
            return hello;
        }

        internal static (byte Purpose, Guid Nonce, PerformerId PerformerId) Decode(byte[] hello)
        {
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            if (hello.Length != Length) throw new IOException("Stream hello has the wrong length");
            if (hello[0] != Magic0 || hello[1] != Magic1) throw new IOException("Stream hello has the wrong magic");
            if (hello[2] != Version) throw new IOException($"Unsupported stream hello version {hello[2]}");
            if (!IrohStreamPurpose.IsKnown(hello[3])) throw new IOException($"Stream hello names an unknown purpose {hello[3]}");

            var nonce = new Guid(hello.AsSpan(4, 16));
            var performerId = PerformerId.From(hello.AsSpan(20, 16).ToArray());
            return (hello[3], nonce, performerId);
        }
    }
}
