using System;

namespace Puppeteer
{
	// What every caller of an actor that stopped serving receives. An actor stops when a
	// journal write fails while the process lives: the act already ran in memory, so the
	// memory may be ahead of the journal, and serving any request from it would show a
	// state the journal cannot rebuild. The actor then refuses every command and query
	// until it is rebuilt from its journal: exit it and open a new actor on the same
	// storage, which is the recovery a restart uses.
	//
	// The caller whose write failed receives it too, with IsTheFailedWrite set: for that
	// caller the act's fate is the journal's to tell. Its write may have reached the store
	// before failing, so the rebuilt actor is the one to ask.
	//
	// InnerException is always the storage failure that stopped the actor.
	public sealed class ActorStoppedException : LanguageException
	{
		public string ActorName { get; }
		public bool IsTheFailedWrite { get; }

		internal ActorStoppedException(string actorName, bool isTheFailedWrite, string message, Exception journalFailure)
			: base(message, journalFailure)
		{
			ArgumentNullException.ThrowIfNull(actorName);
			ArgumentNullException.ThrowIfNull(message);

			ActorName = actorName;
			IsTheFailedWrite = isTheFailedWrite;
		}
	}
}
