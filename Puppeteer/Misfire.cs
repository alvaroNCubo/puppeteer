using System;

namespace Puppeteer
{
	// The runtime's verdict on one enacted verb that failed, keyed by the journal
	// EntryId the verb occupies.
	//
	// Why this is a separate object and not a column of the journal entry: the
	// journal holds what the actor could have uttered in its own voice. A verdict
	// is not one of those utterances -- it is the runtime's observation ABOUT the
	// actor, phrased in the host runtime's vocabulary (an exception type, a stack).
	// Different voice, different plane. The entry itself therefore stays
	// self-contained and untagged, and replay re-executes it unchanged.
	//
	// EntryId is the join key: everything about WHAT was attempted (the sentence,
	// the argument values) already lives in the journal at that id, so this object
	// deliberately carries none of it.
	public sealed class Misfire
	{
		public string ActorName { get; }

		// The journal entry the failed verb occupies. Always an entry that the
		// enact reserved: a failure that never reached the reservation produces no
		// Misfire at all, because there is no id to speak about.
		public long EntryId { get; }

		// The entry's own timestamp, not the moment the verdict was assembled, so a
		// Misfire and its journal entry agree.
		public DateTime OccurredAt { get; }

		public string ExceptionType { get; }

		public string Message { get; }

		// The DSL line that faulted -- the only locator expressed in the actor's own
		// vocabulary rather than the host runtime's. Empty when the engine could not
		// attribute the failure to a line.
		public string CommandErrorLine { get; }

		// Empty when the exception carried none.
		public string StackTrace { get; }

		public Misfire(string actorName, long entryId, DateTime occurredAt,
			string exceptionType, string message, string commandErrorLine, string stackTrace)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorName);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(exceptionType);
			ArgumentNullException.ThrowIfNull(message);
			ArgumentNullException.ThrowIfNull(commandErrorLine);
			ArgumentNullException.ThrowIfNull(stackTrace);
			if (entryId <= 0) throw new LanguageException($"EntryId {entryId} must be greater than zero.");

			ActorName = actorName;
			EntryId = entryId;
			OccurredAt = occurredAt;
			ExceptionType = exceptionType;
			Message = message;
			CommandErrorLine = commandErrorLine;
			StackTrace = stackTrace;
		}

		// Whether another verdict describes the same failure of the same entry. Under a
		// deterministic domain a misfire reproduces with the same exception type, the
		// same message and the same faulting line, so those three are the identity of
		// a verdict; the stack trace is left out because it changes with every build
		// of the domain and the engine without the failure changing at all.
		//
		// The comparison is exact on purpose. A message that embeds a value the domain
		// draws from outside the act (a clock, an object hash) will not reproduce, and
		// a looser match would hide exactly the divergences this comparison exists to
		// expose; such a message is the domain's to make deterministic.
		public bool SameFailureAs(Misfire other)
		{
			ArgumentNullException.ThrowIfNull(other);

			return EntryId == other.EntryId
				&& string.Equals(ExceptionType, other.ExceptionType, StringComparison.Ordinal)
				&& string.Equals(Message, other.Message, StringComparison.Ordinal)
				&& string.Equals(CommandErrorLine, other.CommandErrorLine, StringComparison.Ordinal);
		}

		// The verdict rendered for a reader: type and message, and the faulting line
		// when the engine could attribute one.
		public string Describe()
		{
			string rendered = $"{ExceptionType}: {Message}";
			if (CommandErrorLine.Length == 0) return rendered;
			return $"{rendered} (at '{CommandErrorLine}')";
		}

		// Builds the verdict from the exception the enact propagated. The exception
		// object itself is NOT retained: it holds live references to domain objects,
		// and this plane must stay a flat, storable record.
		internal static Misfire From(string actorName, long entryId, DateTime occurredAt,
			Exception exception, string commandErrorLine)
		{
			ArgumentNullException.ThrowIfNull(exception);

			Exception cause = Unwrap(exception);

			return new Misfire(
				actorName,
				entryId,
				occurredAt,
				cause.GetType().FullName ?? cause.GetType().Name,
				Truncate(cause.Message ?? string.Empty, MaxMessageLength),
				commandErrorLine ?? string.Empty,
				Truncate(cause.StackTrace ?? string.Empty, MaxStackTraceLength));
		}

		// Upper bounds on the two fields a domain can make arbitrarily large. A verdict
		// is a record, not a dump: past these sizes the tail says nothing a reader needs,
		// and an unbounded field is what lets one pathological failure decide the row
		// width of every backend. Generous enough that an ordinary trace never meets
		// them.
		internal const int MaxMessageLength = 8_000;
		internal const int MaxStackTraceLength = 32_000;

		private const string TruncationMark = " …[truncated]";

		private static string Truncate(string value, int maxLength)
		{
			if (value.Length <= maxLength) return value;
			return value.Substring(0, maxLength - TruncationMark.Length) + TruncationMark;
		}

		// A verb's body reaches its domain method through reflection, so a failure
		// arrives wrapped in the invoker's own exception. That wrapper is the engine's
		// plumbing, not the actor's failure: recorded as-is it would make every verdict
		// read "TargetInvocationException" and say nothing about what actually went
		// wrong. Only that wrapper is unwrapped -- an ordinary exception chain is the
		// domain's own account and its outermost link is the one that was raised.
		internal static Exception Unwrap(Exception exception)
		{
			Exception current = exception;
			while (current is System.Reflection.TargetInvocationException && current.InnerException != null)
			{
				current = current.InnerException;
			}

			return current;
		}
	}
}
