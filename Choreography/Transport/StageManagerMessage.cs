using System;
using System.IO;
using System.IO.Hashing;
using System.Text;
using Choreography.StageManager;

namespace Choreography.Transport
{
    public enum StageManagerMessageType : byte
    {
        CastingPropose = 1,
        CastingAccept = 2,
        CastingReject = 3,
        DirectorAnnounce = 4,
        Heartbeat = 5,

        CueEvent = 10,
        CueAck = 11,

        ForwardCommand = 20,
        CommandResult = 21,

        RehearsalRequest = 30,
        RehearsalBegin = 31,
        RehearsalChunk = 32,
        RehearsalEnd = 33,
        RehearsalAck = 34,

        MemberJoin = 40,
        MemberJoinAck = 41,
        MemberList = 42,
        MemberExpel = 43,
        MemberLeave = 44,

        // 45 retired (was ActionDefinition; dropped in Phase 6 of the Action
        // refactor — Define records now ride the journal via CueEvent like any
        // other journal entry).

        UsherForward = 50,
        UsherResponse = 51,

        // Phase 5 — Playbill cross-pod replication. Parallel to CueEvent but
        // over the actor's PlaybillStore instead of the journal.
        PlaybillSchemaCue = 60,
        PlaybillCue = 61,

        // Bug 18 — Failover replication gap. In-band re-handshake of the data
        // channels over the Coordination bus after a role rotation.
        // See Choreography/Transport/Messages/RehandshakeMessages.cs.
        RehandshakeRequest = 70,
        RehandshakeProposal = 71,

        // The Tell primitive over a Stage channel. A tell is an actor addressing
        // another actor, not a node coordinating a cluster, so it travels on a channel
        // of its own purpose and never shares the coordination bus.
        TellUtterance = 80,
        TellUtteranceAck = 81
    }

    public abstract class StageManagerMessage
    {
        public PerformerId SenderId { get; }
        public DateTime Timestamp { get; }

        // Stream position where this message's payload ends, set by Deserialize from the
        // payload length the header carries. -1 for a message built locally.
        private long payloadEnd = -1;

        protected StageManagerMessage(PerformerId senderId, DateTime timestamp)
        {
            SenderId = senderId;
            Timestamp = timestamp;
        }

        protected StageManagerMessage(PerformerId senderId) : this(senderId, DateTime.UtcNow) { }

        public abstract StageManagerMessageType MessageType { get; }

        protected abstract void WritePayload(BinaryWriter writer);
        protected abstract void ReadPayload(BinaryReader reader);

        // Whether the payload being read still holds bytes past what the reader has consumed.
        // A field appended at the END of a payload is optional on the wire this way: a reader
        // that predates it stops before it (Deserialize never requires the payload to be
        // consumed whole), and a newer reader asks this before reading it, so a message from a
        // member that predates the field reads as "absent". This is what keeps members of one
        // Stage readable to each other while a rolling deploy runs mixed versions.
        protected bool HasMorePayload(BinaryReader reader)
        {
            if (reader == null) throw new ArgumentNullException(nameof(reader));
            return payloadEnd >= 0 && reader.BaseStream.Position < payloadEnd;
        }

        public byte[] Serialize()
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            writer.Write((byte)MessageType);
            writer.Write(SenderId.ToBytes());
            writer.Write(Timestamp.ToBinary());

            long payloadLengthPos = ms.Position;
            writer.Write((int)0);

            long payloadStart = ms.Position;
            WritePayload(writer);
            long payloadEnd = ms.Position;

            int payloadLength = (int)(payloadEnd - payloadStart);
            ms.Position = payloadLengthPos;
            writer.Write(payloadLength);
            ms.Position = payloadEnd;

            byte[] dataForCrc = ms.ToArray();
            var crc = new Crc32();
            crc.Append(dataForCrc);
            writer.Write(crc.GetCurrentHashAsUInt32());

            return ms.ToArray();
        }

