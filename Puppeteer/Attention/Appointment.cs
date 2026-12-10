using System;

namespace Puppeteer.Attention
{
	// How a recurring `remember` ends early. None: the schedule alone bounds it
	// (`times`). Until: it stops as soon as the condition holds. While: it stops as
	// soon as the condition stops holding. Either way the schedule's `times` is the
	// outer bound — whichever comes first.
	internal enum AttentionConditionKind
	{
		None,
		Until,
		While
	}

	// The names the mechanism adds to every activation's arguments. They are readable
	// from the body (`@attempt == @attempts` is "the last one") and never writable —
	// the same contract the system parameter Now already has. A body that declares a
	// parameter with one of these names is refused at arming, because the two would
	// collide in the invocation's argument list.
	internal static class AttentionParameters
	{
		internal const string Attempt = "attempt";
		internal const string Attempts = "attempts";
		internal const string ArmedEntryId = "armedEntryId";
		internal const string ScheduledFor = "scheduledFor";

		// The argument of the terminal sentence `remember settled @appointmentId;`. It is
		// NOT one of the activation's four: a body never sees it, so it is not reserved
		// against the author's vocabulary — it only names the slot the mechanism fills
		// when it journals a settlement.
		internal const string SettledAppointmentId = "appointmentId";

		internal static bool IsReserved(string name)
		{
			ArgumentNullException.ThrowIfNull(name);
			return string.Equals(name, Attempt, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(name, Attempts, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(name, ArmedEntryId, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(name, ScheduledFor, StringComparison.OrdinalIgnoreCase);
		}
	}

	// One commitment the subject made to its own future: the agenda row behind a
	// `remember`. Its identity is the EntryId of the act that armed it — the subject
	// refers to what it promised by pointing at the moment it promised, never by
	// naming the verb (an Action has no name, only an id, and two commitments may
	// share one body).
	//
	// The row is DERIVED state. The intention lives in the journal entry that armed
	// it; the count lives in the arguments of each activation; this row only lets the
	// clock be re-armed without scanning. It lives in memory only (AttentionAgenda) and
	// every rehydration rebuilds it from the journal.
	internal sealed class Appointment
	{
		internal long AppointmentId { get; }
		internal string BodyText { get; }
		// Canonical `name:type, ...` header of the values frozen at arming, and their
		// argument blob — the same two texts a `define action` row carries, so the
		// activation rebuilds them through the parameter plane's own reader.
		internal string FrozenDeclarations { get; }
		internal string FrozenArguments { get; }
		internal DateTime Start { get; }
		// Zero for a one-shot. Ticks because TimeSpan is not a parameter-plane type and
		// ticks is the only representation that is not a normalization: TimeSpan IS a
		// long of ticks, so nothing is converted, only carried.
		internal long FrequencyTicks { get; }
		internal int Times { get; }
		internal AttentionConditionKind ConditionKind { get; }
		internal string ConditionText { get; }

		internal int AttemptsDone { get; set; }
		internal bool Settled { get; set; }

		internal Appointment(
			long appointmentId,
			string bodyText,
			string frozenDeclarations,
			string frozenArguments,
			DateTime start,
			long frequencyTicks,
			int times,
			AttentionConditionKind conditionKind,
			string conditionText)
		{
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			ArgumentException.ThrowIfNullOrWhiteSpace(bodyText);
			ArgumentNullException.ThrowIfNull(frozenDeclarations);
			ArgumentNullException.ThrowIfNull(frozenArguments);
			if (frequencyTicks < 0) throw new LanguageException($"frequencyTicks must be zero or positive, but was {frequencyTicks}.");
			if (times <= 0) throw new LanguageException($"times must be greater than zero, but was {times}.");
			if (frequencyTicks == 0 && times > 1) throw new LanguageException("A commitment without a frequency fires once; times cannot exceed one.");
			if (conditionKind != AttentionConditionKind.None) ArgumentException.ThrowIfNullOrWhiteSpace(conditionText);
			if (conditionKind == AttentionConditionKind.None && conditionText != null) throw new LanguageException("A condition text was given without a condition kind.");

			AppointmentId = appointmentId;
			BodyText = bodyText;
			FrozenDeclarations = frozenDeclarations;
			FrozenArguments = frozenArguments;
			Start = start;
			FrequencyTicks = frequencyTicks;
			Times = times;
			ConditionKind = conditionKind;
			ConditionText = conditionText;
			AttemptsDone = 0;
			Settled = false;
		}

		// The schedule in closed form: scheduled_k = start + (k - 1) x frequency.
		// Nothing accumulates, so a late activation never shifts the next one, and
		// after any downtime the actor can compute exactly which activations it owes.
		internal DateTime ScheduledFor(int attempt)
		{
			if (attempt <= 0) throw new LanguageException($"attempt must be greater than zero, but was {attempt}.");
			return Start.AddTicks(FrequencyTicks * (attempt - 1));
		}

		internal bool IsExhausted => AttemptsDone >= Times;

		internal bool IsPending => !Settled && !IsExhausted;
	}
}
