using System;
using System.Collections.Generic;

namespace Choreography.Ensemble
{
	// Which part of an actor's identity decides CO-LOCATION — the projection that
	// turns a canonical key into an AFFINITY KEY. Formation says how a structured
	// address collapses to the one key that IS the actor's identity; an affinity
	// says which SUBSET of that key two actors have to agree on in order to belong
	// together.
	//
	// It is a STRATEGY that TAKES a formation, never a member of one. Formation's
	// contract is narrow on purpose: it does not move a journal and it does not
	// pick a performer from a signal. Where an identity then LIVES is a concern of
	// the medium and of hosting, so it is declared OUTSIDE the formation — the same
	// way NodePlacement is an injected delegate rather than a method on the
	// ensemble.
	//
	// The projection is computed by DECODING the key, not by re-deriving the
	// address the caller wrote. A formation already carries the inverse of its own
	// encoder, so the affinity key is
	//
	//     Encode(project(Decode(key)))
	//
	// with the formation's OWN encoder on the way back. There is therefore no
	// second serialization rule to keep in step with the first: an affinity key is
	// canonical by exactly the rule that made the identity key canonical. It is
	// also why ONE projection serves every formation — not because they hash alike,
	// but because they are all DECODABLE.
	//
	// Three declared forms, one per shape of choice:
	//
	//     Affinity.Over(formation)                the whole key (nothing to choose)
	//     Affinity.Over(nCube).By("axis", ...)    a subset of NAMED axes
	//     Affinity.Over(tree).ByDepth(k)          the first k levels of the path
	//
	// A Flat key is a single segment and a Graph vertex is Flat-anchored, so both
	// admit only the whole-key form. An NCube buys AXIS locality: every coordinate
	// of the axes left out shares one affinity. A Tree buys SUBTREE locality: a
	// whole subtree shares one affinity.
	//
	// A Graph buys NEITHER, and that is a property of the graph rather than a gap
	// here. Its edges come from an INJECTED adjacency that reads domain state and
	// may answer differently between two calls, so a coordinate derived from
	// adjacency would not be a stable function of identity — and an unstable
	// coordinate silently moves actors while a deployment is running. Traversal
	// locality, when it is wanted, is bought by encoding the community INTO the
	// vertex id: a domain decision taken BEFORE the key exists, not a projection of
	// it afterwards.
	public sealed class Affinity
	{
		private enum Projection
		{
			WholeKey,
			Axes,
			Depth
		}

		private readonly Formation formation;
		private readonly Projection projection;
		// Kept positions, ascending in the formation's own axis order (Axes only).
		private readonly int[] axes;
		// Kept leading path levels (Depth only).
		private readonly int depth;

		private Affinity(Formation formation, Projection projection, int[] axes, int depth)
		{
			this.formation = formation;
			this.projection = projection;
			this.axes = axes;
			this.depth = depth;
			this.Description = Describe(formation, projection, axes, depth);
		}

		public Formation Formation => formation;

		// A stable, human-readable label of what this projection keeps. Diagnostics
		// only — it names the affinity in the error a foreign key raises; it is never
		// journaled and never part of the fold.
		public string Description { get; }

		// The whole key: every actor keys its own affinity. The only form a Flat or a
		// Graph formation admits, and the honest default for the others.
		public static Affinity Over(Formation formation)
		{
			ArgumentNullException.ThrowIfNull(formation);
			return new Affinity(formation, Projection.WholeKey, Array.Empty<int>(), 0);
		}

