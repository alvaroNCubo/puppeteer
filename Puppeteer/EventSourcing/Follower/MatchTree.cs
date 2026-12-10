using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.Interpreter;
using Puppeteer.EventSourcing.Interpreter.Libraries;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Puppeteer.EventSourcing.Follower
{
	// Step 4 of the checkpoint redesign (notes/reactions-checkpoint-policy.md):
	// snapshot of an OPEN coverage match (an anchor whose coverage tuple has not yet
	// fully closed, or closed but parked by .Aged). This is what gets serialized for
	// the cold-start of a pure replication consumer (a downstream that cannot rewind):
	// on restart these nodes are reconstructed and the work resumes at the front,
	// without re-reading the Journal.
	internal class CoverageMatchSnapshot
	{
		internal long AnchorEntryId { get; set; }
		internal DateTime AnchorOccurredAt { get; set; }
		internal List<string> RemainingObligations { get; set; }
		internal bool PendingSettle { get; set; }
		internal DateTime LastConfirmOccurredAt { get; set; }
		internal List<long> AccumulatedConfirmIds { get; set; }
	}

	// Coverage snapshot codec. Internal format (NOT user-facing), one line per match,
	// culture-invariant: obligations (arbitrary domain strings) are Base64-encoded to
	// avoid collision with the separators. One line:
	//   anchorId|occurredAtTicks|pendingSettle(0/1)|lastConfirmTicks|cid,cid,...|oblB64,oblB64,...
	internal static class CoverageSnapshotCodec
	{
		internal static string Encode(List<CoverageMatchSnapshot> snapshots)
		{
			ArgumentNullException.ThrowIfNull(snapshots);
			var sb = new System.Text.StringBuilder();
			foreach (var s in snapshots)
			{
				sb.Append(s.AnchorEntryId).Append('|');
				sb.Append(s.AnchorOccurredAt.Ticks).Append('|');
				sb.Append(s.PendingSettle ? '1' : '0').Append('|');
				sb.Append(s.LastConfirmOccurredAt.Ticks).Append('|');
				if (s.AccumulatedConfirmIds != null)
				{
					for (int i = 0; i < s.AccumulatedConfirmIds.Count; i++)
					{
						if (i > 0) sb.Append(',');
						sb.Append(s.AccumulatedConfirmIds[i]);
					}
				}
				sb.Append('|');
				if (s.RemainingObligations != null)
				{
					for (int i = 0; i < s.RemainingObligations.Count; i++)
					{
						if (i > 0) sb.Append(',');
						sb.Append(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(s.RemainingObligations[i] ?? string.Empty)));
					}
				}
				sb.Append('\n');
			}
			return sb.ToString();
		}

		internal static List<CoverageMatchSnapshot> Decode(string blob)
		{
			var result = new List<CoverageMatchSnapshot>();
			if (string.IsNullOrEmpty(blob)) return result;

			string[] lines = blob.Split('\n');
			foreach (string line in lines)
			{
				if (string.IsNullOrWhiteSpace(line)) continue;
				string[] parts = line.Split('|');
				if (parts.Length < 6) continue;

				var snap = new CoverageMatchSnapshot
				{
					AnchorEntryId = long.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture),
					AnchorOccurredAt = new DateTime(long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)),
					PendingSettle = parts[2] == "1",
					LastConfirmOccurredAt = new DateTime(long.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture)),
					AccumulatedConfirmIds = new List<long>(),
					RemainingObligations = new List<string>(),
				};

				if (parts[4].Length > 0)
				{
					foreach (string cid in parts[4].Split(','))
						snap.AccumulatedConfirmIds.Add(long.Parse(cid, System.Globalization.CultureInfo.InvariantCulture));
				}
				if (parts[5].Length > 0)
				{
					foreach (string ob in parts[5].Split(','))
						snap.RemainingObligations.Add(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(ob)));
				}
				result.Add(snap);
			}
			return result;
		}
	}

	internal class MatchNode
	{
		internal long EntryId { get; set; }
		internal DateTime OccurredAt { get; set; }
		internal Parameters CapturedParams { get; set; }
		internal ReactionEngine Engine { get; set; }
		internal int CurrentDepth { get; set; }
		internal List<MatchNode> Children { get; set; }
		internal MatchNode Parent { get; set; }
		internal long LastExpansionAttemptEntryId { get; set; }

		// Many (K.1): accumulation of matched event IDs at this level
		internal List<long> AccumulatedEventIds { get; set; }
		internal int AccumulatedCount { get; set; }

		// The bucket a Many node is for: the values of its Seek's pattern variables ('$x'),
		// rendered as one key. A reused pattern variable is one logical variable, so the
		// members of one Many trajectory agree on every '$x' its Seek binds; a Seek that binds
		// none keeps a single bucket under its parent (empty key). null on non-Many nodes.
		internal string ManyKey { get; set; }

		// I.time: temporal anchor of the last accumulated event. For TimeSpan windows,
		// the window slides with the recent activity of the Many parent, just as the
		// EntryId anchor slides with AccumulatedEventIds.Last().
		// Default = OccurredAt at node creation; updated on every accumulate.
		internal DateTime LastAccumulatedOccurredAt { get; set; }

		// K.2: advancement gate for Exact-family nodes. Default true (backward
		// compat — regular and Many nodes are advanceable as soon as created). For
		// Exact nodes it is set false at eager-creation and true when the window
		// closes with count == expected (lazy success). ExpandExistingMatches
		// skips parents with IsAdvanceable=false (Exact not yet closed/satisfied).
		internal bool IsAdvanceable { get; set; } = true;

		// ForEach (F1b/F2): set of pending obligations for this captor node.
		// Materialized when the captor Seek matches = cartesian product of the
		// source collections (tuple keys). A coverage Seek discharges keys as it
		// matches; when the set is empty, it fires the complete match. null if the
		// Reaction has no ForEach or this node is not the captor.
		internal HashSet<string> RemainingObligations { get; set; }

		// F3 .Aged: the match at this node is COMPLETE but its closing event has not yet
		// aged 'span' relative to the front, so it does not fire. It stays parked; the
		// per-event tick fires it when the front advances far enough. Not a coverage
		// notion: any closing leg (coverage discharge, Many threshold, Exact count or a
		// plain regular leg) parks the same way, because the settling gate is declared on
		// the closing Seek and says nothing about how that Seek closes.
		internal bool PendingSettle { get; set; }

		// F3 .Aged: the state frozen when the match parked. The settle delays the EFFECT
		// of a complete match, never its CONTENT — so what fires later is what the match
		// held at completion, not what its chain grew into during the window.
		//   * SettleAnchorOccurredAt: OccurredAt of the event that CLOSED the match. It is
		//     the age reference; taking it live would let a Many leg that keeps folding
		//     matching events push its own anchor forward and never settle (starvation).
		//   * SettleEventIds / SettleCheckpoint: the elide/skip batch and the per-level
		//     resume cursor as collected at completion. A non-coverage Many leg (and any
		//     Many ancestor) keeps accumulating after it closes; re-collecting them at
		//     firing time would widen the batch beyond the match and could reach the
		//     journal tail — breaking the very "do not elide the last record" invariant
		//     this gate exists to uphold. Coverage stops accumulating on its own (the
		//     obligation set is exhausted), which is why it never needed the freeze.
		internal DateTime SettleAnchorOccurredAt { get; set; }
		internal List<long> SettleEventIds { get; set; }
		internal Dictionary<int, long> SettleCheckpoint { get; set; }

		// The journaled invocation arguments of the entry that opened this node (the same entry
		// whose OccurredAt the node records). Kept only when a later Seek's Where reads them as
		// 'SeekName.@name'; null otherwise, and on a node restored from a coverage snapshot.
		internal Parameters EntryArguments { get; set; }

		internal MatchNode()
		{
			Children = new List<MatchNode>();
		}
		internal void Clear()
		{
			EntryId = 0;
			OccurredAt = default;
			CapturedParams = null;
			Engine = null;
			CurrentDepth = 0;
			Children.Clear();
			if (Children.Capacity > 4)
				Children.TrimExcess();
			Parent = null;
			LastExpansionAttemptEntryId = 0;
			AccumulatedEventIds = null;
			AccumulatedCount = 0;
			ManyKey = null;
			LastAccumulatedOccurredAt = default;
			IsAdvanceable = true;
			RemainingObligations = null;
			PendingSettle = false;
			SettleAnchorOccurredAt = default;
			SettleEventIds = null;
			SettleCheckpoint = null;
			EntryArguments = null;
		}

		internal void AccumulateEventId(long entryId, DateTime occurredAt)
		{
			if (AccumulatedEventIds == null)
				AccumulatedEventIds = new List<long>();
			AccumulatedEventIds.Add(entryId);
			AccumulatedCount++;
			LastAccumulatedOccurredAt = occurredAt;
		}
	}
	internal class MatchNodePool
	{
		private readonly Queue<MatchNode> pool = new Queue<MatchNode>();
		private readonly int maxSize;
		private int count;

		internal MatchNodePool(int maxSize = 1024)
		{
			if (maxSize <= 0) throw new ArgumentException("Max size must be greater than zero.");
			this.maxSize = maxSize;
		}

		internal MatchNode Rent()
		{
			if (pool.Count > 0)
			{
				return pool.Dequeue();
			}
			count++;
			return new MatchNode();
		}

		internal void Return(MatchNode node)
		{
			if (node == null) return;

			node.Clear();
			if (count <= maxSize)
				pool.Enqueue(node);
			else
				count--;
		}
	}
	internal class MatchTree
	{
		private readonly List<MatchNode> roots;
		private readonly MatchNodePool nodePool;
		private readonly ActorHandler actorHandler;
		private readonly ReactionAction reactionAction;
		private readonly HydrationMode hydrationMode;
		private readonly int untilSeekIndex;
		private readonly int maxDepth;
		private readonly int staleNodeThreshold;
		private readonly CheckpointVector checkpointVector;
		private readonly DB.DiaryStorage diaryStorage;
		private readonly long reactionId;
		private readonly ForEachSpec forEachSpec;

		private long totalNodesPruned = 0;
		private long totalNodesCreated = 0;

		// Router support: live count of open MatchNodes per trajectory depth. Maintained
		// incrementally (++ at each node creation via CountNodeCreated, -- in PruneNode),
		// so the forward router can skip a Seek level k>0 when no cursor sits at depth
		// k-1 (there is no predecessor to expand). Indexed by MatchNode.CurrentDepth;
		// sized to the hard depth cap. Not consumed until routing is wired in; kept exact
		// regardless so the router can trust it.
		private readonly long[] openNodesAtDepth;

		// Reusable buffers to avoid allocations in hot paths
		private readonly Dictionary<int, long> _checkpointBuffer = new Dictionary<int, long>();
		private readonly List<MatchNode> _nodesAtDepthBuffer = new List<MatchNode>();
		private readonly List<MatchNode> _staleNodesBuffer = new List<MatchNode>();

		// Many buckets by (parent, Seek, key of its pattern variables). An index rather than
		// a scan of the parent's children, because a Seek that groups by a variable keeps
		// one bucket per distinct value and a scan would make every match O(buckets).
		// Maintained where a Many node is created and in PruneNode, its sole remover.
		private readonly Dictionary<ManyBucketId, MatchNode> manyBuckets = new Dictionary<ManyBucketId, MatchNode>();
		private readonly Dictionary<ReactionEngine, string[]> manyKeyNames = new Dictionary<ReactionEngine, string[]>();

		private readonly record struct ManyBucketId(MatchNode Parent, ReactionEngine Engine, string Key);

		internal MatchTree(ActorHandler actorHandler, ReactionAction reactionAction, HydrationMode hydrationMode, int untilSeekIndex, CheckpointVector checkpointVector = null, DB.DiaryStorage diaryStorage = null, long reactionId = 0, int poolSize = 1024, int maxDepth = 100, int staleNodeThreshold = 1000, ForEachSpec forEachSpec = null)
		{
			ArgumentNullException.ThrowIfNull(actorHandler);
			ArgumentNullException.ThrowIfNull(reactionAction);

			if (untilSeekIndex < -1) throw new ArgumentException("untilSeekIndex must be -1 or greater.", nameof(untilSeekIndex));
			if (poolSize <= 0) throw new ArgumentException("poolSize must be greater than zero.", nameof(poolSize));
			if (maxDepth <= 0) throw new ArgumentException("maxDepth must be greater than zero.", nameof(maxDepth));
			if (staleNodeThreshold <= 0) throw new ArgumentException("staleNodeThreshold must be greater than zero.", nameof(staleNodeThreshold));

			this.actorHandler = actorHandler;
			this.reactionAction = reactionAction;
			this.hydrationMode = hydrationMode;
			this.untilSeekIndex = untilSeekIndex;
			this.maxDepth = maxDepth;
			this.staleNodeThreshold = staleNodeThreshold;
			this.checkpointVector = checkpointVector;
			this.diaryStorage = diaryStorage;
			this.reactionId = reactionId;
			this.forEachSpec = forEachSpec;
			this.roots = new List<MatchNode>();
			this.nodePool = new MatchNodePool(poolSize);
			this.openNodesAtDepth = new long[maxDepth];
		}

		internal long TotalNodesPruned => totalNodesPruned;
		internal long TotalNodesCreated => totalNodesCreated;

		// Router support: number of open cursors currently sitting at `depth`. Out-of-range
		// depths report 0 (nothing to expand there). See openNodesAtDepth.
		// What a match whose action faults does to the per-seek checkpoint. A Cue reports the
		// fault and continues past the entry, so the match is consumed and the checkpoint moves
		// as if the action had run (a restart does not run it again). A Job stops at the fault,
		// so the checkpoint stays before the match and the resume reads its entry again. Set by
		// the Reaction from its mode.
		internal bool ConsumesFaultedMatch { get; set; }

		internal long OpenNodesAtDepth(int depth)
		{
			if (depth < 0 || depth >= openNodesAtDepth.Length) return 0;
			return openNodesAtDepth[depth];
		}

		// Single choke point for node creation accounting: bumps the lifetime counter and
		// the per-depth open count. Every site that adds a MatchNode to the tree calls this
		// (with CurrentDepth already set); PruneNode is the sole decrementer.
		private void CountNodeCreated(MatchNode node)
		{
			totalNodesCreated++;
			int d = node.CurrentDepth;
			if (d >= 0 && d < openNodesAtDepth.Length) openNodesAtDepth[d]++;
		}
		internal void TryMatchAtLevel(int level, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram = null, bool cachedProgramIsCanonical = false)
		{
			ArgumentNullException.ThrowIfNull(eventData);
			ArgumentNullException.ThrowIfNull(engines);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
			ArgumentNullException.ThrowIfNull(symbolTable);

			// Check the depth limit.
			if (level >= maxDepth)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree.Optimization] Max depth {maxDepth} reached at level {level}, skipping");
#endif
				return;
			}

			// Per-event window/settle housekeeping has been lifted to TickHousekeeping,
			// invoked once per event by ReplayEvent BEFORE the per-level dispatch — so it
			// runs regardless of which Seek levels are attempted. This is the prerequisite
			// for event routing (skipping levels an event's ActionId cannot satisfy) to
			// preserve window/settle firing timing.

			// Decide which mode applies at this level.
			HydrationMode effectiveMode = GetEffectiveModeForLevel(level);

			// Select the strategy based on the effective mode for this level.
			if (effectiveMode == HydrationMode.Shared)
			{
				ProcessBreadthFirst(level, eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);

				// Prune stale nodes in BFS.
				PruneStaleNodes(eventData.EntryId);
			}
			else // HydrationMode.Independent
			{
				ProcessDepthFirst(level, eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}
		}

		// Per-event housekeeping, lifted out of TryMatchAtLevel's former `level == 0`
		// special case so it runs EXACTLY ONCE per event, before the per-level match
		// dispatch and independent of which Seek levels are attempted. It advances the
		// journal front for the pending-window machinery: TickPendingExactNodes closes
		// expired Exact/None/Within windows (may fire at a FinalSeek or prune on a count
		// mismatch); TickPendingSettle ages the .Aged settling gates. Kept separate
		// from the match attempts so that, once event routing skips levels, window/settle
		// firing timing stays identical to the naive full-level scan.
		//
		// Order matters: the Exact tick can CLOSE a window and thereby complete (and park) a
		// match at this same event, so the settle tick runs after it — a closure whose
		// closing event is already 'span' behind the front settles on arrival rather than
		// waiting for one more event.
		internal void TickHousekeeping(long currentEntryId, DateTime currentOccurredAt)
		{
			TickPendingExactNodes(currentEntryId, currentOccurredAt);
			TickPendingSettle(currentOccurredAt);
		}

		private HydrationMode GetEffectiveModeForLevel(int level)
		{
			HydrationMode effectiveMode;

			// If untilSeekIndex is -1, there is no transition; use the primary mode at every level.
			if (untilSeekIndex < 0)
			{
				effectiveMode = hydrationMode;
			}
			// The specified mode applies up to and including the Seek indicated by untilSeekIndex.
			else if (level <= untilSeekIndex)
			{
				effectiveMode = hydrationMode;
			}
			else
			{
				// After the indicated Seek, switch to the alternate mode.
				effectiveMode = hydrationMode == HydrationMode.Shared ? HydrationMode.Independent : HydrationMode.Shared;
			}

#if DEBUG
			System.Diagnostics.Debug.WriteLine($"[MatchTree.GetEffectiveModeForLevel] level={level}, untilSeekIndex={untilSeekIndex}, primaryMode={hydrationMode}, effectiveMode={effectiveMode}");
#endif

			return effectiveMode;
		}

		private void ProcessBreadthFirst(int level, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			if (level == 0)
			{
				TryMatchAtRoot(eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}
			else
			{
				// Intermediate level: try to expand existing matches.
				ExpandExistingMatches(level, eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}
		}

		private void ProcessDepthFirst(int level, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			// DFS (Depth-First Search): depth-first strategy.
			// - When a match is found, immediately try to descend to the next levels.
			// - Early pruning: if a level fails, the whole branch is discarded.
			// - Does not keep multiple branches active simultaneously (unlike BFS).
			//
			// NOTE ON REHYDRATION:
			// The current implementation uses the same SymbolTable at every level (stateless).
			// In the future, when stateful Reactions are introduced:
			// - Each DFS branch should have its own actor rehydration.
			// - A pool of rehydration contexts would be required.
			// - Each node would store a reference to its rehydration context.

			if (level == 0)
			{
				// At level 0, create root nodes the same way BFS does.
				TryMatchAtRoot(eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}
			else
			{
				// At intermediate levels, try to expand nodes from the previous level
				// but process each branch fully before moving on to the next one.
				ExpandExistingMatchesDepthFirst(level, eventData, engines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}

			// Prune stale nodes in DFS (same as BFS).
			// Without this, partial matches at intermediate levels persist indefinitely.
			PruneStaleNodes(eventData.EntryId);
		}

		private void ExpandExistingMatchesDepthFirst(int level, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			// Check that the engine for this level exists.
			if (level >= engines.Count) return;

			var engine = engines[level];
			if (engine.Patterns.Count == 0) return;

			int previousLevel = level - 1;
			var nodesToExpand = GetNodesAtDepth(previousLevel);

			// DFS: process each node independently.
			// Instead of expanding all nodes in parallel (BFS),
			// we fully process each branch before moving on to the next.
			foreach (var node in nodesToExpand)
			{
				// Do not expand a node with the same event that created it.
				if (node.EntryId == eventData.EntryId)
				{
					continue;
				}

				// K.1: gate advancement out of a Many parent until its AtLeast
				// threshold is met. A Many parent without AtLeast has threshold=1
				// and is satisfied as soon as its first match accumulates, so the
				// gate is a no-op for the default case.
				if (node.Engine != null && node.Engine.IsMany)
				{
					int parentThreshold = node.Engine.AtLeastCount ?? 1;
					if (node.AccumulatedCount < parentThreshold)
					{
						continue;
					}
				}

				// K.2: gate by advanceability. Exact parents that have not yet
				// closed/satisfied their window do not allow advancing to the next
				// level. Satisfaction is established in TickPendingExactNodes
				// when the window closes with count == expected.
				if (node.Engine != null && node.Engine.IsExact && !node.IsAdvanceable)
				{
					continue;
				}

				// I.entry / I.time: gate by window. Anchor is the parent's last
				// active EntryId/OccurredAt (last accumulated for Many, creation
				// for regular). Window closes naturally when an event arrives past
				// anchor + entries (I.entry) or anchor + span (I.time).
				if (engine.WithinEntries.HasValue)
				{
					long anchor = GetParentAnchorEntryId(node);
					if (eventData.EntryId - anchor > engine.WithinEntries.Value)
					{
						continue;
					}
				}
				else if (engine.WithinTime.HasValue)
				{
					DateTime anchor = GetParentAnchorOccurredAt(node);
					if (eventData.OccurredAt - anchor > engine.WithinTime.Value)
					{
						continue;
					}
				}

				// K.2: Exact at this level — accumulate or eager-fail against the
				// parent's eager-created Exact-child.
				if (engine.IsExact)
				{
					TryMatchOrAccumulateExact(parent: node, level: level, engine: engine, eventData: eventData, engines: engines, script: script, symbolTable: symbolTable, cachedProgram: cachedProgram, cachedProgramIsCanonical: cachedProgramIsCanonical);
					continue;
				}

				// K.1: Many at this level — accumulate-or-create; do not branch.
				if (engine.IsMany)
				{
					TryMatchOrAccumulateMany(parent: node, level: level, engine: engine, eventData: eventData, engines: engines, script: script, symbolTable: symbolTable, cachedProgram: cachedProgram, cachedProgramIsCanonical: cachedProgramIsCanonical);
					continue;
				}

				// Phase A: same shape as BFS — count one SeekEntered per
				// parent node attempted at this level.
				engine.IncrementSeekEntered();

				var parameters = actorHandler.ParametersPool.Rent();
				// Lifecycle guard (see TryMatchAtRoot): once transferred to a node, PruneNode is the
				// bag's sole releaser; the catch must not return it again.
				bool bagHandled = false;
				try
				{
					// Copy the accumulated parameters from the parent.
					CopyParameters(node.CapturedParams, parameters);

					bool allMatched = true;

					// All engine patterns must match against the SAME script.
					for (int i = 0; i < engine.Patterns.Count; i++)
					{
						var pattern = engine.Patterns[i];
						bool matched = pattern.Match(script, eventData.OccurredAt, parameters, symbolTable, cachedProgram, cachedProgramIsCanonical);
						if (!matched)
						{
							allMatched = false;
							break;
						}
					}

					if (allMatched && !EvaluateWhereIfPresent(engine, parameters, symbolTable, eventData, node))
					{
						allMatched = false;
					}

					if (allMatched)
					{
						engine.IncrementSeekMatched();
#if DEBUG
						System.Diagnostics.Debug.WriteLine($"[MatchTree.DFS] EXPAND MATCH at level={level}, EntryId={eventData.EntryId}, Parent={node.EntryId}");
#endif

						// Create the child node.
						var child = nodePool.Rent();
						child.EntryId = eventData.EntryId;
						child.OccurredAt = eventData.OccurredAt;
						child.CapturedParams = parameters;
						RetainEntryArguments(child, engine, symbolTable);
						bagHandled = true; // child owns the bag now; its lifecycle is PruneNode's
						child.Engine = engine;
						child.CurrentDepth = level;
						child.Parent = node;
						child.LastExpansionAttemptEntryId = eventData.EntryId;

						node.Children.Add(child);
						CountNodeCreated(child);

						// K.2: if the next engine is Exact, pre-create its placeholder.
						MaybeCreateEagerExactChild(child, level, engines);

						// Check whether this is the last engine (complete match).
						if (level == engines.Count - 1)
						{
							bool isFinalSeek = engine.IsFinalSeek;
#if DEBUG
							System.Diagnostics.Debug.WriteLine($"[MatchTree.DFS] COMPLETE MATCH at level={level}, EntryId={eventData.EntryId}, IsFinalSeek={isFinalSeek}");
#endif
							FireOrParkCompleteMatch(child, eventData.OccurredAt);
						}
					}
					else
					{
#if DEBUG
						System.Diagnostics.Debug.WriteLine($"[MatchTree.DFS] NO EXPAND MATCH at level={level}, EntryId={eventData.EntryId}, Parent={node.EntryId}");
#endif
						// Early pruning: no match, return parameters to the pool.
						parameters.PurgeUserParameters();
						actorHandler.ParametersPool.Return(parameters);
						bagHandled = true;
					}
				}
				catch
				{
					if (!bagHandled)
					{
						parameters.PurgeUserParameters();
						actorHandler.ParametersPool.Return(parameters);
					}
					throw;
				}
			}
		}

		private void TryMatchAtRoot(EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			// Only process the first engine (level 0).
			if (engines.Count == 0) return;

			var engine = engines[0];
			if (engine.Patterns.Count == 0) return;

			// K.1: Many at root → accumulate-or-create. Single path, no dual-route
			// advance; ConsumeEvent's level=1+ iterations handle expansion to ThenSeek
			// via ExpandExistingMatches over depth-0 nodes.
			if (engine.IsMany)
			{
				TryMatchOrAccumulateMany(parent: null, level: 0, engine: engine, eventData: eventData, engines: engines, script: script, symbolTable: symbolTable, cachedProgram: cachedProgram, cachedProgramIsCanonical: cachedProgramIsCanonical);
				return;
			}

			// Phase A: every event evaluated against the root engine's patterns
			// counts as a SeekEntered, whether or not all patterns match.
			engine.IncrementSeekEntered();

			var parameters = actorHandler.ParametersPool.Rent();
			// Lifecycle guard: once this bag is transferred to a MatchNode (node.CapturedParams),
			// the NODE owns it and PruneNode returns it to the pool EXACTLY ONCE. The catch below
			// must then NOT return it again — a double-return plants a duplicate on the pool free
			// list, which a later Rent hands to two owners at once, wiping a live node's captures.
			bool bagHandled = false;
			try
			{
				bool allMatched = true;

				// All engine patterns must match against the SAME script.
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					var pattern = engine.Patterns[i];
					bool matched = pattern.Match(script, eventData.OccurredAt, parameters, symbolTable, cachedProgram, cachedProgramIsCanonical);
					if (!matched)
					{
						allMatched = false;
						break;
					}
				}

				// Level 0: there is no parent. SeekName.@X should not appear in the first Seek.
				if (allMatched && !EvaluateWhereIfPresent(engine, parameters, symbolTable, eventData, null))
				{
					allMatched = false;
				}

				if (allMatched)
				{
					engine.IncrementSeekMatched();
#if DEBUG
					System.Diagnostics.Debug.WriteLine($"[MatchTree] ROOT MATCH at EntryId={eventData.EntryId}, EngineCount={engines.Count}");
#endif

					// Create the new root node.
					var node = nodePool.Rent();
					node.EntryId = eventData.EntryId;
					node.OccurredAt = eventData.OccurredAt;
					node.CapturedParams = parameters;
					RetainEntryArguments(node, engine, symbolTable);
					bagHandled = true; // node owns the bag now; its lifecycle is PruneNode's
					node.Engine = engine;
					node.CurrentDepth = 0;
					node.Parent = null;
					node.LastExpansionAttemptEntryId = eventData.EntryId;

					roots.Add(node);
					CountNodeCreated(node);

					// ForEach (F1b): the root Seek is the captor; materializes the set of
					// obligations (cartesian product of the captured source collections).
					MaterializeObligations(node);

					// K.2: if engines[1] is Exact, pre-create its Exact-child placeholder.
					MaybeCreateEagerExactChild(node, 0, engines);

					// With a single engine, all patterns matched and this is a complete match.
					// With multiple engines, this is only the first level and must still be expanded.
					if (engines.Count == 1)
					{
						bool isFinalSeek = engine.IsFinalSeek;
#if DEBUG
						System.Diagnostics.Debug.WriteLine($"[MatchTree] COMPLETE MATCH (single engine) at EntryId={eventData.EntryId}, IsFinalSeek={isFinalSeek}");
#endif
						try
						{
							ExecuteCompleteMatch(node);
						}
						catch
						{
							// The matched node's action failed. Prune the node so its bag returns to
							// the pool EXACTLY ONCE and it stops referencing a pooled instance that a
							// later stale-prune would return a second time (the double-return that
							// corrupts the pool). Retry is driven by the unconfirmed checkpoint.
							PruneNode(node);
							throw;
						}
					}
				}
				else
				{
#if DEBUG
					System.Diagnostics.Debug.WriteLine($"[MatchTree] NO ROOT MATCH at EntryId={eventData.EntryId}");
#endif
					// No match: return parameters to the pool.
					parameters.PurgeUserParameters();
					actorHandler.ParametersPool.Return(parameters);
					bagHandled = true;
				}
			}
			catch
			{
				// Return the bag ONLY if it was not transferred to a node (a pre-node failure).
				// Once a node owns it, PruneNode is its sole releaser.
				if (!bagHandled)
				{
					parameters.PurgeUserParameters();
					actorHandler.ParametersPool.Return(parameters);
				}
				throw;
			}
		}
		// K.1: existential Seek quantifier. Either accumulates this event into the
		// existing Many node anchored to `parent` (or to the roots list when parent
		// is null), or creates that node on first match. Subsequent matches at the
		// same level fold into the same node so the trajectory advances only once
		// per Many level. AtLeast(n) is honored: ExecuteCompleteMatch is gated on
		// the AccumulatedCount crossing the threshold exactly once.
		private void TryMatchOrAccumulateMany(MatchNode parent, int level, ReactionEngine engine, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			engine.IncrementSeekEntered();

			var parameters = actorHandler.ParametersPool.Rent();
			// Lifecycle guard (see TryMatchAtRoot): the catch must not return `parameters` once it
			// has been returned already (folded into an existing Many node) or transferred to a new
			// node — a double-return corrupts the shared pool.
			bool bagHandled = false;
			try
			{
				if (parent != null)
				{
					CopyParameters(parent.CapturedParams, parameters);
				}

				bool allMatched = true;
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					if (!engine.Patterns[i].Match(script, eventData.OccurredAt, parameters, symbolTable, cachedProgram, cachedProgramIsCanonical))
					{
						allMatched = false;
						break;
					}
				}

				if (allMatched && !EvaluateWhereIfPresent(engine, parameters, symbolTable, eventData, parent))
				{
					allMatched = false;
				}

				if (!allMatched)
				{
					parameters.PurgeUserParameters();
					actorHandler.ParametersPool.Return(parameters);
					return;
				}

				engine.IncrementSeekMatched();

				int threshold = engine.AtLeastCount ?? 1;
				bool isLastLevel = level == engines.Count - 1;

				// ForEach (F2): coverage mode. The coverage (discharge) leg is the CLOSING
				// leg of the pattern; any ThenSeek between the captor and the closing leg is
				// an ordinary chained leg that only accumulates. The obligation set lives on
				// the captor ANCHOR, which is an ANCESTOR of this leg's parent (it is the
				// immediate parent only when the closing leg is the captor's direct child).
				// Keying discharge on "the immediate parent holds obligations" misfires for
				// an intermediate leg whose parent is the captor — its tuple (formed from
				// loop-vars it never binds) fails the obligation lookup, so it never
				// accumulates and the whole chain collapses. Restrict coverage to the closing
				// leg and discharge against the anchor found by walking up. The event only
				// counts if its tuple is a pending obligation of the anchor; matches whose
				// tuple is not pending (or already discharged) are ignored without
				// accumulating. Fires when the obligation set becomes empty.
				MatchNode coverageAnchor = (forEachSpec != null && isLastLevel) ? FindObligationAnchor(parent) : null;
				bool coverage = coverageAnchor != null;
				string coverageKey = null;
				if (coverage)
				{
					coverageKey = CoverageKey(parameters);
					if (!coverageAnchor.RemainingObligations.Contains(coverageKey))
					{
						parameters.PurgeUserParameters();
						actorHandler.ParametersPool.Return(parameters);
						return;
					}
				}

				// Find the existing Many bucket for this (parent, engine, key). For level=0
				// (parent==null), scope is the roots list. A coverage leg keeps one bucket:
				// its ForEach tuple variables are the obligations it discharges, which differ
				// member to member by design, not a grouping of the trajectory.
				string manyKey = coverage ? string.Empty : ManyBucketKey(engine, parameters);
				MatchNode existing = FindManyNode(parent, engine, manyKey);

				// Many().ExceptLast(): a member never fires the action on arrival. The
				// bucket only accumulates; the end of the pass elides every member but the
				// latest (ElideSupersededMembers).
				bool firesOnMatch = !reactionAction.ElideExceptLast;

				if (existing != null)
				{
					int prevCount = existing.AccumulatedCount;
					existing.AccumulateEventId(eventData.EntryId, eventData.OccurredAt);
					existing.LastExpansionAttemptEntryId = eventData.EntryId;

					parameters.PurgeUserParameters();
					actorHandler.ParametersPool.Return(parameters);
					bagHandled = true; // folded into the existing Many node; do not return again in catch

					if (coverage)
					{
						coverageAnchor.RemainingObligations.Remove(coverageKey);
						if (coverageAnchor.RemainingObligations.Count == 0)
						{
							FireOrParkCompleteMatch(existing, existing.LastAccumulatedOccurredAt);
						}
					}
					// Fire once when the threshold is crossed at the final level.
					// AtLeast(1) (default) only crosses on creation, so this path
					// handles AtLeast(n>=2) reaching threshold via accumulation.
					else if (firesOnMatch && isLastLevel && prevCount < threshold && existing.AccumulatedCount >= threshold)
					{
						FireOrParkCompleteMatch(existing, existing.LastAccumulatedOccurredAt);
					}
					return;
				}

				// First match for this (parent, engine): create the Many node.
				var node = nodePool.Rent();
				node.EntryId = eventData.EntryId;
				node.OccurredAt = eventData.OccurredAt;
				node.CapturedParams = parameters;
				RetainEntryArguments(node, engine, symbolTable);
				bagHandled = true; // node owns the bag now; its lifecycle is PruneNode's
				node.Engine = engine;
				node.CurrentDepth = level;
				node.Parent = parent;
				node.LastExpansionAttemptEntryId = eventData.EntryId;
				node.AccumulateEventId(eventData.EntryId, eventData.OccurredAt);
				node.ManyKey = manyKey;

				if (parent == null)
				{
					roots.Add(node);
				}
				else
				{
					parent.Children.Add(node);
				}
				manyBuckets[new ManyBucketId(parent, engine, manyKey)] = node;
				CountNodeCreated(node);

				// K.2: if the next engine is Exact, pre-create its placeholder.
				MaybeCreateEagerExactChild(node, level, engines);

				if (coverage)
				{
					coverageAnchor.RemainingObligations.Remove(coverageKey);
					if (coverageAnchor.RemainingObligations.Count == 0)
					{
						FireOrParkCompleteMatch(node, node.LastAccumulatedOccurredAt);
					}
				}
				else if (firesOnMatch && isLastLevel && node.AccumulatedCount >= threshold)
				{
					FireOrParkCompleteMatch(node, node.LastAccumulatedOccurredAt);
				}
			}
			catch
			{
				if (!bagHandled)
				{
					parameters.PurgeUserParameters();
					actorHandler.ParametersPool.Return(parameters);
				}
				throw;
			}
		}

		// ForEach: the obligation set is materialized on the captor ANCHOR (the node whose
		// Seek captured the source collections). The closing coverage leg discharges against
		// it, but the anchor is not necessarily the immediate parent — with one or more
		// intermediate chained legs in between it is an ancestor. Walk up the parent chain to
		// the first node that carries obligations. Returns null when none does (no coverage).
		private static MatchNode FindObligationAnchor(MatchNode node)
		{
			MatchNode current = node;
			while (current != null)
			{
				if (current.RemainingObligations != null) return current;
				current = current.Parent;
			}
			return null;
		}

		private MatchNode FindManyNode(MatchNode parent, ReactionEngine engine, string key)
		{
			return manyBuckets.TryGetValue(new ManyBucketId(parent, engine, key), out MatchNode bucket) ? bucket : null;
		}

		// The bucket key of a Many match: the values its Seek's pattern variables took in
		// this entry, in a fixed (name) order. Variables bound by an earlier Seek are part
		// of the key too; the matcher already constrained them to the parent's value, so
		// they are constant under one parent and change nothing.
		private string ManyBucketKey(ReactionEngine engine, Parameters parameters)
		{
			if (!manyKeyNames.TryGetValue(engine, out string[] names))
			{
				var set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
				engine.CollectCaptureNames(set);
				names = set.ToArray();
				manyKeyNames[engine] = names;
			}
			if (names.Length == 0) return string.Empty;

			object[] values = new object[names.Length];
			for (int i = 0; i < names.Length; i++)
			{
				object value = parameters.ContainsParameter(names[i]) ? parameters[names[i]]?.GetValue() : null;
				values[i] = value is System.Collections.IEnumerable sequence && value is not string ? SequenceKey(sequence) : value;
			}
			return ObligationKey(values);
		}

		// A captured collection groups by its elements, not by its type name, which every
		// collection of one type shares.
		private static string SequenceKey(System.Collections.IEnumerable sequence)
		{
			var sb = new System.Text.StringBuilder("[");
			bool first = true;
			foreach (object element in sequence)
			{
				if (!first) sb.Append("|,|");
				first = false;
				sb.Append(ObligationKey(new[] { element }));
			}
			return sb.Append(']').ToString();
		}

		// Many().ExceptLast(), at the end of a pass (a Job's read, a Cue's catch-up or
		// drain). In every bucket of the single Many Seek, each member but the latest one, in
		// journal order, is superseded, and superseded is permanent: a later member of the
		// same key never stops being later. So each bucket writes ONE mark: its superseded
		// members, elided, and its latest member as the key's last (MarkSupersededByLast).
		// The last stays in the journal; the store retires it when a later last of the same
		// key arrives, in this pass or in any later one. That is what lets the pass forget
		// its buckets: nothing about a key is held between passes, so a Cue that runs for
		// months keeps no state and no cursor pinned by a key that went quiet.
		//
		// Once every bucket is marked, the resume cursor moves to the end of the pass
		// (passPosition): every entry up to it is accounted for in the store. A crash before
		// that re-reads the pass, and its marks re-apply to the same result (elided entries
		// are not read again, and a last that is already the key's last changes nothing).
		//
		// A mark the store refuses or fails is reported and the pass goes on with the other
		// buckets, as an eliding Job does with a faulted entry. A refused mark (it would split
		// an attention commitment) is deterministic, so its bucket is let go instead of being
		// offered again every pass; a failed one stays for the next pass, and the cursor
		// stays where it was until a pass marks everything.
		internal void ElideSupersededMembers(long passPosition)
		{
			if (!reactionAction.ElideExceptLast) return;

			bool persists = diaryStorage != null && reactionId > 0;
			bool everyBucketMarked = true;
			List<MatchNode> settled = null;
			for (int i = 0; i < roots.Count; i++)
			{
				MatchNode bucket = roots[i];
				List<long> members = bucket.AccumulatedEventIds;
				if (bucket.Engine == null || !bucket.Engine.IsMany || members == null || members.Count == 0) continue;

				long survivor = members[members.Count - 1];
				long[] superseded = members.GetRange(0, members.Count - 1).ToArray();
				long[] elided = superseded;
				DateTime survivorOccurredAt = bucket.LastAccumulatedOccurredAt;
				string key = bucket.ManyKey ?? string.Empty;

				if (persists)
				{
					try
					{
						EventElisionStorage elision = diaryStorage.EventElisionStorage;
						elided = WithRetiredLast(superseded, survivor, elision.ReadLast((int)reactionId, key));
						actorHandler.RequireElisionKeepsCommitmentsWhole(elided, elision);
						elision.MarkSupersededByLast((int)reactionId, key, survivor, superseded, survivorOccurredAt);
					}
					catch (LanguageException refused)
					{
						bucket.Engine.Reaction.ReportSupersededElisionFault(survivor, elided, refused, retried: false);
						(settled ??= new List<MatchNode>()).Add(bucket);
						continue;
					}
					catch (Exception failed) when (!actorHandler.IsStopped)
					{
						bucket.Engine.Reaction.ReportSupersededElisionFault(survivor, elided, failed, retried: true);
						everyBucketMarked = false;
						continue;
					}
					if (elided.Length > 0) LabInstrumentation.OnReactionElide?.Invoke(elided, (int)reactionId);
				}

				if (elided.Length > 0) bucket.Engine.Reaction.RecordCompleteMatch(survivor, survivorOccurredAt, elided, bucket.CapturedParams);
				(settled ??= new List<MatchNode>()).Add(bucket);
			}

			if (settled != null)
			{
				foreach (MatchNode bucket in settled) PruneNode(bucket);
			}

			if (persists && everyBucketMarked && passPosition > 0 && !actorHandler.IsStopped)
			{
				SaveCheckpointNonTransactional(new Dictionary<int, long> { [0] = passPosition });
				if (checkpointVector != null) checkpointVector[0] = passPosition;
			}
		}

		// What a bucket's mark elides: its superseded members, plus whichever of the key's
		// previous last and this pass's survivor is the earlier one (the store keeps the
		// greater as the key's last).
		private static long[] WithRetiredLast(long[] superseded, long survivor, long previousLast)
		{
			if (previousLast <= 0 || previousLast == survivor) return superseded;

			long retired = Math.Min(previousLast, survivor);
			long[] elided = new long[superseded.Length + 1];
			Array.Copy(superseded, elided, superseded.Length);
			elided[superseded.Length] = retired;
			Array.Sort(elided);
			return elided;
		}

		// I.entry: the anchor of a window is the parent's last active EntryId.
		// For a Many parent the anchor is the last accumulated event — the window
		// slides with the recent activity of the previous Seek. For a regular
		// parent the anchor is its creation EntryId (a single match point).
		private long GetParentAnchorEntryId(MatchNode parent)
		{
			ArgumentNullException.ThrowIfNull(parent);

			if (parent.AccumulatedEventIds != null && parent.AccumulatedEventIds.Count > 0)
			{
				return parent.AccumulatedEventIds[parent.AccumulatedEventIds.Count - 1];
			}
			return parent.EntryId;
		}

		// I.time: temporal anchor of the parent. Same slide principle as for
		// EntryId — for Many the anchor is LastAccumulatedOccurredAt (updated
		// on every AccumulateEventId), for regular it is the creation OccurredAt.
		private DateTime GetParentAnchorOccurredAt(MatchNode parent)
		{
			ArgumentNullException.ThrowIfNull(parent);

			if (parent.LastAccumulatedOccurredAt != default)
			{
				return parent.LastAccumulatedOccurredAt;
			}
			return parent.OccurredAt;
		}

		// K.2: exact-family quantifier. Accumulates against the parent's eager-created Exact-child.
		// Two modes by whether a window is present:
		//   * WITH .Within (strict "exactly n, no more"): eager-fail on overflow; the satisfaction
		//     fire happens in TickPendingExactNodes when the window closes with count == expected.
		//   * WITHOUT .Within (n>=1 only; None/Exactly(0) is rejected at definition): the n-th match
		//     closes the count on arrival — satisfy/advance immediately, and for a final seek fire
		//     the elide and prune the closed cycle here (no window/tick involved).
		private void TryMatchOrAccumulateExact(MatchNode parent, int level, ReactionEngine engine, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			ArgumentNullException.ThrowIfNull(parent);

			MatchNode exactNode = FindExactNode(parent, engine);
			if (exactNode == null)
			{
				// Already pruned (prior eager-fail) or not eager-created. Nothing to do.
				return;
			}

			engine.IncrementSeekEntered();

			var parameters = actorHandler.ParametersPool.Rent();
			try
			{
				CopyParameters(parent.CapturedParams, parameters);

				bool allMatched = true;
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					if (!engine.Patterns[i].Match(script, eventData.OccurredAt, parameters, symbolTable, cachedProgram, cachedProgramIsCanonical))
					{
						allMatched = false;
						break;
					}
				}

				if (allMatched && !EvaluateWhereIfPresent(engine, parameters, symbolTable, eventData, parent))
				{
					allMatched = false;
				}

				if (!allMatched)
				{
					return;
				}

				engine.IncrementSeekMatched();

				bool exactHasWindow = engine.HasWithinWindow;
				int expected = engine.ExactCount.Value;

				// None/Exactly(0) with NO window: the boundary is the SUBSEQUENT seek, not a window.
				// The child was born satisfied (count 0) and advanceable, so the next seek advances
				// while the forbidden event is absent. A single matching (forbidden) event VIOLATES
				// the "zero" — prune the child, which removes the only node the next seek could
				// advance from, so the trajectory cannot complete. (A FINAL None has no next seek to
				// bound it; it requires .Within, enforced at definition — so this branch is only
				// reached by a non-final None.)
				if (!exactHasWindow && expected == 0)
				{
					PruneNode(exactNode);
					return;
				}

				// No-window n>=1: once the count reached n (node satisfied/advanceable) the cycle is
				// closed — ignore any further match into it. We are NOT verifying "no (n+1)-th"; that
				// strict variant is exactly what .Within adds. (The final-seek case prunes the cycle
				// below, so this guard is reached only by an intermediate exact seek.)
				if (!exactHasWindow && exactNode.IsAdvanceable)
				{
					return;
				}

				exactNode.AccumulateEventId(eventData.EntryId, eventData.OccurredAt);
				exactNode.LastExpansionAttemptEntryId = eventData.EntryId;
				if (exactNode.EntryId == 0)
				{
					// First match: carry over the first event's EntryId (same
					// pattern as Many) so the chain has an identifiable anchor.
					exactNode.EntryId = eventData.EntryId;
					exactNode.OccurredAt = eventData.OccurredAt;
					RetainEntryArguments(exactNode, engine, symbolTable);
				}

				if (exactHasWindow)
				{
					// Strict windowed mode: eager-fail on overflow; the satisfaction fire happens in
					// TickPendingExactNodes when the window closes with count == expected.
					if (exactNode.AccumulatedCount > expected)
					{
						// Eager-fail. The trajectory through this Exact-child is dead.
						PruneNode(exactNode);
					}
				}
				else if (exactNode.AccumulatedCount == expected)
				{
					// No-window n>=1: the n-th occurrence is a positive event that closes the count
					// NOW — no boundary needed (None/Exactly(0) is the only case that needs one, and
					// it is rejected at definition without .Within).
					exactNode.IsAdvanceable = true;
					// Complete when this is the LAST seek (nothing after it), same as the regular path
					// (level == engines.Count - 1). NOT engine.IsFinalSeek: the last ThenSeek is also
					// terminal even without the explicit ThenFinalSeek marker.
					if (level == engines.Count - 1)
					{
						// F3 .Aged: a closing Exact leg with a settling gate parks instead of firing,
						// so the cycle must stay in the tree until it settles — the collapse below is
						// deferred to TickPendingSettle, which repeats it after the delayed firing.
						if (exactNode.Engine != null && exactNode.Engine.AgedSpan.HasValue)
						{
							FireOrParkCompleteMatch(exactNode, exactNode.LastAccumulatedOccurredAt);
						}
						else
						{
							// Fire the elide, then prune the now-closed cycle so its anchor leaves the open
							// set — this keeps the pass O(N) instead of re-visiting a settled anchor on
							// every later event. ExecuteCompleteMatch prunes the exact leaf and removes it
							// from its parent's Children; walking up, prune ancestors that are now childless
							// (a shared ancestor with other live trajectories is left intact).
							MatchNode ancestor = exactNode.Parent;
							ExecuteCompleteMatch(exactNode);
							while (ancestor != null && ancestor.Children.Count == 0)
							{
								MatchNode up = ancestor.Parent;
								PruneNode(ancestor);
								ancestor = up;
							}
						}
					}
				}
			}
			finally
			{
				parameters.PurgeUserParameters();
				actorHandler.ParametersPool.Return(parameters);
			}
		}

		// K.2: locate a parent's Exact-child for a given engine (eager-created).
		private MatchNode FindExactNode(MatchNode parent, ReactionEngine engine)
		{
			if (parent == null) return null;
			foreach (var child in parent.Children)
			{
				if (child.Engine == engine && child.Engine.IsExact)
					return child;
			}
			return null;
		}

		// K.2 + I.time: closure on out-of-window event. Walks the tree looking for
		// pending Exact-nodes (IsAdvanceable=false) whose window has closed.
		// Closure is evaluated according to the engine's window type: EntryId (I.entry)
		// or TimeSpan (I.time). For each: count == expected -> satisfaction
		// (mark advanceable; if FinalSeek, fire). count != expected -> failure,
		// prune. Without this tick the Exact nodes that never matched (vacuous None, etc)
		// would stay pending forever.
		private readonly List<MatchNode> _tickBuffer = new List<MatchNode>();
		private readonly List<MatchNode> _settleBuffer = new List<MatchNode>();

		// F3 .Aged: fires the parked complete matches whose closing event
		// (SettleAnchorOccurredAt, frozen at park time) has aged 'span' relative to the
		// front (currentOccurredAt = the incoming event, the Journal's logical clock).
		// Clearing the flag avoids re-firing a Many leaf, which ExecuteCompleteMatch does
		// NOT prune. A non-Many leaf IS pruned when it fires, so its now-childless
		// ancestors are collapsed afterwards — the same O(N) housekeeping the immediate
		// (unparked) Exact firing path does.
		private void TickPendingSettle(DateTime currentOccurredAt)
		{
			_settleBuffer.Clear();
			foreach (var root in roots)
			{
				CollectPendingSettleNodes(root, _settleBuffer);
			}

			foreach (var node in _settleBuffer)
			{
				if (!node.PendingSettle) continue;
				if (node.Engine == null || !node.Engine.AgedSpan.HasValue) continue;

				if (currentOccurredAt - node.SettleAnchorOccurredAt < node.Engine.AgedSpan.Value) continue;

				node.PendingSettle = false;
				MatchNode ancestor = node.Engine.IsMany ? null : node.Parent;
				ExecuteCompleteMatch(node);
				while (ancestor != null && ancestor.Children.Count == 0)
				{
					MatchNode up = ancestor.Parent;
					PruneNode(ancestor);
					ancestor = up;
				}
			}
		}

		private void CollectPendingSettleNodes(MatchNode node, List<MatchNode> buffer)
		{
			if (node == null) return;
			if (node.PendingSettle) buffer.Add(node);
			foreach (var child in node.Children)
			{
				CollectPendingSettleNodes(child, buffer);
			}
		}

		private void TickPendingExactNodes(long currentEntryId, DateTime currentOccurredAt)
		{
			_tickBuffer.Clear();
			foreach (var root in roots)
			{
				CollectPendingExactNodes(root, _tickBuffer);
			}

			foreach (var exactNode in _tickBuffer)
			{
				if (exactNode.Parent == null) continue;
				if (exactNode.IsAdvanceable) continue;

				bool windowClosed = false;
				if (exactNode.Engine.WithinEntries.HasValue)
				{
					long anchor = GetParentAnchorEntryId(exactNode.Parent);
					long windowEnd = anchor + exactNode.Engine.WithinEntries.Value;
					windowClosed = currentEntryId > windowEnd;
				}
				else if (exactNode.Engine.WithinTime.HasValue)
				{
					DateTime anchor = GetParentAnchorOccurredAt(exactNode.Parent);
					windowClosed = (currentOccurredAt - anchor) > exactNode.Engine.WithinTime.Value;
				}

				if (!windowClosed) continue;

				int expected = exactNode.Engine.ExactCount.Value;
				if (exactNode.AccumulatedCount == expected)
				{
					exactNode.IsAdvanceable = true;
					if (exactNode.Engine.IsFinalSeek)
					{
						// F3 .Aged: the window closing COMPLETES the match; the settling gate then
						// decides whether it fires now or parks. The age reference is the counted
						// closing event, not the out-of-window event that closed the window.
						FireOrParkCompleteMatch(exactNode, exactNode.LastAccumulatedOccurredAt);
					}
				}
				else
				{
					PruneNode(exactNode);
				}
			}
		}

		private void CollectPendingExactNodes(MatchNode node, List<MatchNode> buffer)
		{
			if (node == null) return;
			if (node.Engine != null && node.Engine.IsExact && !node.IsAdvanceable)
			{
				buffer.Add(node);
			}
			foreach (var child in node.Children)
			{
				CollectPendingExactNodes(child, buffer);
			}
		}

		// K.2: eager-creation of the Exact-child when a parent is created. If engines[parentLevel+1]
		// is Exact, immediately creates the placeholder node with AccumulatedCount=0.
		// IsAdvanceable starts false (the node must first satisfy its count) EXCEPT for a no-window
		// None/Exactly(0): "zero" is satisfied from the start, so it is born ADVANCEABLE — the next
		// seek can advance through it while the forbidden event is absent, and a matching forbidden
		// event prunes it (see TryMatchOrAccumulateExact). Windowed exacts and n>=1 stay false until
		// their count/window resolves.
		private void MaybeCreateEagerExactChild(MatchNode parent, int parentLevel, List<ReactionEngine> engines)
		{
			ArgumentNullException.ThrowIfNull(parent);
			ArgumentNullException.ThrowIfNull(engines);

			int childLevel = parentLevel + 1;
			if (childLevel >= engines.Count) return;

			var childEngine = engines[childLevel];
			if (!childEngine.IsExact) return;

			// If it already exists (defensive), do not recreate.
			if (FindExactNode(parent, childEngine) != null) return;

			bool noneNoWindow = childEngine.ExactCount.Value == 0 && !childEngine.HasWithinWindow;

			var exactNode = nodePool.Rent();
			exactNode.EntryId = 0;
			exactNode.OccurredAt = parent.OccurredAt;
			exactNode.CapturedParams = actorHandler.ParametersPool.Rent();
			CopyParameters(parent.CapturedParams, exactNode.CapturedParams);
			exactNode.Engine = childEngine;
			exactNode.CurrentDepth = childLevel;
			exactNode.Parent = parent;
			exactNode.LastExpansionAttemptEntryId = parent.LastExpansionAttemptEntryId;
			exactNode.IsAdvanceable = noneNoWindow;

			parent.Children.Add(exactNode);
			CountNodeCreated(exactNode);

			// A no-window None is a pass-through (advanceable from birth), so the seek AFTER it is
			// reachable immediately. If that next seek is itself exact, cascade its eager creation
			// now — otherwise there would be no exact-child for it to accumulate into and the
			// trajectory could never advance past the None. (Only cascade through the pass-through
			// None; a counting exact stays a barrier until it satisfies, so its child is created
			// later.)
			if (noneNoWindow)
			{
				MaybeCreateEagerExactChild(exactNode, childLevel, engines);
			}
		}

		private void ExpandExistingMatches(int level, EventData eventData, List<ReactionEngine> engines, string script, SymbolTable symbolTable, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			// Check that the engine for this level exists.
			if (level >= engines.Count) return;

			var engine = engines[level];
			if (engine.Patterns.Count == 0) return;

			int previousLevel = level - 1;
			var nodesToExpand = GetNodesAtDepth(previousLevel);

			foreach (var node in nodesToExpand)
			{
				// Update LastExpansionAttemptEntryId for stale-node tracking.
				node.LastExpansionAttemptEntryId = eventData.EntryId;

				// Do not expand a node with the same event that created it.
				if (node.EntryId == eventData.EntryId)
				{
					continue;
				}

				// K.1: gate advancement out of a Many parent until its AtLeast
				// threshold is met. A Many parent without AtLeast has threshold=1
				// and is satisfied as soon as its first match accumulates, so the
				// gate is a no-op for the default case.
				if (node.Engine != null && node.Engine.IsMany)
				{
					int parentThreshold = node.Engine.AtLeastCount ?? 1;
					if (node.AccumulatedCount < parentThreshold)
					{
						continue;
					}
				}

				// K.2: gate by advanceability. Exact parents that have not yet
				// closed/satisfied their window do not allow advancing to the next
				// level. Satisfaction is established in TickPendingExactNodes
				// when the window closes with count == expected.
				if (node.Engine != null && node.Engine.IsExact && !node.IsAdvanceable)
				{
					continue;
				}

				// I.entry / I.time: gate by window. Anchor is the parent's last
				// active EntryId/OccurredAt (last accumulated for Many, creation
				// for regular). Window closes naturally when an event arrives past
				// anchor + entries (I.entry) or anchor + span (I.time).
				if (engine.WithinEntries.HasValue)
				{
					long anchor = GetParentAnchorEntryId(node);
					if (eventData.EntryId - anchor > engine.WithinEntries.Value)
					{
						continue;
					}
				}
				else if (engine.WithinTime.HasValue)
				{
					DateTime anchor = GetParentAnchorOccurredAt(node);
					if (eventData.OccurredAt - anchor > engine.WithinTime.Value)
					{
						continue;
					}
				}

				// K.2: Exact at this level — accumulate or eager-fail against the
				// parent's eager-created Exact-child.
				if (engine.IsExact)
				{
					TryMatchOrAccumulateExact(parent: node, level: level, engine: engine, eventData: eventData, engines: engines, script: script, symbolTable: symbolTable, cachedProgram: cachedProgram, cachedProgramIsCanonical: cachedProgramIsCanonical);
					continue;
				}

				// K.1: Many at this level — accumulate-or-create; do not branch.
				if (engine.IsMany)
				{
					TryMatchOrAccumulateMany(parent: node, level: level, engine: engine, eventData: eventData, engines: engines, script: script, symbolTable: symbolTable, cachedProgram: cachedProgram, cachedProgramIsCanonical: cachedProgramIsCanonical);
					continue;
				}

				// Phase A: each parent node being evaluated counts as a
				// SeekEntered at this level — drop-off is parent-count minus
				// successful matches.
				engine.IncrementSeekEntered();

				var parameters = actorHandler.ParametersPool.Rent();
				// Lifecycle guard (see TryMatchAtRoot): once transferred to a node, PruneNode is the
				// bag's sole releaser; the catch must not return it again.
				bool bagHandled = false;
				try
				{
					// Copy the accumulated parameters from the parent.
					CopyParameters(node.CapturedParams, parameters);

					bool allMatched = true;

					// All engine patterns must match against the SAME script.
					for (int i = 0; i < engine.Patterns.Count; i++)
					{
						var pattern = engine.Patterns[i];
						bool matched = pattern.Match(script, eventData.OccurredAt, parameters, symbolTable, cachedProgram, cachedProgramIsCanonical);
						if (!matched)
						{
							allMatched = false;
							break;
						}
					}

					if (allMatched && !EvaluateWhereIfPresent(engine, parameters, symbolTable, eventData, node))
					{
						allMatched = false;
					}

					if (allMatched)
					{
						engine.IncrementSeekMatched();
#if DEBUG
						System.Diagnostics.Debug.WriteLine($"[MatchTree] EXPAND MATCH at level={level}, EntryId={eventData.EntryId}, Parent={node.EntryId}");
#endif

						// Create the child node.
						var child = nodePool.Rent();
						child.EntryId = eventData.EntryId;
						child.OccurredAt = eventData.OccurredAt;
						child.CapturedParams = parameters;
						RetainEntryArguments(child, engine, symbolTable);
						bagHandled = true; // child owns the bag now; its lifecycle is PruneNode's
						child.Engine = engine;
						child.CurrentDepth = level;
						child.Parent = node;
						child.LastExpansionAttemptEntryId = eventData.EntryId;

						node.Children.Add(child);
						CountNodeCreated(child);

						// K.2: if the next engine is Exact, pre-create its placeholder.
						MaybeCreateEagerExactChild(child, level, engines);

						// Check whether this is the last engine (complete match).
						if (level == engines.Count - 1)
						{
							bool isFinalSeek = engine.IsFinalSeek;
#if DEBUG
							System.Diagnostics.Debug.WriteLine($"[MatchTree] COMPLETE MATCH at level={level}, EntryId={eventData.EntryId}, IsFinalSeek={isFinalSeek}");
#endif
							FireOrParkCompleteMatch(child, eventData.OccurredAt);
						}
					}
					else
					{
#if DEBUG
						System.Diagnostics.Debug.WriteLine($"[MatchTree] NO EXPAND MATCH at level={level}, EntryId={eventData.EntryId}, Parent={node.EntryId}");
#endif
						// No match: return parameters to the pool.
						parameters.PurgeUserParameters();
						actorHandler.ParametersPool.Return(parameters);
						bagHandled = true;
					}
				}
				catch
				{
					if (!bagHandled)
					{
						parameters.PurgeUserParameters();
						actorHandler.ParametersPool.Return(parameters);
					}
					throw;
				}
			}
		}
		private List<MatchNode> GetNodesAtDepth(int depth)
		{
			_nodesAtDepthBuffer.Clear();

			if (depth == 0)
			{
				_nodesAtDepthBuffer.AddRange(roots);
			}
			else
			{
				// Search recursively
				foreach (var root in roots)
				{
					CollectNodesAtDepth(root, depth, 0, _nodesAtDepthBuffer);
				}
			}

			return _nodesAtDepthBuffer;
		}

		private void CollectNodesAtDepth(MatchNode node, int targetDepth, int currentDepth, List<MatchNode> result)
		{
			if (currentDepth == targetDepth)
			{
				result.Add(node);
				return;
			}

			foreach (var child in node.Children)
			{
				CollectNodesAtDepth(child, targetDepth, currentDepth + 1, result);
			}
		}
		// F3 .Aged: the single decision point between "this complete match fires now" and
		// "it parks until its closing event has aged". Every closing-leg completion routes
		// through here, so the gate is a property of the CLOSING SEEK and nothing else —
		// it does not matter whether that leg closes a ForEach coverage, crosses a Many
		// threshold, completes an Exact count or is a plain regular leg. Before this the
		// span was consulted only on the coverage discharge path, so declaring it on any
		// other closing leg was accepted by the builder, persisted, and then silently
		// ignored: the match fired on its first closing event with no settling at all.
		//
		// closingOccurredAt is the OccurredAt of the event that CLOSED the match — the age
		// reference frozen into the parked node (see MatchNode.SettleAnchorOccurredAt).
		private void FireOrParkCompleteMatch(MatchNode leafNode, DateTime closingOccurredAt)
		{
			ArgumentNullException.ThrowIfNull(leafNode);

			// A parked match is already complete; a second completion of the same node must
			// not re-park it (that would move the age reference forward and starve it).
			if (leafNode.PendingSettle) return;

			if (leafNode.Engine != null && leafNode.Engine.AgedSpan.HasValue)
			{
				ParkPendingSettle(leafNode, closingOccurredAt);
				return;
			}

			ExecuteCompleteMatch(leafNode);
		}

		// F3 .Aged: freeze the complete match and hand it to the settle tick. What is frozen
		// and why is documented on MatchNode.SettleAnchorOccurredAt / SettleEventIds.
		private void ParkPendingSettle(MatchNode leafNode, DateTime closingOccurredAt)
		{
			var frozenIds = new List<long>();
			CollectEventIdsFromChain(leafNode, frozenIds);

			var frozenCheckpoint = new Dictionary<int, long>();
			CollectCheckpointLevelIds(leafNode, frozenCheckpoint);

			leafNode.SettleEventIds = frozenIds;
			leafNode.SettleCheckpoint = frozenCheckpoint;
			leafNode.SettleAnchorOccurredAt = closingOccurredAt;
			leafNode.PendingSettle = true;

#if DEBUG
			System.Diagnostics.Debug.WriteLine($"[MatchTree] F3 .Aged: parked complete match at EntryId={leafNode.EntryId}, closing OccurredAt={closingOccurredAt:O}, frozen batch={frozenIds.Count}");
#endif
		}

		private void ExecuteCompleteMatch(MatchNode leafNode)
		{
#if DEBUG
			System.Diagnostics.Debug.WriteLine($"[MatchTree] ExecuteCompleteMatch for leafNode EntryId={leafNode.EntryId}");
#endif
			// Collect EventIds once, reuse for checkpoint and MarkAsSkip. A match that was
			// parked by .Aged replays its FROZEN batch instead of re-walking the chain: the
			// settle delayed the effect, not the content.
			reactionAction.EventIdsToSkip.Clear();
			if (leafNode.SettleEventIds != null)
				reactionAction.EventIdsToSkip.AddRange(leafNode.SettleEventIds);
			else
				CollectEventIdsFromChain(leafNode, reactionAction.EventIdsToSkip);

			if (reactionAction.EventIdsToSkip.Count == 0)
				return;

			// K.1: build the checkpoint vector via a separate level-walk. With Many,
			// EventIdsToSkip carries every accumulated event (one chain may contribute
			// N events at one level), but CheckpointVector expects exactly one entry
			// per Seek level — the most recent accumulated ID. Indexing it by
			// EventIdsToSkip position would push seekLevel beyond the Reaction's
			// declared level count and trip ValidateSeekLevel.
			_checkpointBuffer.Clear();
			if (leafNode.SettleCheckpoint != null)
			{
				foreach (var entry in leafNode.SettleCheckpoint)
					_checkpointBuffer[entry.Key] = entry.Value;
			}
			else
			{
				CollectCheckpointLevelIds(leafNode, _checkpointBuffer);
			}

			// Journal-outbox emit: record the outgoing message atomically with the
			// cursor advance, then return. Distinct from the Program/Metadata path
			// below — the recording IS the action (no read-only emit, no elide
			// marker, no separate Confirmed write). See notes/reactions-outbox-emit.md.
			if (reactionAction.ActionType == ReactionActionType.Outbox && diaryStorage != null && reactionId > 0)
			{
				ExecuteOutboxMatch(leafNode);
				return;
			}

			bool shouldExecuteAction = true;
			bool checkpointAfterAction = false;

			if (reactionAction.ActionType == ReactionActionType.Metadata && reactionAction.MetadataKind == MetadataKind.Elide && diaryStorage != null && reactionId > 0)
			{
				RequireElisionKeepsCommitmentsWhole(leafNode, reactionAction.EventIdsToSkip.ToArray());

				if (forEachSpec != null)
				{
					// Coverage (ForEach): concurrent multi-anchor matches close OUT of
					// anchor order, so the monotonic lexicographic guard
					// (VerifyAndSaveTransactional + the one in MarkEventsAsElidedWithCheckpoint) would
					// deduplicate them (e.g. anchor 1 after anchor 2). Elide IDEMPOTENTLY directly:
					// re-eliding is a no-op (Skip flag) and MarkEventsAsElided is transactional per
					// row -> cross-pod safety by membership, not by order. The scalar checkpoint
					// is NOT saved (it does not apply to coverage; resume is by closed-frontier
					// / snapshot — redesign in notes/reactions-checkpoint-policy.md).
					diaryStorage.EventElisionStorage.MarkEventsAsElided(reactionAction.EventIdsToSkip.ToArray(), (int)reactionId, leafNode.OccurredAt);
					shouldExecuteAction = true;
				}
				else
				{
					// Ordering is by the CLOSING (triggering) entryId, NOT the open anchor.
						// A MULTI-seek elide (Seek -> ThenSeek, e.g. the correlated cycle
						// foo($x) ... endFoo($x)) closes OUT of anchor order: several trajectories
						// can close at the SAME closing event (foo(A)#1 and foo(A)#3 both close at
						// endFoo(A)#5), and an older anchor can close AFTER a newer one already did
						// (anchor #1 closes at #5, after anchor #2 closed at #4). The lexicographic
						// anchor-first guard wrongly drops those (#1's close rejected because anchor
						// 1 < committed anchor 2). Elide IDEMPOTENTLY by membership, exactly as the
						// coverage (ForEach) path: re-eliding is a Skip-flag no-op and
						// MarkEventsAsElided is transactional per row -> cross-pod safety by
						// membership, not by order. A single-seek elide (anchor == close, one
						// monotonic value) keeps the sound scalar checkpoint for resume.
						if (leafNode.Parent != null)
						{
							// (1) MEMBERSHIP = the elision effect. Idempotent, order-independent —
							// this is what lets out-of-order/concurrent closes (#1+#5 after #2+#4)
							// all elide. NOT gated by any checkpoint.
							diaryStorage.EventElisionStorage.MarkEventsAsElided(reactionAction.EventIdsToSkip.ToArray(), (int)reactionId, leafNode.OccurredAt);
							// (2) SCALAR per-seek checkpoint = a RESUME cursor only, decoupled from
							// (1): it must NEVER gate the elision (coupling them was the bug that
							// dropped #1+#5). Saved best-effort so a later Execute has a restart
							// hint and the two-phase checkpoint stays populated. Progressive/
							// monotonic resume semantics over this cursor are still pending.
							SaveCheckpointNonTransactional(_checkpointBuffer);
							shouldExecuteAction = true;
						}
						else
						{
							shouldExecuteAction = VerifyAndSaveTransactional(leafNode, reactionAction.EventIdsToSkip, _checkpointBuffer);
						}
				}
			}
			else
			{
				// Saved once the action has run, not before: a checkpoint written ahead of an
				// action that then faults has already moved past the entry, and a Job that stops
				// on that fault would resume after it instead of at it.
				checkpointAfterAction = true;
			}

			if (!shouldExecuteAction)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree] Match already processed by another pod, skipping action execution");
#endif
				// Clear EventIdsToSkip since the action will not run
				reactionAction.EventIdsToSkip.Clear();
				PruneNode(leafNode);
				return;
			}

			Parameters allParameters = actorHandler.ParametersPool.Rent();
			try
			{
				CollectAllParametersFromChain(leafNode, allParameters);
				InjectBodyEntryArguments(leafNode, allParameters);

#if DEBUG
				if (reactionAction.ActionType == ReactionActionType.Metadata && reactionAction.MetadataKind == MetadataKind.Elide)
				{
					System.Diagnostics.Debug.WriteLine($"[MatchTree] Metadata.Elide: EventIdsToSkip count = {reactionAction.EventIdsToSkip.Count}");
				}
#endif

				// Phase A: snapshot the match before ExecuteAction runs so the
				// retained Bindings reflect what the matcher actually
				// captured, not what the action may have mutated via
				// _configureParameters. Recorded only when the action is
				// about to execute (we are past the shouldExecuteAction
				// gate); the dedup-skip branch upstream returned earlier.
				long[] chainSnapshot = reactionAction.EventIdsToSkip.ToArray();
				leafNode.Engine.Reaction.RecordCompleteMatch(leafNode.EntryId, leafNode.OccurredAt, chainSnapshot, allParameters);

				Reaction acting = leafNode.Engine.Reaction;
				acting.ClosingEntryArguments = leafNode.EntryArguments;
				try
				{
					leafNode.Engine.ExecuteAction(allParameters, leafNode.EntryId, leafNode.OccurredAt);
				}
				finally
				{
					acting.ClosingEntryArguments = null;
				}

				if (checkpointAfterAction) SaveCheckpointNonTransactional(_checkpointBuffer);

				// PHASE 5A-2: only save the Confirmed checkpoint if ExecuteAction() succeeded.
				// On failure, leave a gap (detected > confirmed) so the retry kicks in.
				if (reactionAction.ActionType == ReactionActionType.Metadata && reactionAction.MetadataKind == MetadataKind.Elide && diaryStorage != null && reactionId > 0)
				{
					SaveConfirmedCheckpoint(_checkpointBuffer);
				}
			}
			catch (Exception ex)
			{
				// PHASE 5A-2: if ExecuteAction() fails, do NOT save Confirmed.
				// The gap (detected > confirmed) will trigger a retry on the next Execute().
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree] ExecuteAction failed: {ex.Message}. Confirmed checkpoint NOT saved (gap will trigger retry)");
#else
				_ = ex;
