using System;
using System.IO;
using Choreography.StageManager;

namespace Choreography.Transport
{
    public sealed class CueEvent : StageManagerMessage
    {
        public override StageManagerMessageType MessageType => StageManagerMessageType.CueEvent;

        public long EntryId { get; private set; }
        public byte[] JournalRecord { get; private set; }

        // The EntryId of the record that precedes this one in the SENDER's journal. Every id
        // strictly between the two is absent from that journal because a Distill removed it:
        // an elided entry, whose effect the entries kept already subsume. A receiver whose
        // head lies in [PrecedingEntryId, EntryId) therefore applies this record without
        // waiting for ids that will never come, so a peer that lags, joins late, or follows a
        // node that distilled on its own schedule is not stranded at the hole.
        //
        // The field is optional at the END of the payload (see
        // StageManagerMessage.HasMorePayload). A message without it reads as
        // PrecedingEntryId = EntryId - 1, which is exactly the contiguity a receiver required
        // before the field existed.
        public long PrecedingEntryId { get; private set; }

        public CueEvent(PerformerId senderId, long entryId, byte[] journalRecord)
            : this(senderId, entryId, journalRecord, entryId - 1)
        {
        }

        public CueEvent(PerformerId senderId, long entryId, byte[] journalRecord, long precedingEntryId) : base(senderId)
        {
            if (journalRecord == null) throw new ArgumentNullException(nameof(journalRecord));
            if (precedingEntryId >= entryId)
                throw new ArgumentOutOfRangeException(nameof(precedingEntryId), $"The preceding entry id {precedingEntryId} must be below the entry id {entryId}.");
            EntryId = entryId;
            JournalRecord = journalRecord;
            PrecedingEntryId = precedingEntryId;
        }

        internal CueEvent(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

        protected override void WritePayload(BinaryWriter writer)
        {
            writer.Write(EntryId);
            writer.Write(JournalRecord.Length);
            writer.Write(JournalRecord);
            // Written only across a hole: absent, it reads back as EntryId - 1, so the live
            // stream (contiguous by construction) costs no extra byte.
            if (PrecedingEntryId != EntryId - 1)
                writer.Write(PrecedingEntryId);
        }

        protected override void ReadPayload(BinaryReader reader)
        {
            EntryId = reader.ReadInt64();
            int length = reader.ReadInt32();
            JournalRecord = reader.ReadBytes(length);
            PrecedingEntryId = HasMorePayload(reader) ? reader.ReadInt64() : EntryId - 1;
        }

        // Whether a receiver whose journal ends at headEntryId applies this record next: its
        // head is at or past the sender's predecessor, and below this record.
        public bool FollowsHead(long headEntryId)
        {
            return PrecedingEntryId <= headEntryId && headEntryId < EntryId;
        }
    }

    public sealed class CueAck : StageManagerMessage
    {
        public override StageManagerMessageType MessageType => StageManagerMessageType.CueAck;

        public long EntryId { get; private set; }

        public CueAck(PerformerId senderId, long entryId) : base(senderId)
        {
            EntryId = entryId;
        }

        internal CueAck(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

        protected override void WritePayload(BinaryWriter writer)
        {
            writer.Write(EntryId);
        }

        protected override void ReadPayload(BinaryReader reader)
        {
            EntryId = reader.ReadInt64();
        }
    }
}