		// Keep a SUBSET of an NCube's named axes. The subset is a SET: the order the
		// names are written in does not matter, because the kept positions are
		// normalised to the formation's own axis order before they are encoded. So
		// By("a","b") and By("b","a") are the same affinity, which is what makes the
		// declaration safe to re-write without moving a single actor.
		public Affinity By(params string[] axisNames)
		{
			ArgumentNullException.ThrowIfNull(axisNames);
			if (formation.Shape != AddressingShape.FixedArity)
				throw new ArgumentException(
					$"{formation.Name} has no named axes. Keep the whole key with Over(formation)"
					+ (formation.Shape == AddressingShape.Hierarchical ? ", or a path prefix with ByDepth(levels)." : "."),
					nameof(axisNames));
			if (axisNames.Length == 0)
				throw new ArgumentException(
					"An affinity keeps at least one axis; omit By(...) to keep the whole key.", nameof(axisNames));

			List<int> kept = new List<int>(axisNames.Length);
			foreach (string name in axisNames)
			{
				if (string.IsNullOrWhiteSpace(name))
					throw new ArgumentException("An axis name must be non-empty.", nameof(axisNames));
				int position = formation.PositionOf(name);
				if (position < 0)
					throw new ArgumentException($"{formation.Name} has no dimension named '{name}'.", nameof(axisNames));
				if (kept.Contains(position))
					throw new ArgumentException($"Dimension '{name}' is named twice; an affinity is a SET of axes.", nameof(axisNames));
				kept.Add(position);
			}
			kept.Sort();
			return new Affinity(formation, Projection.Axes, kept.ToArray(), 0);
		}

		// Keep the first `levels` levels of a Tree path, so a whole SUBTREE shares one
		// affinity key. A node shallower than `levels` projects onto its own full
		// path, which means that with levels = 2 an ancestor at depth 1 does NOT share
		// the affinity of the subtree beneath it. That is not an accident to work
		// around: `levels` is declared at the depth where a subtree is the unit of
		// ownership, and above that depth there is no subtree to own.
		public Affinity ByDepth(int levels)
		{
			if (formation.Shape != AddressingShape.Hierarchical)
				throw new ArgumentException(
					$"{formation.Name} is not a hierarchical formation; ByDepth is the Tree's projection."
					+ (formation.Shape == AddressingShape.FixedArity ? " Name the axes with By(...) instead." : string.Empty),
					nameof(levels));
			if (levels < 1)
				throw new ArgumentOutOfRangeException(nameof(levels),
					"A path prefix keeps at least one level; omit ByDepth(...) to keep the whole path.");
			return new Affinity(formation, Projection.Depth, Array.Empty<int>(), levels);
		}

		// The affinity key of an actor key. False when the key was not minted by this
		// formation — a foreign key (a raw GetOrCreate(id) mixed into a structured
		// ensemble) has no affinity, and guessing one would place an actor somewhere
		// nobody owns. How loud that is, is the caller's decision.
		public bool TryProject(string actorKey, out string affinityKey)
		{
			affinityKey = string.Empty;
			if (string.IsNullOrEmpty(actorKey)) return false;
			if (!formation.TryDecode(actorKey, out string[] segments)) return false;

			switch (projection)
			{
				case Projection.WholeKey:
					// Decoding already proved the key is this formation's, and
					// re-encoding every segment would only reproduce it.
					affinityKey = actorKey;
					return true;

				case Projection.Axes:
					// A complete address only: a key with the wrong number of segments
					// did not come from this NCube, whatever else it decoded into.
					if (segments.Length != formation.Arity) return false;
					string[] kept = new string[axes.Length];
					for (int i = 0; i < axes.Length; i++) kept[i] = segments[axes[i]];
					affinityKey = formation.Encode(kept);
					return true;

				case Projection.Depth:
					int take = Math.Min(depth, segments.Length);
					string[] prefix = new string[take];
					Array.Copy(segments, prefix, take);
					affinityKey = formation.Encode(prefix);
					return true;

				default:
					return false;
			}
		}

		private static string Describe(Formation formation, Projection projection, int[] axes, int depth)
		{
			switch (projection)
			{
				case Projection.Axes:
					string[] names = new string[axes.Length];
					for (int i = 0; i < axes.Length; i++) names[i] = formation.NameAt(axes[i]);
					return $"{formation.Name} by [{string.Join(", ", names)}]";
				case Projection.Depth:
					return $"{formation.Name} by the first {depth} path level(s)";
				default:
					return $"{formation.Name} by the whole key";
			}
		}
	}
}