#endif
				// A match whose action the stopped actor refused is not consumed: its effect
				// has not happened, and the rebuilt actor must find it again.
				if (checkpointAfterAction && ConsumesFaultedMatch && !actorHandler.IsStopped) SaveCheckpointNonTransactional(_checkpointBuffer);
				throw;
			}
			finally
			{
				allParameters.PurgeUserParameters();
				actorHandler.ParametersPool.Return(allParameters);
			}

			// K.1: a Many leaf node stays alive after firing so subsequent
			// matches at the same level accumulate into it instead of creating
			// a new Many node and refiring. PruneStaleNodes reclaims it once
			// the journal moves past its activity window. Non-Many leaves are
			// pruned eagerly — each Final-Seek match is its own trajectory.
			if (leafNode.Engine == null || !leafNode.Engine.IsMany)
			{
				PruneNode(leafNode);
			}
		}

		// Journal-outbox emit path. Renders the payload from the matched bindings,
		// then records (destination + payload + deterministic idempotency key) into
		// the diary's outbox table ATOMICALLY with the reaction cursor advance via
		// RecordOutboxWithCheckpoint. The monotonic guard inside that call (plus the
		// idempotency-key uniqueness in the outbox table) makes the recording
		// exactly-once: a re-detected match after a crash/handoff is a no-op. The
		// relay (actor.Outbox) delivers the row at-least-once afterwards.
		private void ExecuteOutboxMatch(MatchNode leafNode)
		{
			Reaction reaction = leafNode.Engine?.Reaction;
			if (reaction == null) return;

			long anchorEntryId = leafNode.EntryId;
			int seekLevel = leafNode.CurrentDepth;
			string idempotencyKey = OutboxCommit.BuildIdempotencyKey(reactionId, anchorEntryId, seekLevel);

			Parameters allParameters = actorHandler.ParametersPool.Rent();
			try
			{
				CollectAllParametersFromChain(leafNode, allParameters);
				InjectBodyEntryArguments(leafNode, allParameters);
				string payload = reaction.RenderOutboxPayload(allParameters);

				CheckpointVector vector = CheckpointVector.FromDictionary(_checkpointBuffer);
				OutboxCommit commit = new OutboxCommit(
					reactionId,
					anchorEntryId,
					reaction.OutboxDestination,
					payload,
					idempotencyKey,
					leafNode.OccurredAt,
					vector);

				bool recorded = diaryStorage.RecordOutboxWithCheckpoint(commit);

				if (recorded)
				{
					long[] chainSnapshot = reactionAction.EventIdsToSkip.ToArray();
					reaction.RecordCompleteMatch(leafNode.EntryId, leafNode.OccurredAt, chainSnapshot, allParameters);
				}
#if DEBUG
				else
				{
					System.Diagnostics.Debug.WriteLine($"[MatchTree] Outbox emit already recorded by another pod (key={idempotencyKey}), skipping");
				}
#endif
			}
			finally
			{
				allParameters.PurgeUserParameters();
				actorHandler.ParametersPool.Return(allParameters);
			}

			reactionAction.EventIdsToSkip.Clear();
			if (leafNode.Engine == null || !leafNode.Engine.IsMany)
				PruneNode(leafNode);
		}

		// An elision never splits an attention commitment (ActorHandler.
		// RequireElisionKeepsCommitmentsWhole). A refused batch marks nothing and is
		// consumed like a match whose action faulted: it is dropped here so it cannot leak
		// into the next match or into the close-of-pass flush, and the refusal reaches the
		// faulted-entry policy, under which an eliding Job reports it and continues.
		private void RequireElisionKeepsCommitmentsWhole(MatchNode leafNode, long[] eventIds)
		{
			try
			{
				actorHandler.RequireElisionKeepsCommitmentsWhole(eventIds, diaryStorage.EventElisionStorage);
			}
			catch (LanguageException)
			{
				reactionAction.EventIdsToSkip.Clear();
				if (leafNode.Engine == null || !leafNode.Engine.IsMany)
					PruneNode(leafNode);
				throw;
			}
		}

		// CHECKPOINT/RESUME/DEDUP POLICY — read before touching this.
		// Full detail and matrix: notes/reactions-checkpoint-policy.md
		//
		// TODAY: dedup by monotonic lexicographic comparison of the per-seek vector
		// (IsCheckpointGreater). Works ONLY when matches close in anchor order
		// (sequential patterns). KNOWN LIMITATION: with coverage (ForEach) the
		// matches close OUT of order (multi-anchor fan-out) and the lexicographic gate
		// discards legitimate commits (e.g. (1,4) after (2,3)). Test that pins it:
		// ReactionForEachCoverageTests.ForEach_FanOut [Ignore].
		//
		// GOAL (designed, not implemented):
		//   - dedup = idempotent membership (Skip flag + MarkEventsAsElidedWithCheckpoint
		//     transactional per row), NOT lexicographic order. Concurrent matches have no
		//     total order.
		//   - resume = two global cursors: read-front (high-water) + closed-frontier
		//     (min open anchor), bounded by settle (.Aged is its gate).
		//   - cold-start: Job/Cue with a local journal -> re-reads [closed, high-water]; a
		//     pure replication consumer (cannot rewind) -> snapshot of open matches.
		private bool VerifyAndSaveTransactional(MatchNode leafNode, List<long> matchEntryIds, Dictionary<int, long> newCheckpoint)
		{
			// Lexicographic comparison of the checkpoint.
			bool isGreater = IsCheckpointGreater(newCheckpoint, checkpointVector);

			if (!isGreater)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree] Checkpoint not greater than cached, refreshing from DB");
