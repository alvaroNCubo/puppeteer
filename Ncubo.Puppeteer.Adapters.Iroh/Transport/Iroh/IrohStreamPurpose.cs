using System;

namespace Choreography.Transport.Iroh
{
    // What a stream on a peer connection carries. The four Stage purposes map
    // one-to-one onto ChannelPurpose; the tell bus is a fifth kind of stream that
    // rides the SAME connection but is not an IStageManagerChannel, so it takes a byte
    // outside the enum's range rather than a new enum member the Stage would have
    // to know about.
    internal static class IrohStreamPurpose
    {
        internal const byte TellBus = 0x80;

        internal static bool IsKnown(byte purpose)
        {
            return purpose == TellBus || Enum.IsDefined(typeof(ChannelPurpose), purpose);
        }

        internal static byte Of(ChannelPurpose purpose)
        {
            return (byte)purpose;
        }

        internal static ChannelPurpose ToChannelPurpose(byte purpose)
        {
            if (!Enum.IsDefined(typeof(ChannelPurpose), purpose))
                throw new ArgumentException($"Stream purpose {purpose} is not a ChannelPurpose", nameof(purpose));
            return (ChannelPurpose)purpose;
        }
    }
}
