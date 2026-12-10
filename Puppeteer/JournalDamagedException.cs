using System;

namespace Puppeteer
{
	// A journal record that fails its checksum while records follow it: damage inside the
	// journal (a bad sector, a bit flipped at rest), not a write torn at its end by a crash.
	// Replaying past it would rebuild a subject with a hole in its history and the acts
	// after the hole applied on top, so the journal is not read past it: the actor does not
	// rehydrate. Recovering is an operator's decision -- restore the journal from a backup
	// or a replica that holds the damaged records intact.
	public sealed class JournalDamagedException : LanguageException
	{
		public string FilePath { get; }
		public long Position { get; }
		public long LastIntactEntryId { get; }

		internal JournalDamagedException(string actorName, string filePath, long position, long lastIntactEntryId)
			: base(
				$"The journal of actor '{actorName}' is damaged: the record at position {position} of '{filePath}' fails its checksum " +
				$"and records follow it (the last intact entry before it is EntryId={lastIntactEntryId}). The journal is not read past " +
				"damage, so the actor does not rehydrate: restore the journal from a backup or a replica that holds these records intact.")
		{
			ArgumentNullException.ThrowIfNull(actorName);
			ArgumentNullException.ThrowIfNull(filePath);

			FilePath = filePath;
			Position = position;
			LastIntactEntryId = lastIntactEntryId;
		}
	}
}
