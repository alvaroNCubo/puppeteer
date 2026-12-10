using System;

namespace Puppeteer
{
	// Why a replay of the journal stopped instead of serving the state it was building.
	//
	// A journaled verb carries no outcome, and its text is immutable, so when its
	// re-execution behaves differently from the live run the cause is never the
	// record: it is the domain the record is replayed against. Each kind names the
	// one observation that made the contradiction visible.
	public enum ReplaySuspensionKind
	{
		// A journaled record could not be parsed, resolved or otherwise prepared by
		// the replaying version before any execution took place. An admitted act was
		// well-formed against the version that admitted it, so this is a divergence
		// by construction: no verdict is needed, or consulted, to classify it.
		RecordNotReapplied,

		// Re-execution threw and no misfire plane is on, so nothing can say whether
		// the act failed the same way live. Only the join path treats this as a
		// contradiction; a primary without the plane keeps its permissive replay.
		UnverifiableFailure,

		// Re-execution threw, the plane is on, and it holds no verdict for the entry:
		// the act did not fail when it was enacted.
		UnrecordedFailure,

		// Re-execution threw and the plane holds a verdict for the entry, but not the
		// one observed: a different exception type, message or faulting line.
		DifferentFailure,

		// Re-execution succeeded where the plane holds a verdict: the replaying
		// version applies whole an act the live run left partial, so the rebuilt
		// state silently diverges from the one that was served.
		MisfireNoLongerReproduces
	}

	// The typed reason a replay was suspended, keyed by the journal entry it stopped
	// at. Held by the actor as a latch (a suspended replay is never resumed), and
	// surfaced through the hosting hooks so the operator watching a rollout, and the
	// alerting behind it, learn what stopped the release rather than only that it
	// stopped. The verdicts are carried as rendered text so the reason stays a flat
	// record that can be logged or shipped as it is.
	public sealed class ReplaySuspension
	{
		public ReplaySuspensionKind Kind { get; }

		public long EntryId { get; }

		// The verdict the plane holds for the entry, rendered; empty when none is held.
		public string HeldVerdict { get; }

		// The failure the replay observed at the entry, rendered; empty when the
		// re-execution did not throw.
		public string ObservedFailure { get; }

		public string Message { get; }

		public ReplaySuspension(ReplaySuspensionKind kind, long entryId, string heldVerdict, string observedFailure)
		{
			ArgumentNullException.ThrowIfNull(heldVerdict);
			ArgumentNullException.ThrowIfNull(observedFailure);
			if (entryId <= 0) throw new LanguageException($"EntryId {entryId} must be greater than zero.");

			Kind = kind;
			EntryId = entryId;
			HeldVerdict = heldVerdict;
			ObservedFailure = observedFailure;
			Message = Compose(kind, entryId, heldVerdict, observedFailure);
		}

		private static string Compose(ReplaySuspensionKind kind, long entryId, string heldVerdict, string observedFailure)
		{
			string prefix = $"Replay suspended at EntryId {entryId}";
			switch (kind)
			{
				case ReplaySuspensionKind.RecordNotReapplied:
					return $"{prefix}: the replaying version could not re-apply a journaled record before executing it. An admitted act was well-formed when it was admitted, so this is a divergence of the domain version. Cause: {observedFailure}";
				case ReplaySuspensionKind.UnverifiableFailure:
					return $"{prefix}: the replaying version could not re-execute a journaled act and no misfire plane is on to say whether it failed the same way live. Observed: {observedFailure}";
				case ReplaySuspensionKind.UnrecordedFailure:
					return $"{prefix}: a journaled act failed on replay and the misfire plane holds no verdict for it, so it did not fail when it was enacted. Observed: {observedFailure}";
				case ReplaySuspensionKind.DifferentFailure:
					return $"{prefix}: a journaled act failed on replay with a verdict other than the one held for it. Held: {heldVerdict}. Observed: {observedFailure}";
				case ReplaySuspensionKind.MisfireNoLongerReproduces:
					return $"{prefix}: a journaled act that misfired when it was enacted now succeeds on replay, so the rebuilt state would apply whole what the live run left partial. Held: {heldVerdict}";
				default:
					throw new LanguageException($"Unknown replay suspension kind '{kind}'.");
			}
		}
	}
}