        public static StageManagerMessage Deserialize(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (data.Length < 29 + 4) throw new ArgumentException("Message too short");

            var crc = new Crc32();
            crc.Append(data.AsSpan(0, data.Length - 4));
            uint expectedCrc = crc.GetCurrentHashAsUInt32();

            uint actualCrc = BitConverter.ToUInt32(data, data.Length - 4);
            if (expectedCrc != actualCrc)
                throw new InvalidOperationException("CRC mismatch in StageMessage");

            using var ms = new MemoryStream(data);
            using var reader = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            var messageType = (StageManagerMessageType)reader.ReadByte();
            var senderId = PerformerId.From(reader.ReadBytes(16));
            var timestamp = DateTime.FromBinary(reader.ReadInt64());
            int payloadLength = reader.ReadInt32();
            if (payloadLength < 0 || ms.Position + payloadLength > data.Length - 4)
                throw new InvalidOperationException("Invalid payload length in StageMessage");

            StageManagerMessage message = CreateMessage(messageType, senderId, timestamp);
            message.payloadEnd = ms.Position + payloadLength;
            message.ReadPayload(reader);

            return message;
        }

        private static StageManagerMessage CreateMessage(StageManagerMessageType type, PerformerId senderId, DateTime timestamp)
        {
            return type switch
            {
                StageManagerMessageType.CastingPropose => new CastingPropose(senderId, timestamp),
                StageManagerMessageType.CastingAccept => new CastingAccept(senderId, timestamp),
                StageManagerMessageType.CastingReject => new CastingReject(senderId, timestamp),
                StageManagerMessageType.DirectorAnnounce => new DirectorAnnounce(senderId, timestamp),
                StageManagerMessageType.Heartbeat => new Heartbeat(senderId, timestamp),
                StageManagerMessageType.CueEvent => new CueEvent(senderId, timestamp),
                StageManagerMessageType.CueAck => new CueAck(senderId, timestamp),
                StageManagerMessageType.ForwardCommand => new ForwardCommand(senderId, timestamp),
                StageManagerMessageType.CommandResult => new CommandResult(senderId, timestamp),
                StageManagerMessageType.RehearsalRequest => new RehearsalRequest(senderId, timestamp),
                StageManagerMessageType.RehearsalBegin => new RehearsalBegin(senderId, timestamp),
                StageManagerMessageType.RehearsalChunk => new RehearsalChunk(senderId, timestamp),
                StageManagerMessageType.RehearsalEnd => new RehearsalEnd(senderId, timestamp),
                StageManagerMessageType.RehearsalAck => new RehearsalAck(senderId, timestamp),
                StageManagerMessageType.MemberJoin => new MemberJoin(senderId, timestamp),
                StageManagerMessageType.MemberJoinAck => new MemberJoinAck(senderId, timestamp),
                StageManagerMessageType.MemberList => new MemberListMessage(senderId, timestamp),
                StageManagerMessageType.MemberExpel => new MemberExpel(senderId, timestamp),
                StageManagerMessageType.MemberLeave => new MemberLeave(senderId, timestamp),
                StageManagerMessageType.UsherForward => new UsherJoinRequest(senderId, timestamp),
                StageManagerMessageType.UsherResponse => new UsherJoinResponse(senderId, timestamp),
                StageManagerMessageType.PlaybillSchemaCue => new PlaybillSchemaCue(senderId, timestamp),
                StageManagerMessageType.PlaybillCue => new PlaybillCue(senderId, timestamp),
                StageManagerMessageType.RehandshakeRequest => new RehandshakeRequest(senderId, timestamp),
                StageManagerMessageType.RehandshakeProposal => new RehandshakeProposal(senderId, timestamp),
            StageManagerMessageType.TellUtterance => new TellUtterance(senderId, timestamp),
            StageManagerMessageType.TellUtteranceAck => new TellUtteranceAck(senderId, timestamp),
                _ => throw new InvalidOperationException($"Unknown message type: {type}")
            };
        }
    }
}