#endif

				foreach (var kvp in newCheckpoint.Keys)
				{
					long freshCheckpoint = diaryStorage.GetReactionLastProcessedEntryId(reactionId, kvp);
					if (checkpointVector != null)
						checkpointVector[kvp] = freshCheckpoint;
				}

				// Re-check against the refreshed checkpoint.
				isGreater = IsCheckpointGreater(newCheckpoint, checkpointVector);

				if (!isGreater)
				{
#if DEBUG
					System.Diagnostics.Debug.WriteLine($"[MatchTree] Checkpoint not greater even after refresh, skipping");
#endif
					return false;
				}
			}

			// Use the timestamp of the last event in the match (from the diary), NOT DateTime.Now from the pod.
			CheckpointCommit commit = CheckpointCommit.FromMatchChain(leafNode, reactionId, leafNode.OccurredAt);
			RequireElisionKeepsCommitmentsWhole(leafNode, commit.EventIds);
			bool success = diaryStorage.MarkEventsAsElidedWithCheckpoint(commit);
			// Backends write these markers inside their checkpoint transaction, past the
			// counting wrappers. A lost race means another writer marked the same range, so
			// the store is dirty either way.
			diaryStorage.EventElisionStorage?.NoteEventsElided();

			if (!success)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree] Transactional commit failed, another pod won. Refreshing cache");
