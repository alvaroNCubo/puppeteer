using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Choreography.Ensemble
{
	// One ORDERED, INDEPENDENTLY ADDRESSABLE channel of a medium. A lane preserves
	// the relative order of the records placed in it, and a consumer may bind to it
	// BY ORDINAL rather than be handed one by the medium. The word names the
	// PROPERTY, never one broker's spelling of it: a Kafka partition is a lane, and
	// so is a queue-per-shard behind a consistent-hash exchange, or one stream of a
	// super-stream.
	//
	// The ordinal is stored shifted by one so default(Lane) IS Unassigned. A lane
	// that was never resolved must not read as lane 0 — that is precisely the
	// mistake that would animate an actor on a channel nobody owns.
	public readonly struct Lane : IEquatable<Lane>
	{
		private readonly int shifted;

		private Lane(int shifted)
		{
			this.shifted = shifted;
		}

		// The absent lane: the medium offers none, or the record arrived without one.
		public static Lane Unassigned => default;

		public static Lane Of(int ordinal)
		{
			if (ordinal < 0)
				throw new ArgumentOutOfRangeException(nameof(ordinal), "A lane ordinal is never negative.");
			return new Lane(ordinal + 1);
		}

		public bool IsAssigned => shifted > 0;

		public int Ordinal => shifted > 0
			? shifted - 1
			: throw new InvalidOperationException(
				"Lane.Unassigned has no ordinal: the medium offers no lanes, or the record was produced without one.");

		public bool Equals(Lane other) => shifted == other.shifted;

		public override bool Equals(object obj) => obj is Lane other && Equals(other);

		public override int GetHashCode() => shifted;

		public static bool operator ==(Lane left, Lane right) => left.shifted == right.shifted;

		public static bool operator !=(Lane left, Lane right) => left.shifted != right.shifted;

		public override string ToString()
			=> shifted > 0 ? (shifted - 1).ToString(CultureInfo.InvariantCulture) : "unassigned";
	}

	// slot -> lane: WHERE a record goes. An INJECTED strategy, mirroring
	// NodePlacement — the host declares it, the ensemble never decides. It must
	// answer identically in every process that touches the medium, because it is
	// the half of the map that MOVES DATA when it changes. The built-in default is
	// slot % laneCount; a host that needs to grow the medium without re-folding
	// identity slots an explicit table in here instead. That table may itself be a
	// replicated single-writer actor — the same elastic corner NodePlacement
	// already describes, one altitude down.
	public delegate Lane LaneAssignment(int slot);

	// The second arrow of the route: from the canonical key an Affinity projects, to
	// the ordered lane of the medium that carries that actor's records.
	//
	//     address ──Formation──► key ──Affinity──► affinity key ──fold──► slot ──LaneAssignment──► lane
	//               (identity)         (co-location)                (FROZEN)              (placement)
	//
	// The slot space is FROZEN and the fold is declared, because this is the half of
	// the route that carries identity: if an actor's slot moved, the actor would
	// change lane behind a running deployment, and a handover would resume the wrong
	// journal. What a deployment is allowed to change is the LaneAssignment (which
	// lane a slot lands on) and, separately, the LaneOwnership (which lanes THIS
	// instance consumes). Those two are routinely confused and must not be:
	//
	//   * LaneAssignment  slot -> lane      identical in every process; MOVES DATA.
	//   * LaneOwnership   lane -> is mine?  per instance; operational; moves NOTHING.
	//
	// A takeover — a second instance assuming a share of the medium — is a change of
	// the SECOND. Nobody's identity is touched by it.
	public sealed class LaneMap
	{
		// The slot space is frozen on purpose and is not a per-deployment tunable: it
		// is the identity-bearing half of the map. 65536 is roomy enough that lane
		// counts divide it evenly in practice, and it never has to be revisited.
		public const int SlotSpace = 65536;

		private readonly LaneAssignment assignment;
		private readonly Lane[] allLanes;

		private LaneMap(Affinity affinity, int laneCount, LaneAssignment assignment)
		{
			this.Affinity = affinity;
			this.LaneCount = laneCount;
			this.assignment = assignment;

			allLanes = new Lane[laneCount];
			for (int ordinal = 0; ordinal < laneCount; ordinal++) allLanes[ordinal] = Lane.Of(ordinal);
		}

		public Affinity Affinity { get; }

		public int LaneCount { get; }

		public IReadOnlyList<Lane> AllLanes => allLanes;

		// LaneMap.Over(affinity).WithLanes(n) — the declaration reads as one phrase,
		// and there is no half-built map: a lane count is required to have one at all.
		public static LaneMapBuilder Over(Affinity affinity)
		{
			ArgumentNullException.ThrowIfNull(affinity);
			return new LaneMapBuilder(affinity);
		}

		internal static LaneMap Build(Affinity affinity, int laneCount, LaneAssignment assignment)
		{
			if (laneCount < 1)
				throw new ArgumentOutOfRangeException(nameof(laneCount), "A medium offers at least one lane.");
			LaneAssignment effective = assignment ?? (slot => Lane.Of(slot % laneCount));
			return new LaneMap(affinity, laneCount, effective);
		}

		// The affinity key of an actor key. Throws for a key the formation did not
		// mint: a foreign key has no affinity, and placing it by guesswork would put
		// an actor on a lane nobody owns. Loud beats silent, as with an unresolved
		// tell binding.
		public string AffinityKeyOf(string actorKey)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(actorKey);
			if (!Affinity.TryProject(actorKey, out string affinityKey))
				throw new InvalidOperationException(
					$"Key '{actorKey}' was not minted by the formation this lane map projects ({Affinity.Description}). "
					+ "A foreign key has no affinity; it cannot be placed on a lane.");
			return affinityKey;
		}

		public int SlotOf(string actorKey) => Fold(AffinityKeyOf(actorKey));

		public Lane LaneOf(string actorKey)
		{
			Lane lane = assignment(SlotOf(actorKey));
			// The assignment is injected, so its answer is validated like any other
			// value crossing a seam: a strategy that returns nothing, or a lane the
			// medium does not have, is a configuration fault and not a record to drop.
			if (!lane.IsAssigned)
				throw new InvalidOperationException(
					"The lane assignment returned Lane.Unassigned; every slot must resolve to a lane.");
			if (lane.Ordinal >= LaneCount)
				throw new InvalidOperationException(
					$"The lane assignment returned lane {lane.Ordinal}, but this map declares {LaneCount} lane(s).");
			return lane;
		}

		// Declare the lanes THIS instance consumes. Nothing about identity changes
		// here — see the type header on the two tables.
		public LaneOwnership Own(params Lane[] lanes)
		{
			ArgumentNullException.ThrowIfNull(lanes);
			if (lanes.Length == 0)
				throw new ArgumentException("An ownership covers at least one lane.", nameof(lanes));
			return new LaneOwnership(this, lanes);
		}

		// The even split: instance `share` of `shares` takes every lane whose ordinal
		// falls to it. Two instances of a medium with twelve lanes own six each, and
		// together they cover it exactly once — which is what makes the pair a
		// complete consumer of the topic during a staged handover.
		public LaneOwnership OwnShare(int share, int shares)
		{
			if (shares < 1)
				throw new ArgumentOutOfRangeException(nameof(shares), "A split has at least one share.");
			if (share < 0 || share >= shares)
				throw new ArgumentOutOfRangeException(nameof(share), $"Share must be in [0, {shares}).");

			List<Lane> mine = new List<Lane>();
			for (int ordinal = 0; ordinal < LaneCount; ordinal++)
			{
				if (ordinal % shares == share) mine.Add(Lane.Of(ordinal));
			}
			if (mine.Count == 0)
				throw new ArgumentOutOfRangeException(nameof(shares),
					$"Splitting {LaneCount} lane(s) into {shares} share(s) leaves share {share} empty; a consumer that owns nothing is a misconfiguration, not a no-op.");
			return new LaneOwnership(this, mine);
		}

		// FNV-1a (32-bit) over the UTF-8 bytes of the affinity key, reduced into the
		// frozen slot space. Three properties are required, and each one rules an
		// alternative out:
		//
		//  * DETERMINISTIC ACROSS PROCESSES. string.GetHashCode is randomised per
		//    process, so a restart would move every actor to another lane — exactly
		//    the failure this map exists to prevent.
		//  * BROKER-NEUTRAL. Reproducing one broker's internal partitioner would tie
		//    the seam to that broker's word for a lane; another medium hashes
		//    differently. The map declares its own function and TELLS the medium
		//    where to put the record.
		//  * PORTABLE. Eight lines over bytes, so a producer written in another
		//    language derives the same lane from the same key.
		//
		// Case: the performer dictionary compares keys OrdinalIgnoreCase, so two
		// spellings differing only in case are ONE actor and must fold alike. The
		// fold therefore upper-cases ASCII letters — on the BYTES, which is exact for
		// ASCII because every byte of a multi-byte UTF-8 sequence has its high bit
		// set and can never fall in the a-z range. Deliberately NOT ToUpperInvariant:
		// its result can move with the Unicode tables of the running runtime, and
		// nothing carrying identity may depend on those. The residue is narrow and
		// worth stating: two keys differing only by NON-ASCII case are one actor in
		// the dictionary but two slots here, so a host addressing in such a script
		// canonicalises the case of its coordinates at the domain edge.
		internal static int Fold(string affinityKey)
		{
			byte[] bytes = Encoding.UTF8.GetBytes(affinityKey);
			uint hash = 2166136261u;
			for (int i = 0; i < bytes.Length; i++)
			{
				byte b = bytes[i];
				if (b >= (byte)'a' && b <= (byte)'z') b -= 32;
				hash ^= b;
				hash *= 16777619u;
			}
			return (int)(hash % SlotSpace);
		}
	}

	// The half-declared map: LaneMap.Over(affinity) has an affinity but not yet a
	// medium to spread it over. It exists only so the declaration reads as one
	// phrase; there is no way to hold an incomplete LaneMap.
	public readonly struct LaneMapBuilder
	{
		private readonly Affinity affinity;

		internal LaneMapBuilder(Affinity affinity)
		{
			this.affinity = affinity;
		}

		public LaneMap WithLanes(int laneCount) => LaneMap.Build(affinity, laneCount, null);

		// The explicit slot -> lane table, for a medium that must grow without
		// re-folding identity.
		public LaneMap WithLanes(int laneCount, LaneAssignment assignment)
		{
			ArgumentNullException.ThrowIfNull(assignment);
			return LaneMap.Build(affinity, laneCount, assignment);
		}
	}

	// Which lanes THIS instance consumes — the operational half of the route, and
	// the one a staged handover actually moves. It touches no identity: an actor
	// whose lane changes owner keeps its key, its journal and its slot. Declared by
	// the host and injected, exactly like NodePlacement one altitude up; the
	// ensemble never negotiates it.
	public sealed class LaneOwnership
	{
		private readonly HashSet<int> owned;
		private readonly Lane[] lanes;

		internal LaneOwnership(LaneMap map, IReadOnlyCollection<Lane> lanes)
		{
			this.Map = map;
			this.owned = new HashSet<int>();
			List<Lane> distinct = new List<Lane>(lanes.Count);
			foreach (Lane lane in lanes)
			{
				if (!lane.IsAssigned)
					throw new ArgumentException("Lane.Unassigned cannot be owned.", nameof(lanes));
				if (lane.Ordinal >= map.LaneCount)
					throw new ArgumentException(
						$"Lane {lane.Ordinal} is outside the {map.LaneCount} lane(s) the map declares.", nameof(lanes));
				if (owned.Add(lane.Ordinal)) distinct.Add(lane);
			}
			this.lanes = distinct.ToArray();
		}

		public LaneMap Map { get; }

		public IReadOnlyList<Lane> Owned => lanes;

		public bool Includes(Lane lane) => lane.IsAssigned && owned.Contains(lane.Ordinal);

		// Does this instance animate that actor? The question the consume side asks
		// AFTER the actor segment of the route has been resolved — never before, since
		// the fold is defined over the actor key and only the selector knows it.
		public bool Animates(string actorKey) => Includes(Map.LaneOf(actorKey));
	}
}
