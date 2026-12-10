namespace Choreography.Transport
{
    public enum ChannelPurpose : byte
    {
        Coordination = 1,
        Replication = 2,
        Command = 3,
        Usher = 4,

        // A tell is one actor addressing another. It is not cluster coordination, so it
        // gets its own channel rather than riding the bus the Stage uses to run itself.
        Tell = 5
    }
}