#endif
				foreach (var kvp in newCheckpoint.Keys)
				{
					long freshCheckpoint = diaryStorage.GetReactionLastProcessedEntryId(reactionId, kvp);
					if (checkpointVector != null)
						checkpointVector[kvp] = freshCheckpoint;
				}
				return false;
			}

#if DEBUG
			System.Diagnostics.Debug.WriteLine($"[MatchTree] Transactional commit succeeded");
#endif
			if (checkpointVector != null)
			{
				foreach (var kvp in newCheckpoint)
				{
					checkpointVector[kvp.Key] = kvp.Value;
				}
			}

			return true;
		}

		private bool IsCheckpointGreater(Dictionary<int, long> newCheckpoint, CheckpointVector currentCheckpoint)
		{
			// Lexicographic comparison: (1,2,6) < (4,5,6) because at the first differing level 1 < 4.
			// This lets matches that share events execute correctly.
			var sortedLevels = newCheckpoint.Keys.OrderBy(k => k).ToList();

			for (int i = 0; i < sortedLevels.Count; i++)
			{
				int level = sortedLevels[i];
				long newValue = newCheckpoint[level];
				long currentValue = (currentCheckpoint != null) ? currentCheckpoint.Get(level) : 0;

				if (newValue > currentValue)
				{
					return true; // First level where new > current.
				}
				else if (newValue < currentValue)
				{
					return false; // First level where new < current.
				}
				// Equal at this level: continue to the next.
			}

			// All levels equal → not greater.
			return false;
		}

		// PHASE 5A-2: save the Confirmed checkpoint after a successful ExecuteAction.
		private void SaveConfirmedCheckpoint(Dictionary<int, long> newCheckpoint)
		{
			ArgumentNullException.ThrowIfNull(newCheckpoint);

			if (diaryStorage == null || reactionId <= 0)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree] Cannot save Confirmed checkpoint: diaryStorage={diaryStorage != null}, reactionId={reactionId}");
