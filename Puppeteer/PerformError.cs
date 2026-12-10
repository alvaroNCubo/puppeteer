using System;
using System.Runtime.CompilerServices;

namespace Puppeteer
{
	// What a host is told about a Perform* that failed with an exception. It is
	// information about the failed call, not an exception: the original exception
	// still reaches the caller unwrapped, with its own type, so a caller keeps
	// catching it by that type. Observers receive this instance next to the exception
	// (ActorV2.ExecutionFailed), never instead of it.
	//
	// A refused check is not a failure: it returns normally with its EWI output and
	// produces no PerformError.
	//
	// Everything here is text, detached from the parameter pool, so an observer may
	// keep it and read it after the call returned (an asynchronous notifier).
	public abstract class PerformError
	{
		// Exceptions whose PerformError was already built by the invocation that failed.
		// Weak keys: the entry lives exactly as long as the exception does.
		private static readonly ConditionalWeakTable<Exception, PerformError> trail = new ConditionalWeakTable<Exception, PerformError>();

		public string ActorName { get; }

		// Empty when the call was not a check-then-command.
		public string CheckScript { get; }

		public string Script { get; }

		public bool IsQuery { get; }

		// The call's parameters as declarations and values (Parameters.SerializeForTransport).
		// Empty when the call had none.
		public string Arguments { get; }

		// The playbill values the invocation carried, in the same form as Arguments.
		// Empty when the invocation carried none.
		public string Playbill { get; }

		private protected PerformError(string actorName, string checkScript, string script, bool isQuery, string arguments, string playbill)
		{
			ArgumentNullException.ThrowIfNull(actorName);
			ArgumentNullException.ThrowIfNull(checkScript);
			ArgumentNullException.ThrowIfNull(script);
			ArgumentNullException.ThrowIfNull(arguments);
			ArgumentNullException.ThrowIfNull(playbill);

			ActorName = actorName;
			CheckScript = checkScript;
			Script = script;
			IsQuery = isQuery;
			Arguments = arguments;
			Playbill = playbill;
		}

		// Classifies a failure of a Perform*. An exception of the language (an authoring
		// error: the DSL, a parameter that does not match, a contract of the engine) is a
		// LanguageError; anything else was thrown by the domain while the act ran.
		internal static PerformError Classify(Exception exception, string actorName, string checkScript, string script,
			bool isQuery, string arguments, string playbill)
		{
			ArgumentNullException.ThrowIfNull(exception);

			if (exception is LanguageException)
			{
				return new LanguageError(actorName, checkScript, script, isQuery, arguments, playbill);
			}
			if (MisfireTrail.TryFind(exception, out Misfire misfire))
			{
				return new DomainError(actorName, checkScript, script, isQuery, arguments, playbill,
					journaled: true, misfire.EntryId, misfire.OccurredAt, misfire.CommandErrorLine);
			}
			return new DomainError(actorName, checkScript, script, isQuery, arguments, playbill,
				journaled: false, entryId: 0, occurredAt: default, commandErrorLine: string.Empty);
		}

		internal static void Attach(Exception exception, PerformError error)
		{
			ArgumentNullException.ThrowIfNull(exception);
			ArgumentNullException.ThrowIfNull(error);

			trail.AddOrUpdate(exception, error);
		}

		// The PerformError of an exception that left a Perform*. An exception of the
		// language raised before any perform ran (a verb whose parameters do not match its
		// declaration, for instance) has none, and is described without a call context.
		internal static bool TryFind(Exception exception, out PerformError error)
		{
			ArgumentNullException.ThrowIfNull(exception);

			if (trail.TryGetValue(exception, out error)) return true;
			if (exception is LanguageException)
			{
				error = new LanguageError(string.Empty, string.Empty, string.Empty, isQuery: false, string.Empty, string.Empty);
				return true;
			}
			return false;
		}
	}

	// An authoring error: the DSL, the parameters or an engine contract were violated.
	// The script is the server's own constant, so this is never the requester's fault.
	public sealed class LanguageError : PerformError
	{
		internal LanguageError(string actorName, string checkScript, string script, bool isQuery, string arguments, string playbill)
			: base(actorName, checkScript, script, isQuery, arguments, playbill)
		{
		}
	}

	// An exception thrown by the domain while the act ran.
	//
	// Journaled: the failed act occupies a journal entry, and the runtime holds its
	// verdict as a Misfire at EntryId (ActorV2.MisfireObserved, and the misfire plane of
	// the Playbill when it is on). A query, or a failure before the entry was reserved,
	// is not journaled: EntryId is 0, OccurredAt is default and CommandErrorLine is empty.
	public sealed class DomainError : PerformError
	{
		public bool Journaled { get; }

		public long EntryId { get; }

		// The journal entry's own timestamp, as the journal recorded it.
		public DateTime OccurredAt { get; }

		// The DSL line that faulted. Empty when the engine could not attribute it.
		public string CommandErrorLine { get; }

		internal DomainError(string actorName, string checkScript, string script, bool isQuery, string arguments, string playbill,
			bool journaled, long entryId, DateTime occurredAt, string commandErrorLine)
			: base(actorName, checkScript, script, isQuery, arguments, playbill)
		{
			ArgumentNullException.ThrowIfNull(commandErrorLine);
			if (journaled && entryId <= 0) throw new LanguageException($"A journaled DomainError needs an EntryId greater than zero, not {entryId}.");

			Journaled = journaled;
			EntryId = entryId;
			OccurredAt = occurredAt;
			CommandErrorLine = commandErrorLine;
		}
	}

	// Carries the Misfire the handler captured for an exception up to the invocation
	// that builds the PerformError. Both run on the caller's thread before the exception
	// reaches the host.
	internal static class MisfireTrail
	{
		private static readonly ConditionalWeakTable<Exception, Misfire> misfires = new ConditionalWeakTable<Exception, Misfire>();

		internal static void Attach(Exception exception, Misfire misfire)
		{
			ArgumentNullException.ThrowIfNull(exception);
			ArgumentNullException.ThrowIfNull(misfire);

			misfires.AddOrUpdate(exception, misfire);
		}

		internal static bool TryFind(Exception exception, out Misfire misfire)
		{
			ArgumentNullException.ThrowIfNull(exception);
			return misfires.TryGetValue(exception, out misfire);
		}
	}
}