#endif
				return;
			}

#if DEBUG
			System.Diagnostics.Debug.WriteLine($"[MatchTree] Saving Confirmed checkpoint for {newCheckpoint.Count} seek levels");
#endif

			foreach (var kvp in newCheckpoint)
			{
				int seekLevel = kvp.Key;
				long entryId = kvp.Value;

				try
				{
					diaryStorage.SaveReactionConfirmedCheckpoint(reactionId, seekLevel, entryId);
#if DEBUG
					System.Diagnostics.Debug.WriteLine($"[MatchTree] Confirmed checkpoint saved: seekLevel={seekLevel}, entryId={entryId}");
#endif
				}
				catch (Exception ex)
				{
					// Log the error but do NOT throw — we don't want this to fail the whole flow.
#if DEBUG
					System.Diagnostics.Debug.WriteLine($"[MatchTree] Error saving Confirmed checkpoint for seekLevel={seekLevel}: {ex.Message}");
#else
					_ = ex;
#endif
				}
			}
		}

		private void SaveCheckpointNonTransactional(Dictionary<int, long> newCheckpoint)
		{
			if (diaryStorage == null || reactionId == 0)
				return;

			foreach (var kvp in newCheckpoint)
			{
				diaryStorage.SaveReactionLastProcessedEntryId(reactionId, kvp.Key, kvp.Value);
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[SaveCheckpointNonTransactional] Saved checkpoint: reactionId={reactionId}, seekLevel={kvp.Key}, entryId={kvp.Value}");
#endif
			}
		}

		private void CollectAllParametersFromChain(MatchNode node, Parameters destination)
		{
			if (node == null) return;

			// Walk recursively from the root.
			CollectAllParametersFromChain(node.Parent, destination);

			// Copy this node's parameters.
			if (node.CapturedParams != null)
			{
				CopyParameters(node.CapturedParams, destination);
			}
		}

		// The entry arguments the action's body reads ('@name' of the closing Seek's entry,
		// 'SeekName.@name' of an earlier one) join the body's parameters under their own names.
		// A capture of the trajectory with the same name is already there and wins. The Seek
		// whose entry is read admitted it only if its Action declares the name, so a node that
		// lacks the arguments is one restored from a coverage snapshot.
		private static void InjectBodyEntryArguments(MatchNode leafNode, Parameters destination)
		{
			ArgumentNullException.ThrowIfNull(leafNode);
			ArgumentNullException.ThrowIfNull(destination);

			var reads = leafNode.Engine?.Reaction?.BodyEntryArguments;
			if (reads == null) return;

			foreach (var (parameterName, seekName, argumentName) in reads)
			{
				if (destination.ContainsParameter(parameterName)) continue;

				MatchNode source = seekName == null ? leafNode : FindAncestorBySeekName(leafNode, seekName);
				string reference = seekName == null ? "@" + argumentName : seekName + ".@" + argumentName;
				Parameters arguments = source?.EntryArguments;
				if (arguments == null || !arguments.ContainsParameter(argumentName))
					throw new LanguageException($"Reaction '{leafNode.Engine.Reaction.Name}': its body reads '{reference}', but the node of Seek '{source?.Engine?.PatternDescription ?? seekName}' does not hold the arguments of its entry. A node restored from a coverage snapshot carries captures only.");

				Parameter argument = arguments[argumentName];
				destination[parameterName, argument.DeclaredType] = argument.GetValue();
			}
		}

		// K.1: build the per-level checkpoint dictionary (one entry per Seek level,
		// keyed by depth). For Many nodes the last accumulated EntryId wins — it is
		// the high-water mark for that level. Mirrors CheckpointCommit's static
		// CollectCheckpointLevelIds so the persisted CheckpointCommit and the
		// in-memory _checkpointBuffer stay in lockstep.
		private void CollectCheckpointLevelIds(MatchNode leafNode, Dictionary<int, long> destination)
		{
			int depth = 0;
			var current = leafNode;
			while (current != null)
			{
				current = current.Parent;
				depth++;
			}

			current = leafNode;
			int level = depth - 1;
			while (current != null)
			{
				long checkpointId;
				if (current.AccumulatedEventIds != null && current.AccumulatedEventIds.Count > 0)
				{
					checkpointId = current.AccumulatedEventIds[current.AccumulatedEventIds.Count - 1];
				}
				else
				{
					checkpointId = current.EntryId;
				}
				destination[level] = checkpointId;
				level--;
				current = current.Parent;
			}
		}

		// ForEach (F1b): materializes the captor node's set of obligations =
		// cartesian product of the captured source collections, as tuple keys.
		private void MaterializeObligations(MatchNode node)
		{
			if (forEachSpec == null) return;

			var sources = new List<System.Collections.IEnumerable>(forEachSpec.SourceVars.Count);
			foreach (string src in forEachSpec.SourceVars)
			{
				if (node.CapturedParams == null || !node.CapturedParams.ContainsParameter(src))
					throw new LanguageException($"ForEach: the source collection '${src}' was not captured by the captor Seek.");

				object val = node.CapturedParams[src]?.GetValue();
				if (!(val is System.Collections.IEnumerable enumerable) || val is string)
					throw new LanguageException($"ForEach: the source '${src}' is not a collection (it is {val?.GetType().Name ?? "null"}).");

				sources.Add(enumerable);
			}

			List<object[]> tuples = forEachSpec.CrossProduct(sources);
			var set = new HashSet<string>(tuples.Count);
			foreach (object[] tuple in tuples) set.Add(ObligationKey(tuple));
			node.RemainingObligations = set;
		}

		// Canonical key of an obligation / coverage tuple. Materialization and
		// discharge must match byte-for-byte, so both go through here (values
		// formatted culture-invariant).
		private string CoverageKey(Parameters parameters)
		{
			var vars = forEachSpec.TupleVars;
			object[] vals = new object[vars.Count];
			for (int i = 0; i < vars.Count; i++)
			{
				vals[i] = parameters.ContainsParameter(vars[i]) ? parameters[vars[i]]?.GetValue() : null;
			}
			return ObligationKey(vals);
		}

		private static string ObligationKey(object[] values)
		{
			var sb = new System.Text.StringBuilder();
			for (int i = 0; i < values.Length; i++)
			{
				if (i > 0) sb.Append("|#|");
				object v = values[i];
				if (v == null) sb.Append("<null>");
				else if (v is IFormattable f) sb.Append(f.ToString(null, System.Globalization.CultureInfo.InvariantCulture));
				else sb.Append(v.ToString());
			}
			return sb.ToString();
		}

		private void CollectEventIdsFromChain(MatchNode node, List<long> eventIds)
		{
			if (node == null) return;

			// K.1: include all accumulated event IDs for Many nodes. Without this,
			// the EventIdsToSkip path would mark only the first match per Many
			// level as elided, leaving the rest of the collapsed multiplicity in
			// the journal. This mirrors what CheckpointCommit.CollectEventIdsFromChain
			// already does for persistence.
			// K.2: an Exact node with zero accumulated matches (e.g. None that
			// succeeded vacuously) contributes no event IDs — there are no events
			// to mark as elided. The EntryId fallback (which would be 0 for an
			// eager-created Exact node that never matched) is skipped explicitly.
			int startIndex = eventIds.Count;
			var current = node;
			while (current != null)
			{
				// F4 Elide(seek:/seeks:): if there are target Seeks, only collect the ids of
				// the nodes whose Seek is in the set (e.g. elide the anchor event but
				// not its confirms). No targets -> the whole chain.
				if (IsSeekElideTarget(current))
				{
					if (current.AccumulatedEventIds != null && current.AccumulatedEventIds.Count > 0)
					{
						for (int i = current.AccumulatedEventIds.Count - 1; i >= 0; i--)
						{
							long accId = current.AccumulatedEventIds[i];
							eventIds.Add(accId);
						}
					}
					else if (current.Engine != null && current.Engine.IsExact)
					{
						// Exact with zero accumulated: a never-matched placeholder (vacuous None, or an
						// unfired eager child) has EntryId 0 and contributes nothing; a DIRECTLY-matched
						// exact node (e.g. a One opening seek, created as a match node without going
						// through accumulate) carries a real EntryId and is part of the trajectory.
						if (current.EntryId != 0)
						{
							eventIds.Add(current.EntryId);
						}
					}
					else
					{
						eventIds.Add(current.EntryId);
					}
				}
				current = current.Parent;
			}
			eventIds.Reverse(startIndex, eventIds.Count - startIndex);
		}

		// F4: is this node's Seek among the targets of Elide(seek:/seeks:)?
		// null = no filter (whole chain). Case-insensitive comparison (consistent
		// with Seek name validation).
		private bool IsSeekElideTarget(MatchNode current)
		{
			string[] targets = reactionAction.ElideTargetSeeks;
			if (targets == null) return true;
			if (current.Engine == null) return false;
			foreach (string t in targets)
			{
				if (string.Equals(t, current.Engine.PatternDescription, System.StringComparison.OrdinalIgnoreCase))
					return true;
			}
			return false;
		}

		internal void PruneNode(MatchNode node)
		{
			if (node == null) return;

			// Recursively prune all children (iterate in reverse to avoid .ToArray()).
			for (int i = node.Children.Count - 1; i >= 0; i--)
			{
				PruneNode(node.Children[i]);
			}

			// Release parameters back to the pool.
			if (node.CapturedParams != null)
			{
				node.CapturedParams.PurgeUserParameters();
				actorHandler.ParametersPool.Return(node.CapturedParams);
				node.CapturedParams = null;
			}

			if (node.ManyKey != null && node.Engine != null)
			{
				var bucketId = new ManyBucketId(node.Parent, node.Engine, node.ManyKey);
				if (manyBuckets.TryGetValue(bucketId, out MatchNode indexed) && ReferenceEquals(indexed, node))
					manyBuckets.Remove(bucketId);
			}

			// Remove from the parent's list.
			if (node.Parent != null)
			{
				node.Parent.Children.Remove(node);
			}
			else
			{
				// Root node: remove from the roots list.
				roots.Remove(node);
			}

			// Router support: drop this node from the per-depth open count BEFORE the
			// pool Return (which Clears CurrentDepth). CountNodeCreated is the sole
			// incrementer, PruneNode the sole decrementer, so the array stays exact.
			int depth = node.CurrentDepth;
			if (depth >= 0 && depth < openNodesAtDepth.Length && openNodesAtDepth[depth] > 0)
				openNodesAtDepth[depth]--;

			// Return the node to the pool.
			nodePool.Return(node);
			totalNodesPruned++;
		}

		private void PruneStaleNodes(long currentEntryId)
		{
			_staleNodesBuffer.Clear();

			// Look for stale nodes at all levels
			foreach (var root in roots)
			{
				CollectStaleNodes(root, currentEntryId, _staleNodesBuffer);
			}

			if (_staleNodesBuffer.Count > 0)
			{
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[MatchTree.Optimization] Pruning {_staleNodesBuffer.Count} stale nodes at EntryId={currentEntryId}");
#endif
				foreach (var node in _staleNodesBuffer)
				{
					PruneNode(node);
				}
			}
		}

		private void CollectStaleNodes(MatchNode node, long currentEntryId, List<MatchNode> result)
		{
			if (node == null) return;

			// Resume: NEVER prune an OPEN match as stale — one with coverage obligations left,
			// or one parked by .Aged. Its anchor must survive so the frontier does not advance
			// past it (if it were pruned, the resume would lose it), and the parked leaf itself
			// must survive to reach TickPendingSettle. The whole subtree is skipped. A parked
			// closing leg is a CHILDLESS leaf, so without this it would be the first thing the
			// staleness sweep collects — losing the settling match outright.
			if (node.Parent == null && IsOpenRootNode(node)) return;

			// Bottom-up: recurse into children first so the leaves get pruned
			for (int i = node.Children.Count - 1; i >= 0; i--)
			{
				CollectStaleNodes(node.Children[i], currentEntryId, result);
			}

			// After pruning children, check whether this node is now childless and stale
			long eventsSinceLastExpansion = currentEntryId - node.LastExpansionAttemptEntryId;
			if (eventsSinceLastExpansion > staleNodeThreshold && node.Children.Count == 0)
			{
				result.Add(node);
			}
		}
		private void CopyParameters(Parameters source, Parameters destination)
		{
			if (source == null || destination == null) return;

			foreach (var param in source)
			{
				destination[param.Name, param.ParameterType] = param.GetValue();
			}
		}


		// PHASE 2: walks the Parent chain until it finds a MatchNode whose engine has the given name.
		private static MatchNode FindAncestorBySeekName(MatchNode start, string seekName)
		{
			if (start == null || string.IsNullOrEmpty(seekName)) return null;

			var current = start;
			while (current != null)
			{
				if (current.Engine != null && string.Equals(current.Engine.PatternDescription, seekName, StringComparison.OrdinalIgnoreCase))
				{
					return current;
				}
				current = current.Parent;
			}
			return null;
		}

		// PHASE 2: injects the value of an ancestor's symbol under the placeholder name.
		// The only cross-seek symbol is OccurredAt (the ancestor event's occurrence time);
		// it is the sole system value the matcher carries per matched event. Ip/User live in
		// the Playbill side-store and never travel in a matched ancestor; EntryId is a
		// Program-level property, not a Where parameter — neither is a valid scoped symbol.
		private static void InjectScopedSymbol(Parameters target, string placeholder, string symbolName, MatchNode ancestor)
		{
			ArgumentNullException.ThrowIfNull(target);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(placeholder);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(symbolName);
			ArgumentNullException.ThrowIfNull(ancestor);

			if (string.Equals(symbolName, "OccurredAt", StringComparison.OrdinalIgnoreCase))
			{
				target[placeholder, typeof(DateTime)] = ancestor.OccurredAt;
				return;
			}

			// 'SeekName.@name': the argument 'name' of the entry that opened the ancestor's node.
			// The ancestor Seek admitted that entry only if its Action declares 'name', so the
			// arguments are there unless the node was restored from a coverage snapshot, which
			// persists the trajectory's captures but not the entries' arguments.
			Parameters arguments = ancestor.EntryArguments;
			if (arguments == null || !arguments.ContainsParameter(symbolName))
				throw new LanguageException($"'{ancestor.Engine?.PatternDescription}.@{symbolName}' cannot be read: the node of Seek '{ancestor.Engine?.PatternDescription}' (EntryId={ancestor.EntryId}) does not hold the arguments of its entry. A node restored from a coverage snapshot carries captures only.");

			Parameter argument = arguments[symbolName];
			target[placeholder, argument.DeclaredType] = argument.GetValue();
		}

		// Keeps the arguments of the entry that opens 'node' when a later Seek's Where reads
		// them as 'SeekName.@name'. CurrentActionArguments is built fresh for every event and
		// never mutated afterwards, so the node can hold the instance itself.
		private static void RetainEntryArguments(MatchNode node, ReactionEngine engine, SymbolTable symbolTable)
		{
			ArgumentNullException.ThrowIfNull(node);
			ArgumentNullException.ThrowIfNull(engine);
			ArgumentNullException.ThrowIfNull(symbolTable);

			if (!engine.RetainsEntryArguments) return;
			node.EntryArguments = symbolTable.CurrentActionArguments;
		}

		// Entry-argument admission. A Seek whose Where reads '@name', or whose entry a later
		// Seek reads as 'SeekName.@name', admits only an entry whose Action declares every such
		// name. It is a property of the Action's signature, the same for every invocation, so
		// an entry of an Action that does not declare the name is simply not this Seek's entry.
		// An argument whose journaled value could not be read back is not admitted either, the
		// graceful outcome the capture contract gives an unresolved declared parameter.
		private bool AdmitsEntryArguments(ReactionEngine engine, SymbolTable symbolTable, EventData eventData)
		{
			List<string> required = engine.RequiredEntryArguments;
			if (required == null) return true;

			Parameters arguments = symbolTable.CurrentActionArguments;
			foreach (string name in required)
			{
				if (arguments == null || !arguments.ContainsParameter(name))
				{
					if (eventData is ActionEventData actionData)
						engine.Reaction.ReportUndeclaredEntryArgument(engine, actionData.ActionId, name);
					return false;
				}

				Parameter argument = arguments[name];
				if (argument.ParameterModifier == Parameter.Out)
				{
					throw ReactionDefinitionFault.Mark(new LanguageException(
						$"The Where of Seek '{engine.PatternDescription}' reads '@{name}', an Out parameter of the matched Action. An Out parameter carries no journaled input value; read an In, InOut or Eval argument instead."));
				}
				if (argument.IsEmpty) return false;
			}
			return true;
		}

		// Binds this entry's '@name' arguments into the Where's parameter set. A capture of the
		// trajectory with the same name wins: it is already in the set and it is the binding the
		// author named in a pattern.
		private static void InjectEntryArguments(ReactionEngine engine, Parameters target, Parameters matchedParameters, SymbolTable symbolTable)
		{
			List<string> names = engine.EntryArgumentNames;
			if (names == null) return;

			Parameters arguments = symbolTable.CurrentActionArguments;
			foreach (string name in names)
			{
				if (matchedParameters.ContainsParameter(name)) continue;
				Parameter argument = arguments[name];
				target[name, argument.DeclaredType] = argument.GetValue();
			}
		}

		// Only '@name' reads an entry argument; a bare 'name' keeps its meaning (a capture, a
		// helper such as 'time', a class, an enum symbol). When a Where fails to build and one
		// of its bare names is neither a capture nor resolvable, but the matched entry declares
		// an argument of that name, the intent was almost certainly '@name': say so instead of
		// surfacing the type error the unresolved name produced.
		private static LanguageException BareEntryArgumentHint(ReactionEngine engine, Parameters matchedParameters, SymbolTable symbolTable, LanguageException fault)
		{
			List<string> bareNames = engine.BareWhereNames;
			Parameters arguments = symbolTable.CurrentActionArguments;
			if (bareNames == null || arguments == null) return null;

			foreach (string name in bareNames)
			{
				if (matchedParameters.ContainsParameter(name)) continue;
				if (!arguments.ContainsParameter(name)) continue;
				return ReactionDefinitionFault.Mark(new LanguageException(
					$"The Where of Seek '{engine.PatternDescription}' uses '{name}', which is not a capture of the trajectory. The matched entry declares an argument '{name}': write '@{name}' to read it. ({fault.Message})"));
			}
			return null;
		}

		// Evaluates the engine's Where clause against the current event.
		// Returns true if the filter passes, false if the match must be discarded.
		// The only system symbol injected into a Where is @OccurredAt (= the event's OccurredAt),
		// mirroring how rehydration injects the event time (ApplyActionInvocationArguments), but
		// named for what it is — a past occurrence time, not wall-clock "now". Ip/User live in the
		// Playbill side-store and never travel to the matcher; EntryId is a Program-level property,
		// not a Where parameter. The lexer treats '@' as whitespace and discards it, so '@OccurredAt'
		// parses to 'OccurredAt' and matches the injected parameter.
		// PHASE 2: 'SeekName.@Symbol' is pre-processed in Reaction into placeholders '_seek_SeekName_Symbol'
		// that are resolved here by walking parentNode.Parent until finding the MatchNode whose engine
		// has the corresponding name.
		// Where compilation: the preferred path caches the compiled Program in
		// engine.CachedWhereProgram (populated by Reaction.CompileWhereExpressions
		// at the start of Execute). Per-event only the Values of the engine-dedicated
		// Parameters are updated and the compiled delegate is invoked. The
		// re-parse + interpreted path is kept as a fallback for
		// callsites that bypass CompileWhereExpressions.
		private bool EvaluateWhereIfPresent(ReactionEngine engine, Parameters matchedParameters, SymbolTable symbolTable, EventData eventData, MatchNode parentNode)
		{
			ArgumentNullException.ThrowIfNull(engine);
			ArgumentNullException.ThrowIfNull(matchedParameters);
			ArgumentNullException.ThrowIfNull(symbolTable);
			ArgumentNullException.ThrowIfNull(eventData);

			// Entry arguments: '@name' (this entry) and 'SeekName.@name' (an earlier Seek's entry)
			// read journaled invocation arguments. Admission runs even without a Where of its own,
			// because a later Seek may read this Seek's entry.
			if (!AdmitsEntryArguments(engine, symbolTable, eventData)) return false;
			if (!engine.HasWhere) return true;

			Program cached = engine.CachedWhereProgram;
			if (cached != null)
			{
				// Where compilation fast path. The Program is parsed once at startup
				// (Reaction.CompileWhereExpressions) and stored on the engine. Its
				// compiled lambda resolves each parameter slot by name from the
				// Parameters instance it receives per invocation
				// (Parameter.RuntimeSymbolLookupExpression). We keep a dedicated
				// instance on the engine — the set SolveReferences resolved against,
				// reused to avoid a per-event allocation — and only mutate values
				// per event via the indexer, which reuses existing Parameter
				// objects (Parameters.SetParameter looks up by name and updates
				// parameter.Value, which writes instance.value — the exact field
				// the lambda reads). The lock serializes population + invocation
				// because the dedicated Parameters is engine-shared mutable state
				// and the first call also performs SolveReferences + Compile.
				lock (engine.WhereCompileLock)
				{
					Parameters dedicated = engine.GetOrCreateCachedWhereParameters();
					foreach (var param in matchedParameters)
					{
						dedicated[param.Name, param.ParameterType] = param.GetValue();
					}
					dedicated["OccurredAt", typeof(DateTime)] = eventData.OccurredAt;
					InjectEntryArguments(engine, dedicated, matchedParameters, symbolTable);
					if (engine.SeekScopedRefs != null)
					{
						foreach (var kvp in engine.SeekScopedRefs)
						{
							string placeholder = kvp.Key;
							string seekName = kvp.Value.seekName;
							string symbolName = kvp.Value.symbolName;
							MatchNode ancestor = FindAncestorBySeekName(parentNode, seekName);
							if (ancestor == null)
								throw new LanguageException($"Where of Seek '{engine.PatternDescription}' references '{seekName}.@{symbolName}' but Seek '{seekName}' was not found in the current match chain.");

							InjectScopedSymbol(dedicated, placeholder, symbolName, ancestor);
						}
					}

					string output;
					try
					{
						output = cached.ExecuteExpression(dedicated);
					}
					catch (LanguageException fault)
					{
						LanguageException hint = BareEntryArgumentHint(engine, matchedParameters, symbolTable, fault);
						if (hint != null) throw hint;
						throw;
					}
					return string.IsNullOrEmpty(output);
				}
			}

			// Fallback: cache was not populated (e.g. CompileWhereExpressions did not
			// run, or the Reaction execution path bypassed the startup pass).
			// Preserves the legacy per-event re-parse + interpret behavior.
			Parameters whereParameters = actorHandler.ParametersPool.Rent();
			try
			{
				foreach (var param in matchedParameters)
				{
					whereParameters[param.Name, param.ParameterType] = param.GetValue();
				}

				whereParameters["OccurredAt", typeof(DateTime)] = eventData.OccurredAt;
				InjectEntryArguments(engine, whereParameters, matchedParameters, symbolTable);

				// PHASE 2: resolve scoped references SeekName.@Symbol by walking parentNode.Parent.
				if (engine.SeekScopedRefs != null)
				{
					foreach (var kvp in engine.SeekScopedRefs)
					{
						string placeholder = kvp.Key;
						string seekName = kvp.Value.seekName;
						string symbolName = kvp.Value.symbolName;
						MatchNode ancestor = FindAncestorBySeekName(parentNode, seekName);
						if (ancestor == null)
							throw new LanguageException($"Where of Seek '{engine.PatternDescription}' references '{seekName}.@{symbolName}' but Seek '{seekName}' was not found in the current match chain.");

						InjectScopedSymbol(whereParameters, placeholder, symbolName, ancestor);
					}
				}

				string wrappedScript = "Check(" + (engine.NormalizedWhereExpression ?? engine.WhereExpression) + ") Error '__where_failed__';";
				Program program;
				try
				{
					var parser = new Parser(actorHandler.Libraries, symbolTable);
					parser.SetSource(wrappedScript);
					program = parser.Parse(isQuery: true, isCheck: false);
					program.AdjustCompilationMode(useInterpretedMode: true, CompilationModePolicy.AlwaysInterpreted);
					program.SolveReferences(whereParameters, withStaticValidation: true);
				}
				catch (Exception buildFault)
				{
					// A Where that cannot be parsed or resolved fails for every entry.
					LanguageException hint = buildFault is LanguageException languageFault
						? BareEntryArgumentHint(engine, matchedParameters, symbolTable, languageFault)
						: null;
					if (hint != null) throw hint;
					ReactionDefinitionFault.Mark(buildFault);
					throw;
				}
				program.LoadArguments(whereParameters);

				string output = program.Execute();
				return string.IsNullOrEmpty(output);
			}
			finally
			{
				whereParameters.PurgeUserParameters();
				actorHandler.ParametersPool.Return(whereParameters);
			}
		}
		// ===== RESUME OPTIMIZATION (checkpoint redesign, steps 2-4) =====
		// Detail + matrix: notes/reactions-checkpoint-policy.md.
		//
		// The per-seek scalar lexicographic model is dropped for coverage: concurrent
		// multi-anchor matches close OUT of order and have no total order. Resume is
		// governed by TWO global cursors: the read-front (high-water = max scanned
		// entryId, provided by the caller) and the closed-frontier, which is the
		// largest entryId below which EVERY coverage anchor has already closed (coverage
		// complete + settled + elided). On the next Execute it re-reads from the
		// closed-frontier instead of from genesis.

		// Closed-frontier = (oldest open anchor) - 1; if there are no open anchors, everything
		// scanned has closed -> the frontier is the read-front. Step 3: .Aged parks this
		// frontier because a complete-but-parked node counts as OPEN (see IsOpenRoot), so the
		// frontier does not advance past an unsettled closure.
		internal long ComputeClosedFrontier(long highWater)
		{
			long minOpenAnchor = long.MaxValue;
			foreach (var root in roots)
			{
				if (IsOpenRootNode(root) && root.EntryId < minOpenAnchor)
					minOpenAnchor = root.EntryId;
			}

			if (minOpenAnchor == long.MaxValue) return highWater;
			long cf = minOpenAnchor - 1;
			return cf < 0 ? 0 : cf;
		}

		// A root is OPEN if it still has coverage obligations left to cover, or if its match is
		// already complete but parked by .Aged (PendingSettle anywhere in its subtree). Closed =
		// no obligations left and nothing parked (it already fired ExecuteCompleteMatch).
		//
		// The parked clause is NOT coverage-specific: any closing leg can park, so any root can
		// be held open by an unsettled closure. What stays coverage-specific is the obligation
		// clause — a root without a ForEach has no RemainingObligations, so an ORDINARY
		// incomplete trajectory is not "open" here and keeps taking part in stale pruning. That
		// distinction is deliberate: treating every unfired root as open would pin the frontier
		// on the whole tree and disable the pruning that keeps a pass O(N).
		//
		// The pending-settle scan must recurse into ALL descendants, not just direct children:
		// with an intermediate ThenSeek leg between the captor and the closing leg (>= 3 seeks)
		// the closing node is a GRANDCHILD of the anchor, not a direct child. Scanning only
		// direct children would miss it, report the anchor "closed" and let the frontier advance
		// past an unsettled closure; the next resume would start past the anchor and lose the
		// parked match. This mirrors CollectPendingSettleNodes (the settle tick), which already
		// recurses — both routes must agree on what "parked" means.
		// Many().ExceptLast() adds one more kind of open root: every bucket of its Many
		// Seek, until the end of the pass marks it (ElideSupersededMembers). The stale sweep
		// must not collect a bucket before then, or its members would go unmarked.
		private bool IsOpenRootNode(MatchNode root)
		{
			if (root == null) return false;
			if (reactionAction.ElideExceptLast && root.Engine != null && root.Engine.IsMany) return true;
			return IsOpenRoot(root);
		}

		private static bool IsOpenRoot(MatchNode root)
		{
			if (root == null) return false;
			if (root.RemainingObligations != null && root.RemainingObligations.Count > 0) return true;
			if (root.PendingSettle) return true;
			return AnyDescendantPendingSettle(root);
		}

		private static bool AnyDescendantPendingSettle(MatchNode node)
		{
			foreach (var child in node.Children)
			{
				if (child.PendingSettle) return true;
				if (AnyDescendantPendingSettle(child)) return true;
			}
			return false;
		}

		// Step 4: snapshot of the open coverage matches for the cold-start of a
		// pure replication consumer (does not re-read the journal; restores and resumes at the front).
		internal List<CoverageMatchSnapshot> SnapshotOpenCoverageMatches()
		{
			var result = new List<CoverageMatchSnapshot>();
			foreach (var root in roots)
			{
				if (!IsOpenRoot(root)) continue;

				var snap = new CoverageMatchSnapshot
				{
					AnchorEntryId = root.EntryId,
					AnchorOccurredAt = root.OccurredAt,
					RemainingObligations = root.RemainingObligations != null ? new List<string>(root.RemainingObligations) : new List<string>(),
					PendingSettle = false,
					AccumulatedConfirmIds = new List<long>(),
				};

				foreach (var child in root.Children)
				{
					if (child.PendingSettle)
					{
						snap.PendingSettle = true;
						snap.LastConfirmOccurredAt = child.SettleAnchorOccurredAt;
						if (child.AccumulatedEventIds != null)
							snap.AccumulatedConfirmIds.AddRange(child.AccumulatedEventIds);
					}
				}

				result.Add(snap);
			}
			return result;
		}

		// Step 4: reconstructs the open captor roots from a snapshot, BEFORE
		// rehydration. The subsequent resume starts at the front: new confirms discharge
		// the restored obligations and, once emptied, fire the anchor's elision (whose entryId
		// is preserved even though its event is not re-read). A match parked by .Aged is restored
		// as a pending-settle coverage child so the tick fires it once it settles.
		internal void RestoreOpenCoverageMatches(List<CoverageMatchSnapshot> snapshots, List<ReactionEngine> engines)
		{
			ArgumentNullException.ThrowIfNull(snapshots);
			ArgumentNullException.ThrowIfNull(engines);
			if (engines.Count == 0) return;

			var captorEngine = engines[0];
			var coverageEngine = engines[engines.Count - 1];

			foreach (var snap in snapshots)
			{
				var root = nodePool.Rent();
				root.EntryId = snap.AnchorEntryId;
				root.OccurredAt = snap.AnchorOccurredAt;
				root.CapturedParams = actorHandler.ParametersPool.Rent();
				root.Engine = captorEngine;
				root.CurrentDepth = 0;
				root.Parent = null;
				root.LastExpansionAttemptEntryId = snap.AnchorEntryId;
				root.RemainingObligations = new HashSet<string>(snap.RemainingObligations ?? new List<string>());
				roots.Add(root);
				CountNodeCreated(root);

				if (snap.PendingSettle)
				{
					var child = nodePool.Rent();
					child.EntryId = snap.AnchorEntryId;
					child.OccurredAt = snap.AnchorOccurredAt;
					child.CapturedParams = actorHandler.ParametersPool.Rent();
					child.Engine = coverageEngine;
					child.CurrentDepth = engines.Count - 1;
					child.Parent = root;
					child.LastExpansionAttemptEntryId = snap.AnchorEntryId;
					child.PendingSettle = true;
					if (snap.AccumulatedConfirmIds != null)
					{
						foreach (long id in snap.AccumulatedConfirmIds)
							child.AccumulateEventId(id, snap.LastConfirmOccurredAt);
					}
					child.LastAccumulatedOccurredAt = snap.LastConfirmOccurredAt;
					// The restored node carries no frozen batch: the snapshot persists the anchor
					// and the confirm ids, and the batch is rebuilt by the chain walk (which is
					// what applies the Elide(seek:) targeting). Only the age reference is restored.
					child.SettleAnchorOccurredAt = snap.LastConfirmOccurredAt;
					root.Children.Add(child);
					CountNodeCreated(child);
				}
			}
		}

		internal void Clear()
		{
			for (int i = roots.Count - 1; i >= 0; i--)
			{
				PruneNode(roots[i]);
			}
			roots.Clear();
			manyBuckets.Clear();
		}
		internal int ActiveNodeCount
		{
			get
			{
				int count = roots.Count;
				foreach (var root in roots)
				{
					count += CountDescendants(root);
				}
				return count;
			}
		}

		private int CountDescendants(MatchNode node)
		{
			int count = 0;
			foreach (var child in node.Children)
			{
				count++;
				count += CountDescendants(child);
			}
			return count;
		}
	}
}
