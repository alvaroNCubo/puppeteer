using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.Interpreter;
using Puppeteer.EventSourcing.Interpreter.Formatters;
using Puppeteer.EventSourcing.Interpreter.Libraries;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;

namespace Puppeteer.EventSourcing.Follower
{
	internal enum HydrationMode
	{
		Shared,
		Independent
	}

	public enum ReactionMode
	{
		Cue,
		Job
	}

	public enum ReactionActivation
	{
		DirectorOnly,
		CastOnly,
		Company
	}

	public class ReactionModeBuilder
	{
		private readonly Reactions reactions;
		private readonly string name;
		// Push destination of the DECLARING SCOPE, carried down the fluent chain so it can
		// be installed on the Reaction the leaf activation verb creates. Null for a
		// reaction declared directly on actor.Reactions (it uses the actor's default sink).
		// Carried as constructor state on purpose — not as a field on Reactions — so an
		// unfinished chain can never leak its scope onto the next declaration.
		private readonly IOutputSink scopeSink;
		private readonly IOutputFormatter scopeFormat;

		internal ReactionModeBuilder(Reactions reactions, string name)
			: this(reactions, name, null, null)
		{
		}

		internal ReactionModeBuilder(Reactions reactions, string name, IOutputSink scopeSink, IOutputFormatter scopeFormat)
		{
			this.reactions = reactions;
			this.name = name;
			this.scopeSink = scopeSink;
			this.scopeFormat = scopeFormat;
		}

		public ReactionActivationBuilder Cue()
		{
			return new ReactionActivationBuilder(reactions, name, ReactionMode.Cue, scopeSink, scopeFormat);
		}

		public ReactionActivationBuilder Job()
		{
			return new ReactionActivationBuilder(reactions, name, ReactionMode.Job, scopeSink, scopeFormat);
		}
	}

	public class ReactionActivationBuilder
	{
		private readonly Reactions reactions;
		private readonly string name;
		private readonly ReactionMode mode;
		private readonly IOutputSink scopeSink;
		private readonly IOutputFormatter scopeFormat;

		internal ReactionActivationBuilder(Reactions reactions, string name, ReactionMode mode)
			: this(reactions, name, mode, null, null)
		{
		}

		internal ReactionActivationBuilder(Reactions reactions, string name, ReactionMode mode, IOutputSink scopeSink, IOutputFormatter scopeFormat)
		{
			this.reactions = reactions;
			this.name = name;
			this.mode = mode;
			this.scopeSink = scopeSink;
			this.scopeFormat = scopeFormat;
		}

		public Reaction DirectorOnly()
		{
			return reactions.CreateReaction(name, mode, ReactionActivation.DirectorOnly, scopeSink, scopeFormat);
		}

		public Reaction CastOnly()
		{
			return reactions.CreateReaction(name, mode, ReactionActivation.CastOnly, scopeSink, scopeFormat);
		}

		public Reaction Company()
		{
			return reactions.CreateReaction(name, mode, ReactionActivation.Company, scopeSink, scopeFormat);
		}
	}

	public class Reaction : DB.IActorEventJournalClient
	{
		private readonly string name;
		private readonly Reactions reactions;
		private readonly ActorHandler actorHandler;
		private readonly ReactionMode mode;
		private readonly ReactionActivation activation;

		private long reactionId = long.MinValue;
		private long lastProcessedEntryId = long.MinValue;
		internal long LastProcessedEntryId => lastProcessedEntryId;

		// IActorIntrospection (ShowReactions / ShowReaction) reads the
		// reactionId assigned during Execute() to query the DiaryStorage
		// checkpoint tuple per Seek. Returns long.MinValue when the Reaction
		// has never been executed; the introspection surface treats that as
		// (detected=0, confirmed=0) since no checkpoint row exists yet.
		internal long ReactionId => reactionId;

		// A dry match replays the journal against the pattern and records the
		// matches in LastMatches, but has no persistent identity: it neither
		// registers itself in DiaryStorage.ReactionRegistry nor reads or writes a
		// checkpoint, a frontier or a snapshot. Persistent backends guard their
		// checkpoint store (positive entryId, monotonic cursor), so "match, then
		// reset the cursor to genesis" is not an available shortcut for a query;
		// not persisting is. Every Execute of a dry match therefore starts from
		// genesis, which is exactly the "same pattern + same journal -> same
		// result" property a query needs.
		private bool isDryMatch;

		internal Reaction AsDryMatch()
		{
			isDryMatch = true;
			return this;
		}

		internal void RequestShutdown()
		{
			actorReactions?.RequestShutdown();

			// The threaded flow does not need this: its push loop returns and Execute closes
			// the observation on its own way out. An observation left open by a flow that has
			// no loop has no other way to end, and shutting the reaction down is what ends it.
			if (observationOpen) CloseObservation();
		}

		private List<ReactionEngine> reactionEngines;

		private bool isNew;

		private HydrationMode hydrationMode;
		private bool hydrationModenSet = false;

		private string hydrationUntilSeek = null;

		// Universal quantifier of the Reaction: (a,b,c) in $x × $y × $z. Declared
		// after the Seek that captures the source collections; the set of
		// obligations (cartesian product) is materialized when that Seek matches (F1b).
		private ForEachSpec forEachSpec = null;

		// Resume optimization (checkpoint redesign, step 4). Opt-in for the
		// "Cue / Replication / pure-consumer" row of the matrix: the push transport does NOT
		// rewind, so the cold-start cannot re-read. Instead the open coverage matches are
		// restored from a snapshot and resumed at the frontier. For Job/Cue with a
		// local journal (default) it is NOT enabled: there the resume is re-reading [closed, high-water].
		private bool useSnapshotResume = false;

		private MatchTree matchTree;
		private ReactionAction reactionAction;
		// SymbolTable scope invariant: Reaction owns a SymbolTable INSTANCE
		// SEPARATE from actorHandler.symbolTable. It is created in Execute()
		// and populated with Reaction-only globals ('time' = Temporal helper
		// for time.Days/Hours/..., plus per-engine globals registered during
		// Action parsing via UpdateSymbolTableFromProgram). Any Parser used
		// to parse Reaction-scope scripts (event scripts, Where expressions,
		// cached Action programs) MUST be constructed against THIS instance
		// — a parser bound to actorHandler.symbolTable cannot resolve 'time'
		// (or any Reaction-only global) and silently types it as Object,
		// breaking static validation. This is why the Parser pool lives on
		// Reaction itself, not on ActorHandler.
		private SymbolTable symbolTable;
		// Per-Reaction Parser pool. Bound to this Reaction's local symbolTable
		// (which holds 'time' and per-engine globals — distinct from
		// actorHandler.symbolTable). Allocated alongside symbolTable in
		// Execute() and reused for every script parse during that Execute
		// (event scripts in Pattern.Match, Action cache misses in
		// SolveActionReferences, Where pre-compile in CompileWhereExpressions,
		// and UpdateSymbolTable). Eliminates per-event Parser allocations
		// in the hot path.
		internal ActorHandler.ConcurrentParsersPool ParsersPool;

		private ReactionActionType actionType = ReactionActionType.None;

		private string scriptForCmd;
		private string scriptForChk;
		// Check of a Causation.Continue(check:, script). Unlike
		// scriptForChk (the `when:` of Program.Emit, which is evaluated locally
		// before the emit), this check is NOT evaluated here: it travels in the
		// TellEnvelope.Check so the RECEIVER runs it as CheckThenCommand.
		private string causationCheck;
		private Action<Parameters> _configureParameters;

		// ===== VALIDITY METADATA (PHASE 6) =====
		// Controls validity and runtime state of the reaction.
		private bool isActive = true;                      // If false, the reaction will not execute.
		private DateTime expirationDate = DateTime.MinValue; // DateTime.MinValue = no limit; any other value = expiration date.

		// ===== PARSED-PROGRAM CACHE (Commits D-E) =====
		// Cache of parsed Programs keyed by ActionId for ActionEventData.
		// - Stores only the Program with resolved references (types, IsParameter=true).
		// - Does NOT store parameter values (they are reloaded per event via LoadArguments).
		// - Implements LRU (Least Recently Used) with a 100-entry cap.
		// - Each entry contains: (parsed Program, lastAccessTick for LRU).
		// Purpose: avoid re-parsing the same script for every ActionEventData.
		// Mutable holder rather than a value tuple: the LRU tick is touched on EVERY event,
		// and a tuple value can only be updated by re-inserting it into the dictionary.
		private sealed class CachedActionProgram
		{
			internal Program Program;
			internal int LastAccessTick;
		}

		private Dictionary<int, CachedActionProgram> cachedPrograms;
		private int cacheAccessTick = 0;
		private const int MAX_CACHE_SIZE = 100;

		// ===== PER-ActionId SHAPE =====
		// An Action's DECLARATION is fixed for its lifetime — every invocation of the same
		// ActionId carries the same one; only the VALUES differ per entry. Two derivations of
		// that declaration were nevertheless rebuilt on EVERY journal entry the reaction read:
		// its text (serialised, then parsed straight back to reconstruct a shape already known)
		// and the set of its declared parameter names (a fresh HashSet, refilled). Both are
		// hoisted here, keyed by ActionId and filled on first sighting.
		//
		// NOT cached: the Parameters instance built from the declaration. That one holds this
		// entry's values and is handed to the matcher as the per-event value source, so it must
		// stay fresh per entry — sharing it would leak one invocation's arguments into the next.
		// Lives and dies with cachedPrograms (built in Execute, released in ClearProgramCache),
		// so a rerun re-derives it rather than trusting state from a previous pass.
		private sealed class ActionShape
		{
			internal string Declarations;
			internal HashSet<string> DeclaredNames;
		}
		private Dictionary<int, ActionShape> actionShapes;

		// The Action's shape, derived once. Returns null when the Action is not in the
		// handler's cache — the caller then behaves exactly as it did before any of this
		// was cached.
		private ActionShape GetActionShape(int actionId)
		{
			if (actionShapes != null && actionShapes.TryGetValue(actionId, out ActionShape cached)) return cached;

			if (!actorHandler.TryGetAction(actionId, out var entry)) return null;

			// Read from the frozen declarations, never from entry.Program.Parameters: that is a
			// live instance owned by the invocation that runs the Action (see
			// CommandCacheEntry.ParameterDeclarations).
			Parameters declared;
			try
			{
				declared = new Parameters(entry.ParameterDeclarations);
			}
			catch (Exception ex)
			{
				throw DeclarationCannotBeReadBack(actionId, entry.ParameterDeclarations, ex);
			}

			ActionShape shape = new ActionShape
			{
				Declarations = entry.ParameterDeclarations,
				DeclaredNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
			};
			foreach (var p in declared)
			{
				if (p?.Name != null) shape.DeclaredNames.Add(p.Name);
			}

			if (actionShapes != null) actionShapes[actionId] = shape;
			return shape;
		}

		// ===== TRAJECTORY INDEX (event routing) =====
		// Per-ActionId bitmask over Seek levels the ActionId can STRUCTURALLY satisfy (bit k
		// set <=> reactionEngines[k].StructurallyAdmits(entry.Script)). mask == 0 => the
		// ActionId is globally irrelevant to this Reaction. Derived state: computed lazily on
		// the first sighting of each ActionId (from its FIXED body, no argument values), never
		// persisted, rebuilt fresh each Execute — so it re-warms after a resume and a new
		// ActionId defined mid-replay is just a new first-sighting (no invalidation). Read only
		// when ActorHandler.ReactionEventRoutingEnabled.
		private Dictionary<int, long> actionIdSeekMask;

		// ===== OPTIMIZATION METRICS (Commit E) =====
		// Metrics that evaluate Program-cache effectiveness.
		private int cacheHits = 0;              // How many times a cached Program was reused.
		private int cacheMisses = 0;            // How many times the script had to be parsed (cache miss).
		private int parametersRegistered = 0;   // Total parameters registered into SymbolTable.
		private Stopwatch parameterRegistrationTime = new Stopwatch();  // Time spent registering parameters.

		// ===== DIAGNOSTIC METRICS (Commit G) =====
		// Metrics that monitor errors and runtime robustness.
		private int actionEventsProcessed = 0;          // Total ActionEventData processed.
		private int actionIdNotFoundErrors = 0;         // ActionIds not found in cache (events skipped).
		private int argumentsDeserializationErrors = 0; // Errors deserializing Arguments (events skipped).
		private int parseErrors = 0;                    // Parsing or validation errors (events skipped).

		// Last reference-resolution failure for an ActionEventData (message + ActionId).
		// SolveActionReferences swallows the exception so matching can proceed, but the
		// cause was previously only visible via Debug output — invisible in a release
		// leader, where this failure is exactly what leaves an observed action's
		// @parameters unresolved. Captured here (and routed to the actor Logger) so the
		// cause is diagnosable in production, not only under a debugger.
		private string lastResolutionErrorMessage = null;
		private int lastResolutionErrorActionId = 0;

		private ActorReactions actorReactions;
		private readonly EventDataPool pushEventDataPool = new EventDataPool(32);

		// The journal's record-written subscription only APPENDS, so registering one per
		// Execute would pile up a subscriber per call, each holding a dead ActorReactions.
		// It is registered once and routes to whichever ActorReactions this Reaction is
		// currently running under.
		private bool cueSubscriptionRegistered;

		// True while this reaction's OBSERVATION is open: the match tree, the program cache
		// and the symbol table are alive and will accept more events.
		//
		// THE LIFETIME IS NAMED HERE ON PURPOSE, and a later change should not quietly tie
		// it back to how long a call happens to take. Until this existed, the observation
		// lived exactly as long as Execute did -- which worked only because a Cue ended in
		// a push loop INSIDE that call, so "the call is running" and "the reaction is
		// observing" were the same fact by accident. They are not the same fact: a runtime
		// with no worker threads has no loop to hold the call open, and a Cue there is
		// armed by an Execute that RETURNS and is carried forward by the commits that
		// follow. Closing on the way out of Execute would hand those commits a match tree
		// that had already been cleared -- events consumed, cursor advanced, nothing ever
		// matched. Measured, not reasoned: the same act matched when read from the journal
		// and did not when fed after Execute returned.
		private bool observationOpen;

		// Records one commit's fan-out may spend on this Cue before returning the thread to
		// the command. See ActorReactions.PumpInline for why a bound here cannot starve the
		// queue. Settable so a fixture can drive the tail case without journaling a hundred
		// records to reach it; nothing in the framework changes it.
		internal const int INLINE_CUE_BUDGET = 64;
		internal int InlineCueBudget { get; set; } = INLINE_CUE_BUDGET;

		// Drives the one-thread flow on a host that HAS worker threads. The flow is chosen
		// by a capability probe; nothing in the framework sets this. Per Reaction on
		// purpose, never process-wide: a static seam is read by whatever else runs beside
		// it, which is exactly how a sibling fixture once passed alone and failed in suite.
		internal bool ForceInlineCue { get; set; }

		// True when this reaction must reduce on the thread that journals, because there is
		// no other thread to hand the work to.
		//
		// Readable from outside because ACTIVATION has to follow the same answer: a host
		// that arms a Cue must know whether Execute is going to return. Asking the reaction
		// keeps that a single decision -- two independent seams could disagree, and the
		// disagreement that matters would hang the host's Start on a push loop.
		internal bool ReducesCueInline => ForceInlineCue || ActorHandler.HasNoWorkerThreads;

		// B.2: Reaction-level match cache. Keyed by (Pattern, parsed Program
		// AST, initial Parameters signature, Program parameters signature). Negative
		// caching included: failed matches are stored with Matched=false so
		// repeated events with identical inputs skip the matcher entirely.
		// Single-threaded access assumed (consistent with cachedPrograms
		// above); the cache lives on the Reaction so multiple Patterns of
		// the same Reaction share the dictionary while remaining
		// distinguishable via the Pattern reference in the key.
		private readonly ReactionMatchCache matchCache = new ReactionMatchCache();
		internal ReactionMatchCache MatchCache => matchCache;

		// Phase A: aggregate count of complete matches (OnMatch chain reached
		// the final Seek and the action was about to execute). Plus a fixed-
		// size ring buffer of the last N MatchSnapshots, capturing the
		// bindings and chain at the moment of detection. The ring is
		// in-memory only; lock is taken on every append and on every read
		// (snapshot copy is returned). Capacity intentionally fixed: 32
		// covers typical retrospective-assertion windows without growing
		// per-Reaction memory unbounded across long-running pods.
		private const int LastMatchesCapacity = 32;
		private long matchCount;
		private readonly MatchSnapshot[] lastMatchesBuffer = new MatchSnapshot[LastMatchesCapacity];
		private int lastMatchesCursor;
		private int lastMatchesCount;
		private readonly object lastMatchesLock = new object();

		internal Reaction(Reactions reactions, string name, ReactionMode mode, ReactionActivation activation)
		{
			ArgumentNullException.ThrowIfNull(reactions);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);

			this.name = name;
			// Reactions replay the journal forward only — the append-only substrate
			// has a single natural reading order. reactionEngines is allocated here
			// (formerly inside ReadForward/ReadBackward) so the list is ready before
			// the first Seek(); an empty list is the "no Seek declared yet" state.
			this.reactionEngines = new List<ReactionEngine>();
			this.reactions = reactions;
			this.actorHandler = reactions.ActorHandler;
			this.mode = mode;
			this.activation = activation;
		}

		public string Name => name;

		// ===== OBSERVABILITY EXPOSURE =====
		// Read-only view of internal counters. Choreography PerformanceTracer
		// samples these via ObservableCounter/Gauge and emits a "Reaction.Stopped"
		// Span with all of them when the reaction ends gracefully.
		// Reads are non-atomic on purpose: best-effort metrics are standard,
		// and sampling tolerates inconsistencies.
		public long ActionEventsProcessed          => actionEventsProcessed;
		public long CacheHits                      => cacheHits;
		public long CacheMisses                    => cacheMisses;
		// B.2: match-cache observability. CacheHits/CacheMisses above count the
		// parsed-Program LRU (Commit E); these count the new per-Pattern match
		// cache (skip the matcher entirely on hit).
		public long MatchCacheHits                 => matchCache.Hits;
		public long MatchCacheMisses               => matchCache.Misses;
		public int MatchCacheSize                  => matchCache.Count;
		public long ParametersRegistered           => parametersRegistered;
		public long ActionIdNotFoundErrors         => actionIdNotFoundErrors;
		public long ArgumentsDeserializationErrors => argumentsDeserializationErrors;
		public long ParseErrors                    => parseErrors;
		// Human-readable description of the most recent reference-resolution failure
		// (or null if none), so an operator can see WHY an observed action's
		// @parameters failed to resolve without attaching a debugger.
		public string LastResolutionError          => lastResolutionErrorMessage == null ? null : $"ActionId={lastResolutionErrorActionId}: {lastResolutionErrorMessage}";
		public TimeSpan ParameterRegistrationTime  => parameterRegistrationTime.Elapsed;
		public DateTime LastActionAt               { get; private set; }

		// Phase A observability. MatchCount counts complete-match detections
		// (advance through the final Seek); LastMatches returns the most
		// recent N snapshots in chronological order (oldest first, newest
		// last). Reads are snapshot copies, so the caller can iterate without
		// holding any lock. ResetCounters() is the in-memory reset for tests
		// or operational tooling that wants a fresh zero baseline without
		// re-invoking Execute(); cero I/O.
		public long MatchCount => Interlocked.Read(ref matchCount);

		public IReadOnlyList<MatchSnapshot> LastMatches
		{
			get
			{
				lock (lastMatchesLock)
				{
					int count = lastMatchesCount;
					if (count == 0) return Array.Empty<MatchSnapshot>();

					var result = new MatchSnapshot[count];
					int start = (count < LastMatchesCapacity) ? 0 : lastMatchesCursor;
					for (int i = 0; i < count; i++)
					{
						result[i] = lastMatchesBuffer[(start + i) % LastMatchesCapacity];
					}
					return result;
				}
			}
		}

		public void ResetCounters()
		{
			Interlocked.Exchange(ref matchCount, 0);

			if (reactionEngines != null)
			{
				foreach (var engine in reactionEngines)
				{
					engine.ResetSeekCounters();
				}
			}

			lock (lastMatchesLock)
			{
				for (int i = 0; i < LastMatchesCapacity; i++)
				{
					lastMatchesBuffer[i] = null;
				}
				lastMatchesCursor = 0;
				lastMatchesCount = 0;
			}
		}

		// Called from MatchTree.ExecuteCompleteMatch the moment the chain is
		// fully resolved (after CollectAllParametersFromChain, before
		// ExecuteAction). Bindings are filtered to exclude Now/User/Ip so
		// the snapshot reflects domain captures only — mirrors the filter
		// applied by HashParameters8 for the lab callbacks.
		internal void RecordCompleteMatch(long triggeringEntryId, DateTime occurredAt, long[] chain, Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(chain);

			Interlocked.Increment(ref matchCount);

			var bindings = new Dictionary<string, object>();
			if (parameters != null)
			{
				foreach (var p in parameters)
				{
					if (p.Name == "Now" || p.Name == "User" || p.Name == "Ip") continue;
					bindings[p.Name ?? string.Empty] = p.GetValue();
				}
			}

			var snapshot = new MatchSnapshot(triggeringEntryId, occurredAt, chain, bindings);

			lock (lastMatchesLock)
			{
				lastMatchesBuffer[lastMatchesCursor] = snapshot;
				lastMatchesCursor = (lastMatchesCursor + 1) % LastMatchesCapacity;
				if (lastMatchesCount < LastMatchesCapacity) lastMatchesCount++;
			}
		}

		// Fired at the end of Execute(...) when the reaction stops gracefully
		// (cancellation, batch end, etc.). Subscribers (e.g. PerformanceTracer)
		// snapshot the counters above to emit a final Span. NOT fired on hard
		// process crash — that case relies on the periodic sampling.
		public event Action<Reaction> OnExecutionStopped;


		internal ActorHandler ActorHandler => actorHandler;

		internal bool IsCued => mode == ReactionMode.Cue;

		internal ReactionMode Mode => mode;

		internal ReactionActivation Activation => activation;

		// Decide whether an activation runs given the node's live role. DirectorOnly
		// only on the director/primary; CastOnly only on the Cast/follower; Company
		// on both.
		private static bool ActivationAllowsRole(ReactionActivation activation, bool isActingAsDirector)
		{
			switch (activation)
			{
				case ReactionActivation.DirectorOnly: return isActingAsDirector;
				case ReactionActivation.CastOnly: return !isActingAsDirector;
				case ReactionActivation.Company: return true;
				default: throw new LanguageException($"Unknown ReactionActivation '{activation}'.");
			}
		}

		internal PatternsGroup Patterns => new PatternsGroup(this);

		// IActorIntrospection (ShowReaction) reads the hydration configuration
		// to format it as a single readable string like "Shared(untilSeek: 'X')".
		// Default is Shared with no untilSeek; the bool tells us if the user
		// explicitly set it, but for the introspection surface we just report
		// the effective values, not whether they were defaulted.
		internal HydrationMode HydrationMode => hydrationMode;
		internal string HydrationUntilSeek => hydrationUntilSeek;

		// IActorIntrospection (ShowReaction) reads the Action plane configuration
		// to render a human-readable "action" string like "Metadata.Elide" or
		// "Program.Emit" or "None". The MetadataKind sub-distinction is exposed
		// so the introspection surface can also note Materialize destinations.
		internal ReactionActionType ActionType => actionType;
		internal MetadataKind MetadataKind => metadataKind;
		internal string MaterializeDestination => materializeDestination;

		internal ReadOnlyCollection<ReactionEngine> ReactionEngines => reactionEngines.AsReadOnly();

		// A free identifier that two Seeks use correlates names of two different scripts. Only
		// a slot of puppet memory is the same storage in both, so every pattern learns which
		// of its free identifiers are shared and binds those only to puppet memory. Recomputed
		// on every OnMatch, since a later Seek can share a name with an earlier one.
		internal void RefreshCrossSeekNames()
		{
			var namesBySeek = new List<HashSet<string>>();
			foreach (ReactionEngine engine in reactionEngines)
			{
				var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					engine.Patterns[i].CollectFreeIdentifierNames(names);
				}
				namesBySeek.Add(names);
			}

			var shared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			for (int i = 0; i < namesBySeek.Count; i++)
			{
				for (int j = i + 1; j < namesBySeek.Count; j++)
				{
					foreach (string name in namesBySeek[i])
					{
						if (namesBySeek[j].Contains(name)) shared.Add(name);
					}
				}
			}

			foreach (ReactionEngine engine in reactionEngines)
			{
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					engine.Patterns[i].SetMemoryOnlyNames(shared);
				}
			}
		}

		// IActorIntrospection (ShowReactions) walks every defined Reaction;
		// a Reaction with no Seek declared yet has an empty reactionEngines
		// list. The introspection surface tolerates partial definitions:
		// report what is there.
		internal IReadOnlyList<ReactionEngine> ReactionEnginesOrEmpty => reactionEngines;

		private DiaryStorage DiaryStorage
		{
			get
			{
				if (reactions.DiaryStorage == null) throw new LanguageException("DiaryStorage is not set. Please set it before using Reactions.");

				return reactions.DiaryStorage;
			}
		}


		public Reaction WithSharedHydration(string untilSeek = null)
		{
			if (this.hydrationModenSet) throw new LanguageException("The hydration strategy cannot be set more than once per Reaction.");
			if (reactionEngines.Count > 0) throw new LanguageException("WithSharedHydration() must be called before the first Seek().");

			this.hydrationMode = HydrationMode.Shared;
			this.hydrationModenSet = true;
			this.hydrationUntilSeek = untilSeek;

			return this;
		}

		private void ValidateUntilSeekExists()
		{
			if (hydrationUntilSeek != null)
			{
				bool found = false;
				foreach (var engine in reactionEngines)
				{
					if (string.Equals(engine.PatternDescription, hydrationUntilSeek, StringComparison.OrdinalIgnoreCase))
					{
						found = true;
						break;
					}
				}

				if (!found)
				{
					throw new LanguageException($"Seek '{hydrationUntilSeek}' specified in WithSharedHydration(untilSeek) or WithIndependentHydration(untilSeek) does not exist in this Reaction's definition.");
				}
			}
		}

		public Reaction WithIndependentHydration(string untilSeek = null)
		{
			if (this.hydrationModenSet) throw new LanguageException("The hydration strategy cannot be set more than once per Reaction.");
			if (reactionEngines.Count > 0) throw new LanguageException("WithIndependentHydration() must be called before the first Seek().");

			this.hydrationMode = HydrationMode.Independent;
			this.hydrationModenSet = true;
			this.hydrationUntilSeek = untilSeek;

			return this;
		}

		// Intent-named aliases for the two hydration strategies. They name the OUTCOME (how
		// concurrent trajectories relate to each other) rather than the traversal mechanism:
		//   Shared()   == WithSharedHydration()      -> trajectories share one hydrated context.
		//   Isolated() == WithIndependentHydration() -> each trajectory gets its own isolated context.
		//
		// TODO (revisit in a future session — NOT now): today the pattern matcher is STATELESS
		// (one SymbolTable across every level), so Shared/Isolated produce the SAME matches and
		// differ only in search strategy + memory (Shared = breadth-first, wide open frontier;
		// Isolated = depth-first, one branch at a time with early pruning). The names above will
		// only earn a *semantic* difference once stateful reactions exist, where each Isolated
		// branch rehydrates its own actor state and cannot contaminate a sibling's. Until then this
		// is effectively a performance knob; a reasonable simplification is to hide it behind a
		// default and re-expose Shared()/Isolated() when isolation becomes observable.
		//
		// Mental model to carry forward (the nested-for): a correlated chain is
		//   for i = 1..N (the anchor that binds $x)
		//     for j = i..N (a LATER seek, same $x)          <- forward inner loop: works today
		// The shape that does NOT exist yet is the backward inner loop
		//   for i = 1..N
		//     for j = 1..i (events BEFORE the anchor)        <- look-behind guard (leading None)
		// which needs a bounded retrospective scan, expressed as a guard on the FIRST seek, e.g.
		//   Seek("SinDescuento").None()[Descuento($x)].Within(2.hours).Before("Compra")
		// (the window anchors to the positive event "Compra" and extends backward; a None can never
		// be a trajectory opener, so it is characterized in place rather than bolted onto a later seek).
		public Reaction Shared(string untilSeek = null) => WithSharedHydration(untilSeek);

		public Reaction Isolated(string untilSeek = null) => WithIndependentHydration(untilSeek);

		internal ForEachSpec ForEachSpec => forEachSpec;

		// Universal quantifier: declares the tuple and the cartesian product of
		// captured collections. Invoked AFTER the Seek that captures the sources
		// (the $vars must be captured so F1b can materialize the product). In
		// F1a it only parses/validates/stores the spec; the materialization and the binding
		// of the tuple variables to the subsequent Seeks arrive in F1b.
		public Reaction ForEach(string spec)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(spec);

			if (this.forEachSpec != null) throw new LanguageException("ForEach() can be declared only once per Reaction.");
			if (reactionEngines.Count == 0) throw new LanguageException("ForEach() must be declared after the Seek that captures the source collections.");

			var parsedSpec = ForEachSpec.Parse(spec);
			ValidateForEachSourcesCaptured(parsedSpec);
			this.forEachSpec = parsedSpec;
			ValidateExceptLastPlacement();

			return this;
		}

		// A ForEach quantifies over the collections captured by a PRIOR Seek: its tuple
		// ranges over '$source' variables that some earlier Seek must bind. If a source
		// names a variable NO prior Seek captures, the quantifier ranges over nothing —
		// there is no collection to iterate — so the definition is malformed. This is
		// resolved here, at definition time (every prior Seek is already declared when
		// ForEach is called), rather than deferred to a match that may never arrive: an
		// unbound source is an authoring error, not a silent empty iteration. Matching is
		// static, so this proves only that the source name is BOUND; whether the bound
		// value is actually a collection (and not a scalar) depends on the runtime value
		// and stays a match-time check (MatchTree.MaterializeObligations). Capture lookup
		// is case-insensitive to match the runtime resolution (Parameters.ContainsParameter).
		private void ValidateForEachSourcesCaptured(ForEachSpec spec)
		{
			ArgumentNullException.ThrowIfNull(spec);

			var captured = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var engine in reactionEngines)
			{
				engine.CollectCaptureNames(captured);
			}

			foreach (string source in spec.SourceVars)
			{
				if (captured.Contains(source)) continue;

				throw new LanguageException(
					$"ForEach references the source collection '${source}', but no prior Seek captures it. " +
					$"A ForEach iterates a collection bound by an earlier Seek — capture it with a '$' pattern, " +
					$"e.g. .Seek(\"...\").OnMatch(\"[_:SomeType].SomeMethod(${source})\") binds '${source}'. " +
					$"With no captured collection there is nothing to iterate over: capture '${source}' in a Seek " +
					$"declared before this ForEach, or remove it from the ForEach.");
			}
		}

		// Resume optimization (step 4): opt-in for the snapshot-based cold-start for the
		// pure-consumer replication topology (no local journal to re-read). Must be called before
		// the first Seek(), like the hydration modifiers.
		public Reaction WithSnapshotResume()
		{
			if (reactionEngines.Count > 0) throw new LanguageException("WithSnapshotResume() must be called before the first Seek().");

			useSnapshotResume = true;
			return this;
		}

		// Resume optimization: the closed-frontier / snapshot only apply to coverage
		// reactions (ForEach) that elide. The rest continue with the per-seek scalar checkpoint.
		private bool IsCoverageElide => forEachSpec != null
			&& actionType == ReactionActionType.Metadata
			&& metadataKind == MetadataKind.Elide;

		// Many().ExceptLast() keeps the per-seek scalar checkpoint: each pass ends by handing
		// every bucket to the store (its superseded members and its key's last), then moves
		// the checkpoint to where the pass got (MatchTree.ElideSupersededMembers). The next
		// pass starts there with no bucket to rebuild: the store, not the Reaction, remembers
		// each key's last.
		private bool IsExceptLastElide => ExceptLastSeek != null
			&& actionType == ReactionActionType.Metadata
			&& metadataKind == MetadataKind.Elide;

		private ReactionEngine ExceptLastSeek => reactionEngines.Find(engine => engine.IsExceptLast);

		private bool UseClosedFrontierResume => IsCoverageElide;

		private static readonly HashSet<string> ReservedSeekNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"Now", "User", "Ip", "EntryId", "null"
		};

		private static void ValidateSeekName(string patternDescription)
		{
			if (ReservedSeekNames.Contains(patternDescription))
				throw new LanguageException($"'{patternDescription}' is a reserved word and cannot be used as a Seek name. Reserved names: {string.Join(", ", ReservedSeekNames)}.");
		}

		// Router support (D1): the forward router encodes the set of Seek levels an ActionId
		// can satisfy as a bitmask in a long, using bits 0..62 (bit 63 stays unused so the
		// mask is never negative). A Reaction therefore admits at most 63 Seeks. This is a
		// safety rail — real trajectories have a handful of Seeks — enforced at definition
		// time so the ceiling can never be exceeded once matching starts.
		private const int MaxSeekCount = 63;

		private void ValidateSeekCeiling()
		{
			if (reactionEngines.Count >= MaxSeekCount)
				throw new LanguageException(
					$"A Reaction may declare at most {MaxSeekCount} Seeks: the forward router encodes the reachable Seek levels of an ActionId as a bitmask, which bounds the trajectory length. This Reaction already has {reactionEngines.Count} Seek(s).");
		}

		public ReactionEngine Seek(string patternDescription)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(patternDescription);
			ValidateSeekName(patternDescription);

			if (!hydrationModenSet) throw new LanguageException("Call WithSharedHydration() or WithIndependentHydration() before the first Seek().");
			if (reactionEngines.Count != 0) throw new LanguageException("Seek() can only be called once per Reaction and must be at the start of the pattern. Use ThenSeek()/ThenFinalSeek() for subsequent steps.");

			var engine = new ReactionEngine(this, patternDescription, isFinalSeek: false);

			this.reactionEngines.Add(engine);

			return engine;
		}

		public ReactionEngine ThenSeek(string patternDescription)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(patternDescription);
			ValidateSeekName(patternDescription);

			if (reactionEngines.Count == 0) throw new LanguageException("ThenSeek() is used to add a subsequent pattern step. At the start of a Reaction you must use Seek() first.");

			if (HasFinalSeek()) throw new LanguageException("Cannot add ThenSeek() after ThenFinalSeek(). ThenFinalSeek() must be the last Seek of the Reaction.");

			ValidateSeekCeiling();

			var engine = new ReactionEngine(this, patternDescription, isFinalSeek: false);

			this.reactionEngines.Add(engine);
			ValidateExceptLastPlacement();

			return engine;
		}

		public ReactionEngine ThenFinalSeek(string patternDescription)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(patternDescription);
			ValidateSeekName(patternDescription);

			if (reactionEngines.Count == 0) throw new LanguageException("ThenFinalSeek() is used to add a subsequent pattern step. At the start of a Reaction you must use Seek() first.");

			if (HasFinalSeek()) throw new LanguageException("Only one ThenFinalSeek() is allowed per Reaction, and it must be the last Seek.");

			ValidateSeekCeiling();

			var engine = new ReactionEngine(this, patternDescription, isFinalSeek: true);

			this.reactionEngines.Add(engine);
			ValidateExceptLastPlacement();

			return engine;
		}

		private bool HasFinalSeek()
		{
			foreach (var engine in reactionEngines)
			{
				if (engine.IsFinalSeek) return true;
			}

			return false;
		}

		private void ValidateFinalSeek()
		{
			if (reactionEngines.Count == 0) return;

			int finalSeekCount = 0;
			int finalSeekIndex = -1;

			for (int i = 0; i < reactionEngines.Count; i++)
			{
				if (reactionEngines[i].IsFinalSeek)
				{
					finalSeekCount++;
					finalSeekIndex = i;
				}
			}

			if (finalSeekCount > 1)
			{
				throw new LanguageException($"Only one ThenFinalSeek() is allowed per Reaction, but {finalSeekCount} were found.");
			}

			if (finalSeekCount == 1 && finalSeekIndex != reactionEngines.Count - 1)
			{
				throw new LanguageException($"ThenFinalSeek() must be the last Seek of the Reaction. It was found at position {finalSeekIndex}, but the last position is {reactionEngines.Count - 1}.");
			}

			System.Diagnostics.Debug.WriteLine($"[Reaction.ValidateFinalSeek] Validation passed: FinalSeekCount={finalSeekCount}, LastSeekIndex={reactionEngines.Count - 1}, IsSingleSeek={reactionEngines.Count == 1}");
		}

		// Exact-family window rule, split by whether the quantifier asserts an ABSENCE and whether a
		// later seek can bound it:
		//   * One() / Exactly(n>=1): the n-th occurrence is a POSITIVE event that closes the count on
		//     arrival — no boundary needed. .Within is OPTIONAL (strict "exactly n, no (n+1)-th").
		//   * None() / Exactly(0): "zero occurrences" is an ABSENCE, only decidable at a closing
		//     boundary. The boundary can be EITHER an explicit .Within OR the SUBSEQUENT seek:
		//       - a NON-FINAL None is bounded by the next seek ("no forbidden event until the next
		//         seek matches") -> .Within is OPTIONAL;
		//       - a FINAL None has no later seek to bound it -> it REQUIRES .Within.
		private void ValidateExactRequiresWithin()
		{
			for (int i = 0; i < reactionEngines.Count; i++)
			{
				var engine = reactionEngines[i];
				bool isFinal = i == reactionEngines.Count - 1;
				if (engine.IsExact && engine.ExactCount.Value == 0 && !engine.HasWithinWindow && isFinal)
				{
					throw new LanguageException(
						$"Seek '{engine.PatternDescription}' uses None()/Exactly(0) as the LAST seek without .Within(...). " +
						"Zero occurrences is an ABSENCE assertion, and this is the final seek, so there is no later seek " +
						"to bound it: in an append-only journal a matching event could still arrive after, and 'none happened' " +
						"is only decidable at a closing boundary. Chain .Within(entries) or .Within(span) to say WHERE the " +
						"absence is judged. (A NON-final None needs no .Within — the next seek is its boundary; and " +
						"One()/Exactly(n>=1) never need it — the n-th occurrence closes the count.)");
				}
			}
		}

		// (c) Quantifiers are mandatory on a multi-seek reaction. An unquantified seek silently opens
		// one trajectory PER MATCH, so a shared close fans out over all of them -> O(N^2); it also
		// hides the author's intent (one? many? exactly n?). Force the choice so the engine can bound
		// and prune. Exemptions: a single-seek reaction (per-event, no trajectory to size) and a
		// ForEach reaction (the ForEach clause already declares the coverage multiplicity).
		private void ValidateQuantifiersPresent()
		{
			if (reactionEngines.Count < 2) return;
			if (forEachSpec != null) return;

			foreach (var engine in reactionEngines)
			{
				if (!engine.IsMany && !engine.IsExact)
				{
					throw new LanguageException(
						$"Seek '{engine.PatternDescription}' declares no multiplicity. In a multi-seek reaction every " +
						"seek must say how many events of its kind form ONE trajectory — otherwise each match silently " +
						"opens its own trajectory (N of them) and every close re-scans them all → O(N²). Declare it: " +
						".One() (one per trajectory), .Many() (collapse several), .Exactly(n), or .None() (the last needs " +
						".Within unless a later seek bounds it).");
				}
			}
		}

		// F3 .Aged: the settling gate governs the FIRING of a complete match, so it belongs to
		// the leg that CLOSES the trajectory — the last Seek. On any earlier leg there is
		// nothing to gate (that leg does not complete the match) and the span would be
		// accepted, persisted and never consulted. Validated here, not inside Aged(...), because
		// the builder cannot know which Seek is the closing one until the chain is complete.
		private void ValidateAgedOnClosingSeek()
		{
			for (int i = 0; i < reactionEngines.Count - 1; i++)
			{
				if (!reactionEngines[i].AgedSpan.HasValue) continue;

				throw new LanguageException(
					$"Seek '{reactionEngines[i].PatternDescription}' declares Aged(...), but it is not the closing seek " +
					$"('{reactionEngines[reactionEngines.Count - 1].PatternDescription}' is). Aged(...) is the settling gate of " +
					"the CLOSING seek: it delays the firing of a COMPLETE match until its closing event lies 'span' behind the " +
					"front of the journal. On an earlier seek there is no match to hold back. Move it to the closing seek, or " +
					"remove it. To express a distance BETWEEN two seeks use Within(...) instead.");
			}
		}

		// F3 .Aged: true when the closing seek declares a settling gate, so a complete match can
		// park instead of firing. Read by the resume plane, which must keep a parked match's
		// anchor reachable across runs (see UseParkedFrontierClamp).
		private bool HasAgedClosingSeek => reactionEngines.Count > 0
			&& reactionEngines[reactionEngines.Count - 1].AgedSpan.HasValue;

		// F3 .Aged, resume plane. A parked match survives a run boundary only if the next run
		// re-reads the events that built it. Coverage already gets that from the closed-frontier
		// (UseClosedFrontierResume). Outside coverage the resume cursor is the per-seek scalar
		// checkpoint, which is written by whichever match FIRES — so a match that fires later in
		// the pass can push the cursor past the anchor of a match still parked, and that parked
		// match is then lost for good. The fix is not to replace that cursor (it is more
		// conservative than the frontier for incomplete trajectories, which the frontier does not
		// track outside coverage) but to CLAMP it: the persisted frontier is (oldest parked
		// anchor - 1) and the scalar cursor may never resume past it. Re-reading more is
		// idempotent — the elision commits by membership — so the clamp is safe in both
		// directions.
		private bool UseParkedFrontierClamp => HasAgedClosingSeek
			&& !IsCoverageElide;

		internal int MaxDepth
		{
			get
			{
				if (this.reactionEngines.Count == 0) throw new LanguageException("MaxDepth is not available until at least one Seek() has been called.");

				// MaxDepth is the number of Seek/ThenSeek calls (i.e. the number of engines).
				// Each engine represents a distinct level that must match a different event.
				return this.reactionEngines.Count;
			}
		}

		private int GetSeekIndexByName(string seekName)
		{
			if (string.IsNullOrWhiteSpace(seekName))
				return -1;

			for (int i = 0; i < reactionEngines.Count; i++)
			{
				if (string.Equals(reactionEngines[i].PatternDescription, seekName, StringComparison.OrdinalIgnoreCase))
				{
					return i;
				}
			}

			return -1;
		}

		public void Execute(ReactionExecutionMode executionMode = ReactionExecutionMode.Batch, System.Threading.CancellationToken cancellationToken = default)
		{
			// ReactionActivation gate: the Reaction only runs if its activation
			// matches the node's live role. DirectorOnly only on the
			// director/primary; CastOnly only on a Cast/follower; Company on
			// both. The role is provided by Choreography (Stage.IsDirector /
			// Performance.!isFollower); a standalone actor defaults to director.
			// This is the single chokepoint (invoked by both Reactions.Execute and the
			// Cued/Continuous path), so a replicated fan-out does not re-fire on the
			// wrong node.
			// Re-entrancy contract (ActorHandler.GuardAgainstNestedPerform): no perform may
			// nest a Reaction. Being the single chokepoint, this one call covers every path an
			// author can reach — Reactions.Execute, its relocated twin, and a direct
			// Reaction.Execute. The legal drivers arrive holding no lock (Cue on its own
			// thread, Job from outside any perform), so only a Reaction driven from inside a
			// perform is refused. It is checked BEFORE the activation gate: the shape is
			// forbidden whatever this node's role is, and a refusal must not depend on whether
			// the Reaction would have run here.
			actorHandler.GuardAgainstNestedReaction(this.Name);

			if (!ActivationAllowsRole(activation, actorHandler.IsActingAsDirector))
				return;

			// NOTE ON REHYDRATION:
			// The current Reactions implementation is "stateless" - pattern matching
			// does not depend on actor state, only on the variable types.
			//
			// BFS (Shared) vs DFS (Independent) differ in:
			// - Search strategy (breadth-first vs depth-first).
			// - Memory usage (many active branches vs one at a time).
			// - Branch pruning (limited vs early).
			//
			// FUTURE TODO: When Reactions that modify actor state are introduced,
			// we will need to:
			// 1. In BFS: a shared rehydration for all nodes.
			// 2. In DFS: an independent rehydration for each branch.
			// 3. Implement a cache of rehydrated states.
			// 4. Add configurable memory limits.

			// Validate that the specified untilSeek exists.
			ValidateUntilSeekExists();

			// Validate ThenFinalSeek (if present, it must be the last Seek).
			ValidateFinalSeek();

			// K.2: an ABSENCE needs a closing boundary, and a FINAL one has no later
			// seek to supply it, so it must name a window (see ValidateExactRequiresWithin).
			ValidateExactRequiresWithin();

			// (c) Quantifiers are mandatory on a multi-seek reaction (see ValidateQuantifiersPresent).
			ValidateQuantifiersPresent();

			// F3 .Aged: the settling gate belongs to the closing seek (see ValidateAgedOnClosingSeek).
			ValidateAgedOnClosingSeek();

			// Many().ExceptLast() needs a single Many Seek and Metadata.Elide() (see ValidateExceptLastPlacement).
			ValidateExceptLastPlacement();
			if (ExceptLastSeek != null && actionType == ReactionActionType.None)
				throw new LanguageException($"Reaction '{name}': Many().ExceptLast() needs its action, .Metadata.Elide().");

			var diaryStorage = DiaryStorage;

			// Step 0: resolve the ReactionId using the Reaction's textual form.
			// A dry match keeps the "never executed" sentinel: it owns no registry
			// row, so nothing below may address the storage by its id.
			if (!isDryMatch)
			{
				string formattedReaction = Write();
				this.reactionId = diaryStorage.GetOrCreateReactionId(formattedReaction);
			}

			// Step 1: compute the maximum depth N across all ReactionEngines.
			var maxDepth = 0;
			foreach (var engine in reactionEngines)
			{
				if (engine.Patterns.Count > maxDepth)
					maxDepth = engine.Patterns.Count;
			}

			if (maxDepth == 0)
				return; // No patterns to match against.

			// Step 2: load the checkpoint for every Seek.
			// Create a CheckpointVector tied to the ReactionEngines (Seeks).
			CheckpointVector checkpointVector = new CheckpointVector(reactionEngines);

			// Load checkpoints from storage.
			// COMMIT 3C: checkpoints that point to elided events do NOT need adjustment;
			// rehydration already filters elided events automatically, and the checkpoint
			// correctly indicates "I have processed up to here" regardless of elision.
			// PHASE 5A-2: load two-phase checkpoint (detected, confirmed).
			// A dry match has no checkpoint row to load: it always replays from genesis.
			Dictionary<int, (long detected, long confirmed)> checkpointTuples = new Dictionary<int, (long, long)>();
			if (!isDryMatch)
			{
				int patternId = 0;
				foreach (var engine in reactionEngines)
				{
					var (detected, confirmed) = diaryStorage.GetReactionCheckpoint(reactionId, patternId);
					checkpointTuples[patternId] = (detected, confirmed);

					// Use Detected to determine where to start rehydrating from.
					if (detected > 0)
					{
						checkpointVector.Set(patternId, detected);
					}
					patternId++;
				}

				// PHASE 5A-2: detect and retry pending actions (detected > confirmed).
				RetryPendingActions(reactionId, checkpointTuples);
			}

			// Validate monotonicity of the loaded checkpoint.
			checkpointVector.ValidateMonotonicity();

			// Get the minimum checkpoint to start rehydration from.
			long afterEntryId = checkpointVector.GetMinimum();

			// Step 3: initialize ReactionAction, the match tree, and the symbol table.
			reactionAction = new ReactionAction();
			reactionAction.ActionType = actionType;
			reactionAction.MetadataKind = metadataKind;
			reactionAction.ElideTargetSeeks = elideTargetSeeks;
			reactionAction.ElideExceptLast = IsExceptLastElide;

			// Resolve the Seek index up to which the rehydration mode applies.
			int untilSeekIndex = GetSeekIndexByName(hydrationUntilSeek);

			// A second Execute over a reaction whose observation is still open replaces it, so
			// the one being left behind is closed first: its frontier is persisted and its tree
			// released here rather than leaked. Only a flow that keeps the observation open past
			// Execute can reach this -- the other one closed on its own way out.
			if (observationOpen) CloseObservation();

			// MatchTree persists nothing for reactionId 0 (its "no persistent identity"
			// value), which is what a dry match must hand it: the Reaction keeps its own
			// long.MinValue sentinel for the introspection surface.
			long matchTreeReactionId = isDryMatch ? 0 : reactionId;
			matchTree = new MatchTree(ActorHandler, reactionAction, hydrationMode, untilSeekIndex, checkpointVector, diaryStorage, matchTreeReactionId, forEachSpec: forEachSpec);
			matchTree.ConsumesFaultedMatch = ContinuesPastFaultedEntry;
			symbolTable = new SymbolTable();
			cachedPrograms = new Dictionary<int, CachedActionProgram>();
			actionShapes = new Dictionary<int, ActionShape>();
			actionIdSeekMask = new Dictionary<int, long>();

			// Resume optimization (checkpoint redesign, steps 2-4 — notes/reactions-checkpoint-policy.md).
			// For coverage the resume is NOT from genesis: it is governed by the closed-frontier (local
			// re-read) or a snapshot (pure-consumer). It is decided here, with the matchTree already created, because
			// the restore injects the open-match nodes BEFORE rehydration.
			if (UseClosedFrontierResume && reactionId > 0)
			{
				var (highWater, closedFrontier) = diaryStorage.GetReactionFrontier(reactionId);

				bool restoredFromSnapshot = false;
				if (useSnapshotResume)
				{
					var snapshots = CoverageSnapshotCodec.Decode(diaryStorage.GetReactionMatchSnapshot(reactionId));
					if (snapshots.Count > 0)
					{
						matchTree.RestoreOpenCoverageMatches(snapshots, reactionEngines);
						restoredFromSnapshot = true;
					}
				}

				// Pure-consumer with restored snapshot: the transport does not rewind -> resume
				// at the frontier, without re-reading. In any other case (local Job/Cue, or empty snapshot) the
				// window [closed, high-water] is re-read; closedFrontier=0 on the first Execute => genesis.
				afterEntryId = restoredFromSnapshot ? highWater : closedFrontier;
			}
			else if (UseParkedFrontierClamp && reactionId > 0)
			{
				// F3 .Aged outside coverage: clamp the scalar resume cursor so it never starts past
				// the anchor of a match left parked by the previous run (see UseParkedFrontierClamp).
				// highWater == 0 means no run has ever persisted a frontier, so there is nothing to
				// clamp against and the scalar cursor stands on its own.
				var (highWater, parkedFrontier) = diaryStorage.GetReactionFrontier(reactionId);
				if (highWater > 0 && parkedFrontier < afterEntryId)
				{
					afterEntryId = parkedFrontier;
				}
			}

			// PHASE 5: register a Temporal instance as the global 'time' in the table.
			// Lets Where expressions use time.Days(14), time.Hours(3), etc. to obtain a TimeSpan.
			// A single shared instance per Reaction.Execute (Temporal is stateless).
			symbolTable.SetVariable("time", new Temporal(), typeof(Temporal));

			// Seed the reaction's fresh symbol table with the actor's GLOBAL TYPES. An
			// observed action body may reference actor globals (e.g. a receiver chain like
			// company.Sales.CurrentStore.Sale(...)). Those globals live in the actor's own
			// symbol table (built as the actor executed). This reaction table is otherwise
			// populated only from the events THIS reaction replays; if it resumes from a
			// checkpoint past the events that created a global, the global is unknown here,
			// its type falls back to Object, and SolveActionReferences -> ValidateStatically
			// fails to resolve the body — swallowed — so the action's @parameters never bind
			// and the match is lost (the "resolves on rehydration-from-genesis but not on a
			// mid-journal resume" asymmetry). Seeding TYPES (not values — matching is static)
			// makes resolution independent of the resume point. Events replayed during
			// catch-up still refine these entries (SetVariable with a concrete value).
			foreach (var globalSymbol in actorHandler.SymbolTable.EnumerateGlobalSymbols())
			{
				if (globalSymbol != null && globalSymbol.type != null && !symbolTable.HasVariable(globalSymbol.name))
				{
					symbolTable.SetVariable(globalSymbol.name, null, globalSymbol.type);
				}
			}

			// Per-Reaction Parser pool. Created AFTER symbolTable so the pool's
			// constructor binds to the SymbolTable that holds 'time' and the
			// other Reaction-local globals. actorHandler.ParsersPool cannot be
			// reused here because it is bound to a different SymbolTable.
			ParsersPool = new ActorHandler.ConcurrentParsersPool(actorHandler.Libraries, symbolTable);

			// PHASE 3: statically validate every engine's Where expression at startup.
			// Phase 4.5 Playbill refactor: the valid symbols in Where are @Now and @EntryId
			// (Ip/User are no longer injected). The lexer treats '@' as whitespace and
			// discards it, so '@Now' parses to 'Now' and matches the Now parameter
			// pre-populated by the pool; EntryId is injected per-event.
			CompileWhereExpressions();

			// Reset optimization metrics.
			cacheAccessTick = 0;
			cacheHits = 0;
			cacheMisses = 0;
			parametersRegistered = 0;
			parameterRegistrationTime.Reset();

			// Reset diagnostic metrics (Commit G).
			actionEventsProcessed = 0;
			actionIdNotFoundErrors = 0;
			argumentsDeserializationErrors = 0;
			parseErrors = 0;
			lastResolutionErrorMessage = null;
			lastResolutionErrorActionId = 0;

			// Reset Phase A counters so each Execute() starts from zero.
			// Equivalent in scope to ResetCounters() but happens automatically
			// at the natural entry point. Tests that snapshot before/after a
			// single Execute() see MatchCount and SeekEntered/Matched as deltas.
			ResetCounters();

			// Create ActorReactions wrapper to encapsulate execution logic.
			actorReactions = new ActorReactions(actorHandler, this);
			actorReactions.ResetReplayState();
			actorReactions.SetExecutionMode(executionMode);

			// In CONTINUOUS mode, register a shutdown handler tied to the CancellationToken.
			if (executionMode == ReactionExecutionMode.Continuous)
			{
				cancellationToken.Register(() =>
				{
					System.Diagnostics.Debug.WriteLine($"[Reaction] CancellationToken triggered for '{Name}'. Requesting shutdown...");
					actorReactions.RequestShutdown();
				});
			}

			// Step 4A: in Cue mode, subscribe to the journal BEFORE the batch to capture
			// concurrent events.
			//
			// The subscription is where the two flows part, and it is the WHOLE parting: the
			// threaded one hands the record to a queue that a loop of its own drains, and the
			// one-thread one drains it right there. Nothing in the command path changes,
			// because the point this callback runs at is already what the other flow was
			// asking a thread for: after the commit, outside the write lock, in journal order.
			bool inlineCue = mode == ReactionMode.Cue && ReducesCueInline;
			if (mode == ReactionMode.Cue && !cueSubscriptionRegistered)
			{
				cueSubscriptionRegistered = true;
				actorHandler.AddRecordWrittenCallback((entryId, record) =>
				{
					ActorReactions running = actorReactions;
					if (running == null) return;

					running.EnqueuePushEvent(entryId, record);
					if (inlineCue) running.PumpInline(pushEventDataPool, InlineCueBudget);
				});
			}

			// Steps 4B-6: DiaryStorage produces events one by one (batch catch-up).
			diaryStorage.RehydrateFromEvent(actorReactions, afterEntryId);

			// Step 6B: in Cue mode, enter the push loop (filters out events already processed
			// in the batch). The one-thread flow has no loop to enter: it has already armed
			// the subscription above and caught up, so Execute RETURNS and the next commit
			// carries the reaction forward.
			if (mode == ReactionMode.Cue && !inlineCue && !cancellationToken.IsCancellationRequested)
			{
				System.Diagnostics.Debug.WriteLine($"[Reaction] '{Name}' entering push mode after catch-up (lastProcessed={lastProcessedEntryId})");
				actorReactions.RunPushLoop(pushEventDataPool);
			}

			// The observation of a flow that has no loop stays OPEN when Execute returns: the
			// commits that follow are what carry it, and they need the match tree the close
			// below would clear. Everything the close does -- the frontier, the metrics, the
			// clear -- then happens at shutdown instead, which is the same moment the threaded
			// flow reaches when its loop finally exits.
			if (inlineCue)
			{
				observationOpen = true;
				return;
			}

			CloseObservation();
		}

		// What ends an observation: persist where it got to, report, and release. Extracted
		// from the tail of Execute so that the two flows can END it at different moments
		// without either of them owning a copy of the steps. Reached from Execute for a flow
		// that runs its own loop, and from RequestShutdown for one that does not.
		private void CloseObservation()
		{
			observationOpen = false;
			DiaryStorage diaryStorage = DiaryStorage;

			// Step 7: log optimization and diagnostic metrics.
			System.Diagnostics.Debug.WriteLine($"");
			System.Diagnostics.Debug.WriteLine($"=== Cache Performance Metrics ===");
			System.Diagnostics.Debug.WriteLine($"  Cache hits:              {cacheHits}");
			System.Diagnostics.Debug.WriteLine($"  Cache misses:            {cacheMisses}");
			System.Diagnostics.Debug.WriteLine($"  Hit ratio:               {(cacheHits + cacheMisses > 0 ? (cacheHits * 100.0 / (cacheHits + cacheMisses)).ToString("F2") : "N/A")}%");
			System.Diagnostics.Debug.WriteLine($"  Final cache size:        {cachedPrograms.Count}/{MAX_CACHE_SIZE}");
			System.Diagnostics.Debug.WriteLine($"  Parameters registered:   {parametersRegistered}");
			System.Diagnostics.Debug.WriteLine($"  Registration time:       {parameterRegistrationTime.ElapsedMilliseconds}ms");
			System.Diagnostics.Debug.WriteLine($"==================================");
			System.Diagnostics.Debug.WriteLine($"");
			System.Diagnostics.Debug.WriteLine($"=== Diagnostic Metrics (Commit G) ===");
			System.Diagnostics.Debug.WriteLine($"  ActionEvents processed:  {actionEventsProcessed}");
			System.Diagnostics.Debug.WriteLine($"  ActionId not found:      {actionIdNotFoundErrors}");
			System.Diagnostics.Debug.WriteLine($"  Arguments deser errors:  {argumentsDeserializationErrors}");
			System.Diagnostics.Debug.WriteLine($"  Parse errors:            {parseErrors}");
			System.Diagnostics.Debug.WriteLine($"======================================");
			System.Diagnostics.Debug.WriteLine($"");

			// Resume optimization (checkpoint redesign, steps 2-4). Persist the two global
			// cursors BEFORE clearing the matchTree (the closed-frontier is computed from its open
			// roots). Coverage only.
			if (UseClosedFrontierResume && reactionId > 0)
			{
				var (prevHighWater, prevClosedFrontier) = diaryStorage.GetReactionFrontier(reactionId);

				// high-water = max entryId scanned (monotonic across Executes). lastProcessedEntryId
				// is long.MinValue if no event was replayed; it is clamped to >= 0.
				long scanned = lastProcessedEntryId > 0 ? lastProcessedEntryId : 0;
				long highWater = Math.Max(prevHighWater, scanned);

				// closed-frontier = (oldest open anchor)-1, or high-water if everything closed. Monotonic
				// clamp: it never moves backward (re-reading too much is correct/idempotent, but moving
				// the persisted frontier backward would only waste work in the next Execute).
				long closedFrontier = matchTree.ComputeClosedFrontier(highWater);
				if (closedFrontier < prevClosedFrontier) closedFrontier = prevClosedFrontier;

				diaryStorage.SaveReactionFrontier(reactionId, highWater, closedFrontier);

				// Step 4: snapshot of open matches for the pure-consumer cold-start.
				if (useSnapshotResume)
				{
					var openMatches = matchTree.SnapshotOpenCoverageMatches();
					diaryStorage.SaveReactionMatchSnapshot(reactionId, CoverageSnapshotCodec.Encode(openMatches));
				}
			}
			else if (UseParkedFrontierClamp && reactionId > 0)
			{
				// F3 .Aged outside coverage: persist (oldest parked anchor - 1) as the ceiling the
				// scalar resume cursor may not cross. NO monotonic clamp here — unlike the coverage
				// frontier this value is not itself the cursor but a bound on one, and a later run
				// that parks an OLDER anchor must be able to lower it. Over-lowering only re-reads.
				var (prevHighWater, _) = diaryStorage.GetReactionFrontier(reactionId);
				long scanned = lastProcessedEntryId > 0 ? lastProcessedEntryId : 0;
				long highWater = Math.Max(prevHighWater, scanned);

				diaryStorage.SaveReactionFrontier(reactionId, highWater, matchTree.ComputeClosedFrontier(highWater));
			}

			// Step 9: clean up resources (incomplete nodes, pools, etc.).
			matchTree.Clear();
			ClearProgramCache();

			// Notify observability subscribers (e.g. PerformanceTracer) of graceful stop.
			// They snapshot ActionEventsProcessed/CacheHits/etc. to emit a final Span.
			// Wrapped to ensure a misbehaving subscriber does not poison shutdown.
			try { OnExecutionStopped?.Invoke(this); }
			catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"[Reaction] OnExecutionStopped subscriber threw: {ex}"); }
		}

		public Reaction SetActive(bool active)
		{
			this.isActive = active;
			return this;
		}

		public Reaction SetExpirationDate(DateTime expirationDate)
		{
			this.expirationDate = expirationDate;
			return this;
		}

		internal bool IsActive => isActive;

		internal bool IsExpired
		{
			get
			{
				if (expirationDate == DateTime.MinValue) return false;
				return DateTime.UtcNow > expirationDate;
			}
		}

		// The three planes a Reaction's Action can address. The plane
		// describes what the verb touches (the system surface). Each is
		// exposed as a property — ontology, not a builder configuration
		// step like WithSharedHydration().
		//
		// Program   — `.Program.Emit(script[, when: check])` — read-only
		//             execution against the actor's libraries.
		// Causation — `.Causation.Continue(script)` — extend the program
		//             flow into another actor (`tell` only legal here).
		// Metadata  — `.Metadata.Elide()` / `.Metadata.Materialize(dest)` —
		//             journal-level bookkeeping. Elide marks observed
		//             entries as elidible (consumed by Distill).
		//             Materialize declares the entry materializes to the
		//             given destination — a delivery worker external to
		//             the actor consumes the resulting (DiaryId, ReactionId,
		//             Destination) rows (Paper 5 claim 4).
		//
		// .Distill() is NOT exposed here on purpose — Distill is
		// O(journal entero) and only runs operationally via
		// performance.Distill(), never declaratively from a Reaction.
		public ProgramPlane Program => new ProgramPlane(this);
		public CausationPlane Causation => new CausationPlane(this);
		public MetadataPlane Metadata => new MetadataPlane(this);

		// Outbox — `.Outbox.Emit(destination, payload)` — journal-outbox emit. A
		// write-mode emit: records the outgoing message atomically with the cursor
		// (see OutboxPlane / notes/reactions-outbox-emit.md). New plane, not a
		// MetadataKind: it carries an outgoing payload, not journal bookkeeping.
		public OutboxPlane Outbox => new OutboxPlane(this);

		// Sub-distinction inside the Metadata plane: which journal-level
		// bookkeeping verb the developer chose. Set together with
		// actionType = Metadata via SetMetadataAction.
		private MetadataKind metadataKind = MetadataKind.None;

		// Destination set by .Metadata.Materialize(destination). Read in
		// ExecuteAction to build the
		// (DiaryId, ReactionId, Destination) row consumed by the external
		// delivery worker. Null when metadataKind != Materialize.
		private string materializeDestination;

		// F4 Elide(seek:/seeks:): Seeks whose entryIds are elided. null = full chain.
		private string[] elideTargetSeeks;

		// Outbox plane (.Outbox.Emit). Destination + payload template recorded into
		// the diary's outbox table when a match completes. Both null when the
		// action is not an Outbox emit.
		private string outboxDestination;
		private string outboxPayloadTemplate;

		// Ephemeral push destination OF THIS REACTION (Paper 9 / OutputTarget). Null =
		// use the actor's default sink (ActorHandler.OutputTarget) — today's behavior.
		//
		// Why per-reaction and not only per-actor: a Performance wrapper built with the
		// N-projection ctor SHARES the actor, the hook and therefore the handler, so two
		// wrappers cannot hold two default sinks — the second assignment silently replaced
		// the first. But the thing that has to be routed is the PROJECTION, and a
		// projection IS a Reaction (its name is already the discriminator carried on every
		// PushDocument). So the sink belongs here, and the wrapper is just who declares it.
		private IOutputSink outputSink;
		private IOutputFormatter outputSinkFormatter;

		// Set by the declaring scope (Choreography's PerformanceV2.Reactions facade) so a
		// reaction declared through a projection wrapper pushes to THAT wrapper's sink.
		// Reactions declared directly on actor.Reactions keep both null and fall back to
		// the actor's default sink.
		internal void SetOutputTarget(IOutputSink sink, IOutputFormatter format)
		{
			this.outputSink = sink;
			this.outputSinkFormatter = sink == null ? null : (format ?? new ToonFormatter());
		}

		// Plane terminator helpers — invoked by the Plane types when the
		// developer calls `.Program.Emit(...)` / `.Causation.Continue(...)`
		// / `.Metadata.Elide()` / `.Metadata.Materialize(dest)`. Build-time
		// guard: each Reaction has at most one Action — calling a second
		// plane verb throws.

		internal void SetProgramAction(string script, string when)
		{
			EnsureNoActionConfigured();
			EnsureNoTellInProgramPlane(script);
			this.scriptForCmd = script;
			this.scriptForChk = when;  // null when no `when:` was supplied
			this.actionType = ReactionActionType.Program;
			ValidateExceptLastPlacement();
		}

		// Build-time guard for the Program plane. `.Program.Emit(...)` runs read-only
		// against the actor's libraries: it journals no entry and dispatches no
		// envelope, so a cross-actor `tell` placed here would never reach a hearer.
		// A `tell` is the leaf verb of the Causation plane. Reject it at definition
		// time with an actionable message instead of letting the read-only executor
		// fail later with the generic "'tell' is not valid in PerformQuery" — the
		// author must move the statement to `.Causation.Continue(...)`.
		private void EnsureNoTellInProgramPlane(string script)
		{
			if (Lexer.SourceContainsToken(script, TokenType.tell))
			{
				throw new LanguageException(
					$"Reaction '{name}': a 'tell' cannot live in the Program plane. "
					+ ".Program.Emit(...) runs read-only against the actor's libraries (it journals no entry "
					+ "and dispatches no envelope), so a cross-actor 'tell' placed there is never delivered. "
					+ "Cross-actor causation is the Causation plane: move it to .Causation.Continue(\"tell ...\").");
			}
		}

		internal void SetCausationAction(string script)
		{
			SetCausationAction(script, null);
		}

		internal void SetCausationAction(string script, string check)
		{
			EnsureNoActionConfigured();
			EnsureCausationBodyParses(script);
			this.scriptForCmd = script;
			this.causationCheck = check;  // null when no check: was supplied
			this.actionType = ReactionActionType.Causation;
		}

		// Build-time guard for the Causation plane, mirroring EnsureNoTellInProgramPlane:
		// reject a malformed .Causation.Continue(...) body at DEFINITION time with an
		// actionable message that names the reaction, instead of storing it verbatim and
		// letting it fail much later — deep inside a live push match, where the parser
		// error surfaces without any reaction context and (worse) is swallowed by the
		// push-loop resilience, so the tell silently never fires. This is a purely
		// SYNTACTIC check (Parse only; reference resolution stays at match time against
		// the event's captures/parameters), so it cannot false-positive on an identifier
		// that only becomes bound at runtime.
		private void EnsureCausationBodyParses(string script)
		{
			if (actorHandler == null || string.IsNullOrWhiteSpace(script)) return;

			Parser parser = actorHandler.ParsersPool.Rent();
			try
			{
				parser.SetSource(script);
				parser.Parse(isQuery: false, isCheck: false);
			}
			catch (LanguageException ex)
			{
				throw new LanguageException(
					$"Reaction '{name}': the .Causation.Continue(...) body could not be parsed. "
					+ $"Fix the script (a 'tell' reads: tell <Message> [with <v1, v2, ...>] to <Addressee>[('<id>')] [once <expr>];). "
					+ $"Parser said: {ex.Message}");
			}
			finally
			{
				actorHandler.ParsersPool.Return(parser);
			}
		}

		internal void SetMetadataAction(MetadataKind kind, string destination, string[] elideSeeks = null)
		{
			EnsureNoActionConfigured();
			this.actionType = ReactionActionType.Metadata;
			this.metadataKind = kind;
			this.materializeDestination = destination;

			// F4: validate that each target Seek of Elide(seek:/seeks:) exists. Elide is the
			// terminator (after all the ThenSeek), so reactionEngines is already complete.
			if (elideSeeks != null)
			{
				foreach (string seekName in elideSeeks)
				{
					bool found = false;
					foreach (var engine in reactionEngines)
					{
						if (string.Equals(engine.PatternDescription, seekName, StringComparison.OrdinalIgnoreCase))
						{
							found = true;
							break;
						}
					}
					if (!found)
						throw new LanguageException($"Elide(seek/seeks): the Seek '{seekName}' does not exist in this Reaction. Seeks: {string.Join(", ", reactionEngines.ConvertAll(e => e.PatternDescription))}.");
				}
			}
			this.elideTargetSeeks = elideSeeks;
			ValidateExceptLastPlacement();
		}

		// Many().ExceptLast() makes a bucket's members every entry but its latest one, which
		// stays as the key's last, and that is a fact about the entry and its key alone only
		// when the bucket is the whole trajectory: one Seek, Many, with no count to reach and
		// no ForEach. Its action is Metadata.Elide(): "all but the latest" is what makes the
		// members superseded, and the elision is what acts on that. Checked by every builder
		// step that could break it, and again at Execute.
		internal void ValidateExceptLastPlacement()
		{
			ReactionEngine seek = ExceptLastSeek;
			if (seek == null) return;

			string target = seek.PatternDescription;
			const string why = "ExceptLast() makes the members of a bucket the entries a later entry of the same key superseded, and "
				+ "superseded is a property of the entry and its key alone only when the Many Seek is the whole trajectory. ";

			if (reactionEngines.Count != 1)
				throw new LanguageException(
					$"Reaction '{name}': Seek(\"{target}\").Many().ExceptLast() needs a single-Seek Reaction, and this one has {reactionEngines.Count} Seeks. " + why +
					"Inside a multi-Seek trajectory a member's bucket hangs from the earlier legs, which close, leave their windows and resume " +
					"from per-Seek checkpoints, so the latest member of a trajectory is not a stable fact about the journal. Put the correlation " +
					"in the single Seek's pattern (its '$' variables are the key), or use Elide(seek) on a complete match.");
			if (seek.AtLeastCount.HasValue)
				throw new LanguageException(
					$"Reaction '{name}': Seek(\"{target}\").Many().ExceptLast() does not take AtLeast(n). Every member but the latest is " +
					"superseded whatever the count, so there is no threshold to wait for.");
			if (forEachSpec != null)
				throw new LanguageException(
					$"Reaction '{name}': Seek(\"{target}\").Many().ExceptLast() does not combine with ForEach: a coverage trajectory closes " +
					"when its obligations are discharged, which is a complete match, not a supersession.");
			if (actionType != ReactionActionType.None
				&& (actionType != ReactionActionType.Metadata || metadataKind != MetadataKind.Elide))
				throw new LanguageException(
					$"Reaction '{name}': Seek(\"{target}\").Many().ExceptLast() takes .Metadata.Elide() as its action. Its members are the " +
					"entries a later one of their key superseded, and eliding them is the action that means something for them.");
		}

		// The end of a pass: a Job's read, a Cue's catch-up, a drain of the Cue's queue. The
		// passes of an ExceptLast elision are where it marks (MatchTree.ElideSupersededMembers);
		// nothing else acts here. Runs on the thread that feeds the Reaction its entries.
		internal void EndPass()
		{
			if (!IsExceptLastElide) return;
			matchTree?.ElideSupersededMembers(lastProcessedEntryId);
		}

		// A superseded-members mark that did not happen. Reported like a faulted entry of an
		// eliding Job: the pass continues, and the members are either left for the next pass
		// (retried) or left in the journal as they are.
		internal void ReportSupersededElisionFault(long survivor, long[] superseded, Exception cause, bool retried)
		{
			ArgumentNullException.ThrowIfNull(superseded);
			ArgumentNullException.ThrowIfNull(cause);

			string consequence = retried
				? "they stay in the bucket, the next pass marks them again, and the resume cursor waits for it"
				: "they are left in the journal as they are (not elided), and not offered again";
			ReportFault(
				$"[Reaction '{Name}'] could not elide {superseded.Length} entries superseded by EntryId={survivor}: " +
				$"{cause.GetType().Name}: {cause.Message}. {consequence}.", cause);
		}

		internal void SetOutboxAction(string destination, string payload)
		{
			EnsureNoActionConfigured();
			this.actionType = ReactionActionType.Outbox;
			this.outboxDestination = destination;
			this.outboxPayloadTemplate = payload;
			ValidateExceptLastPlacement();
		}

		private void EnsureNoActionConfigured()
		{
			if (actionType != ReactionActionType.None)
			{
				throw new LanguageException($"Reaction '{name}' already has an Action plane configured ({actionType}). Each Reaction has exactly one Action; remove the redundant plane verb.");
			}
		}

		internal bool IsOutboxEmit => actionType == ReactionActionType.Outbox;
		internal string OutboxDestination => outboxDestination;

		// Render the recorded payload: substitute `@name` tokens in the template
		// with the matched parameter values. Deterministic — a fixed match yields a
		// fixed payload. Unknown tokens are left as-is (the recorded data stays
		// inspectable); well-known non-domain params (Now/Ip/User) are not used.
		internal string RenderOutboxPayload(Parameters matched)
		{
			if (string.IsNullOrEmpty(outboxPayloadTemplate) || matched == null)
				return outboxPayloadTemplate ?? string.Empty;

			string rendered = bodyOutboxPayloadTemplate ?? outboxPayloadTemplate;
			foreach (var p in matched)
			{
				if (p.Name == "Now" || p.Name == "Ip" || p.Name == "User") continue;
				object value = p.GetValue();
				rendered = rendered.Replace("@" + p.Name, value?.ToString() ?? string.Empty);
			}
			return rendered;
		}

		public Reaction WithParameters(Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(configure);
			_configureParameters = configure;
			return this;
		}

		internal void ExecuteAction(Parameters matchedParameters, long triggeringEntryId, DateTime occurredAt)
		{
			switch (actionType)
			{
				case ReactionActionType.Program:
					ExecuteProgram(matchedParameters, triggeringEntryId, occurredAt);
					break;

				case ReactionActionType.Causation:
					ExecuteCausation(matchedParameters, triggeringEntryId);
					break;

				case ReactionActionType.Metadata:
					ExecuteMetadata();
					break;

				case ReactionActionType.Outbox:
					// No-op here on purpose: the recording (outbox row insert) is
					// committed atomically with the cursor in MatchTree's outbox
					// branch BEFORE this runs. There is no separate external effect
					// in the reaction path — the relay (actor.Outbox) delivers.
					break;

				case ReactionActionType.None:
					// No action configured.
					break;
			}
		}

		// Program plane runtime: run script (and optional check) read-only
		// against the actor's libraries. No journal entry, no envelope.
		// The optional `when:` check is folded in here (replaces the old
		// EmitWithCheck branch): if scriptForChk is set, PerformChk runs
		// first and the script is only run when the check returns OK.
		private void ExecuteProgram(Parameters matchedParameters, long triggeringEntryId, DateTime occurredAt)
		{
			Parameters parameters = actorHandler.ParametersPool.Rent();
			try
			{
				if (matchedParameters != null)
				{
					foreach (var param in matchedParameters)
					{
						parameters[param.Name, param.ParameterType] = param.GetValue();
					}
				}

				_configureParameters?.Invoke(parameters);

				// Optional `when:` guard. If configured, run the check first; only run
				// the script if the check did not CONDITION it, i.e. emitted no blocking
				// EWI (Error/Warning). An advisory Information message does not skip the emit.
				if (!string.IsNullOrEmpty(this.scriptForChk))
				{
					actorHandler.PerformChk(ScriptForChkToRun, parameters, out bool checkBlocked);
					if (checkBlocked)
					{
						return; // check conditioned the emit (Error/Warning) → skip it
					}
				}

				// Effective push destination: this reaction's own sink when the declaring
				// scope installed one (a projection wrapper), otherwise the actor's default.
				// Resolved BEFORE the emit because PerformEmit only captures the projection
				// document when there is somewhere to push it.
				IOutputSink sink = this.outputSink ?? actorHandler.OutputTarget;
				IOutputFormatter sinkFormat = this.outputSink != null
					? this.outputSinkFormatter
					: actorHandler.OutputTargetFormatter;

				string emitted = actorHandler.PerformEmit(ScriptForCmdToRun, parameters, sink, sinkFormat);

				// Push channel (Paper 9 / OutputTarget): if a sink is configured and
				// the projection is non-empty, deliver it. This is the EPHEMERAL
				// channel. The Reaction owns the metadata the transport needs and
				// PerformEmit cannot: the two clocks of the triggering event
				// (EntryId = logical, OccurredAt = wall) for delivery-IVM
				// (dedup/resync/staleness), and the match bindings (e.g.
				// empleado='juan') from which the transport composes its routing/group
				// keys. The sink receives the immutable document only — never the
				// pooled Output buffer. PerformEmit already released the read lock, so
				// this hand-off does not stall other readers.
				if (sink != null && !string.IsNullOrEmpty(emitted))
				{
					var push = new PushDocument(emitted, this.name, triggeringEntryId, occurredAt, SnapshotBindings(matchedParameters));
					sink.Push(in push);
				}

				var cb = LabInstrumentation.OnReactionEmit;
				if (cb != null) cb(triggeringEntryId, this.scriptForCmd, HashParameters8(matchedParameters));
			}
			finally
			{
				actorHandler.ParametersPool.Return(parameters);
				_configureParameters = null;
			}
		}

		// Snapshot the match captures into an immutable name→value map for the
		// PushDocument. Mirrors RecordCompleteMatch's filter (exclude the
		// well-known non-domain parameters Now/Ip/User) so the bindings reflect
		// domain captures only — the dimensions a transport would route by.
		private static IReadOnlyDictionary<string, object> SnapshotBindings(Parameters matchedParameters)
		{
			var bindings = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
			if (matchedParameters != null)
			{
				foreach (var p in matchedParameters)
				{
					if (p.Name == "Now" || p.Name == "Ip" || p.Name == "User") continue;
					bindings[p.Name ?? string.Empty] = p.GetValue();
				}
			}
			return bindings;
		}

		// Causation plane runtime: lift InReactionAction so the script's
		// `tell` statement is permitted, then run the body through
		// PerformCmd. The body journals as a regular script entry (with
		// the rendered `tell ...` sentence); the envelope is dispatched
		// and the ack handler journaled by PerformCmd's normal pipeline.
		// The flag is restored on exit so subsequent reads or commands
		// are once again subject to the tell-only-in-reaction-action
		// invariant.
		//
		// Follower mode: the single-writer invariant of the canonical journal
		// prevents a follower from writing to the actor's shared journal.
		// Stage 2: PerformCmd still runs the same — TellStatement.Execute
		// builds the envelope and enqueues it into SymbolTable.PendingTells,
		// and ActorHandler.SuppressReactionJournaling gates the writeNewEntry
		// inside ExecuteCommandWithWriteLock so the sentence does NOT
		// touch the journal. The post-lock drain dispatches the envelope over
		// the Transport just as on the primary; the cross-actor side effect
		// is preserved and the footprint in the follower's journal disappears.
		private void ExecuteCausation(Parameters matchedParameters, long triggeringEntryId)
		{
			Parameters parameters = actorHandler.ParametersPool.Rent();
			try
			{
				if (matchedParameters != null)
				{
					foreach (var param in matchedParameters)
					{
						parameters[param.Name, param.ParameterType] = param.GetValue();
					}
				}

				_configureParameters?.Invoke(parameters);

				actorHandler.EnterReactionActionScope();
				try
				{
					// The check (if any) is NOT evaluated here: it is baked into the
					// TellEnvelope.Check that TellStatement.Execute builds during
					// this PerformCmd, so the RECEIVER runs it as
					// CheckThenCommand. It is always cleared after the body.
					actorHandler.CausationTellCheck = this.causationCheck;
					// Stamp the causal provenance of this Reaction onto any tell its body
					// emits: the triggering entry id (per-hop-local causal identity) and
					// the Reaction's name. Cleared in the finally alongside the check.
					actorHandler.CausationTellCausalEventId = triggeringEntryId.ToString(System.Globalization.CultureInfo.InvariantCulture);
					actorHandler.CausationTellReactionName = this.name;
					try
					{
						actorHandler.PerformCmd(ScriptForCmdToRun, parameters);
					}
					catch (LanguageException ex)
					{
						// Contextualize a resolution/execution failure of the Causation body.
						// The bare cause (e.g. "Variable 'accountNumber' has not been defined"
						// from Id.Execute) gives no hint that it came from a Reaction's Causation
						// body nor which reaction — and on the live push it is swallowed, so the
						// tell silently never fires. Naming the reaction + the likely cause turns
						// the swallowed mystery into an actionable diagnostic. Re-thrown (not
						// eaten) so the checkpoint stays unconfirmed and the match is retried.
						throw new LanguageException(
							$"Reaction '{name}': the .Causation.Continue(...) body failed to execute — {ex.Message} "
							+ $"An identifier in a Causation body resolves to a match capture declared in an OnMatch "
							+ $"pattern (e.g. $accountNumber, read as @accountNumber), to an argument of the closing "
							+ $"Seek's entry read as @name, to an argument of an earlier Seek's entry read as "
							+ $"SeekName.@name, or to an already-defined actor variable; a name that is none of these "
							+ $"resolves as an undefined actor variable. {DescribeClosingEntryArguments()}");
					}
					finally
					{
						actorHandler.CausationTellCheck = null;
						actorHandler.CausationTellCausalEventId = null;
						actorHandler.CausationTellReactionName = null;
					}
				}
				finally
				{
					actorHandler.ExitReactionActionScope();
				}

				var cb = LabInstrumentation.OnReactionTell;
				if (cb != null) cb(triggeringEntryId, this.scriptForCmd, HashParameters8(matchedParameters));
			}
			finally
			{
				actorHandler.ParametersPool.Return(parameters);
				_configureParameters = null;
			}
		}

		// An elision never splits an attention commitment (ActorHandler.
		// RequireElisionKeepsCommitmentsWhole). The refused batch is dropped, so it marks
		// nothing now and cannot be flushed later.
		private void RequireElisionKeepsCommitmentsWhole(DiaryStorage diaryStorage, long[] eventIds)
		{
			try
			{
				actorHandler.RequireElisionKeepsCommitmentsWhole(eventIds, diaryStorage.EventElisionStorage);
			}
			catch (LanguageException)
			{
				reactionAction.EventIdsToSkip.Clear();
				throw;
			}
		}

		// Metadata plane runtime: journal-level bookkeeping with no state
		// change or causation. The MetadataKind sub-distinction selects
		// between elide (Distill substrate) and materialize (external
		// delivery worker). Both implement IMMEDIATE COMMIT: flush after
		// the match to free memory and exploit data locality.
		private void ExecuteMetadata()
		{
			if (reactionAction.EventIdsToSkip.Count == 0) return;

			var eventIds = reactionAction.EventIdsToSkip.ToArray();

			switch (metadataKind)
			{
				case MetadataKind.Elide:
					RequireElisionKeepsCommitmentsWhole(DiaryStorage, eventIds);
					DiaryStorage.EventElisionStorage.MarkEventsAsElided(eventIds, (int)reactionId, DateTime.Now);
					LabInstrumentation.OnReactionElide?.Invoke(eventIds, (int)reactionId);
					break;

				case MetadataKind.Materialize:
					DiaryStorage.EventMaterializationStorage.MarkEventsAsMaterialized(eventIds, (int)reactionId, materializeDestination, DateTime.Now);
					break;
			}

			reactionAction.EventIdsToSkip.Clear();
			if (reactionAction.EventIdsToSkip.Capacity > 256)
				reactionAction.EventIdsToSkip.TrimExcess();
		}

		// Paper 5 Lab 3 helper. Deterministic SHA-256 truncated to 8 bytes over
		// the matched parameter set. Sorted by name to be insensitive to
		// dictionary iteration order. Null/empty input yields the 8-byte SHA of
		// the empty string, so the callback can always pass a non-null array.
		private static byte[] HashParameters8(Parameters parameters)
		{
			using var sha = System.Security.Cryptography.SHA256.Create();
			var sb = new StringBuilder();
			if (parameters != null)
			{
				var ordered = new List<(string Name, string Type, string Value)>();
				foreach (var p in parameters)
				{
					// Filter by NAME to exclude well-known non-domain parameters.
					// Now is the only special parameter still live after Phase 4.5 (Ip/User
					// are no longer injected, but we filter them defensively in case
					// some legacy script still passes them as user parameters).
					// The pool is shared with PerformEmit which sets Now=DateTime.Now,
					// leaving the wall-clock visible to the hash; excluding these names
					// keeps the hash a pure function of the matched captures.
					if (p.Name == "Now" || p.Name == "Ip" || p.Name == "User") continue;
					object v = p.GetValue();
					ordered.Add((p.Name ?? "", p.ParameterType?.FullName ?? "", v == null ? "" : v.ToString()));
				}
				ordered.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
				foreach (var (n, t, v) in ordered)
				{
					sb.Append(n).Append('|').Append(t).Append('|').Append(v).Append(';');
				}
			}
			byte[] full = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
			byte[] truncated = new byte[8];
			Array.Copy(full, truncated, 8);
			return truncated;
		}


		private string Write()
		{
			var sb = new StringBuilder();

			sb.AppendLine($"Name: {name}");
			if (this.hydrationModenSet)
			{
				sb.AppendLine($"HydrationMode: {hydrationMode}");
				if (hydrationUntilSeek != null)
				{
					int resolvedIndex = GetSeekIndexByName(hydrationUntilSeek);
					sb.AppendLine($"HydrationUntilSeek: {hydrationUntilSeek} (index={resolvedIndex})");
				}
			}
			sb.AppendLine();

			// Write each ReactionEngine
			foreach (var engine in reactionEngines)
			{
				sb.AppendLine($"Seek: {engine.PatternDescription}");

				// Write this engine's patterns
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					var pattern = engine.Patterns[i];
					sb.AppendLine($"  OnMatch[{i}]: {pattern.PatternText}");
				}

				sb.AppendLine();
			}

			// Part of the identity only when declared, so the identity of every other Reaction
			// (and the checkpoint stored under it) is unchanged. An ExceptLast elision keeps its own
			// checkpoint and its keys' lasts, and must not share them with a plain one of the same shape.
			ReactionEngine exceptLastSeek = ExceptLastSeek;
			if (exceptLastSeek != null)
			{
				sb.AppendLine($"ExceptLast: {exceptLastSeek.PatternDescription}");
			}

			return sb.ToString();
		}

		// PERF (Tier 1): per-event resolution, hoisted out of the level loop in
		// ReplayEvent. Returns false (and a null script) when the event cannot be
		// matched (e.g. ActionId not found in cache), so the caller skips the loop.
		// Everything here is level-independent: script extraction, cached-Program
		// resolution, parameter (re)load and the one-time symbol-table update that
		// previously sat behind `level == 0`.
		private bool ResolveEventForMatching(EventData eventData, out string script, out Program cachedProgram, out bool cachedProgramIsCanonical)
		{
			cachedProgram = null;
			cachedProgramIsCanonical = false;
			script = null;

			// Rule 1, decided before anything is extracted: a pure-domain reaction observes
			// ActorV2 Actions (Define+Invocation), never V1-style literal Script commands, so a
			// ScriptEvent is not a candidate for it. Reactions that tell/ack are NOT
			// pure-domain (IsPureDomainReaction() is false) and keep observing their Script
			// sentences. Meeting one is normal, not a fault: any actor that has ever told
			// journals Script sentences of its own, and a domain reaction walks past them on
			// every replay — hence a skip and a one-time hint, never an exception. Deciding it
			// here rather than after extraction is what makes the rule structural: a pure-domain
			// reaction has no path that obtains script text from a Script entry.
			if (IsScriptEntryOutsideThisReactionsPlane(eventData))
			{
				symbolTable.CurrentActionParameterNames = null;
				symbolTable.CurrentActionArguments = null;
				return false;
			}

			script = ExtractScript(eventData);
			if (script == null) return false;

			// (Assembled Verb / Recognition) A match runs on two planes at once: the pattern
			// executes against the Action's DEFINITION (cachedPrograms[ActionId] — the verb's
			// constitution, parsed once), while $-captures read this entry's INVOCATION values
			// (CurrentActionArguments — the exercise). One verb, many exercises: each
			// ActionEventData yields its own match with its own captured values.
			if (eventData is ActionEventData actionData)
			{
				// Hang the Action's AUTHORITATIVE declared-parameter names on the symbol table
				// for the duration of this event's match. DotAccess.GetArgumentValues reads them
				// to tell a $-capture over a declared @parameter (capturable; value maybe
				// transiently unresolved → graceful no-match) from one over a genuine variable
				// (authoring error → hard PatternCaptureException). The cached signature is the
				// only authoritative source — the re-parsed matching program loses it on the
				// resolution-failure path. Cleared below for non-Action events.
				symbolTable.CurrentActionParameterNames = GetDeclaredParameterNames(actionData.ActionId);

				// The invocation's argument VALUES, built fresh from the journaled Arguments —
				// the read-only value source the matcher consults, independent of any program's
				// per-instance binding (the step that lets the resolved Action be shared).
				symbolTable.CurrentActionArguments = BuildInvocationArguments(actionData);

				// Check whether the Program is already in our local cache.
				bool isFirstTime = !cachedPrograms.ContainsKey(actionData.ActionId);

				if (isFirstTime)
				{
					// First sighting of this ActionId: parse, register references and
					// load THIS event's argument values (SolveActionReferences does the
					// LoadArguments internally), then cache the Program.
					SolveActionReferences(actionData);
				}
				else
				{
					// Cached structure: reload only this event's parameter values.
					SolveActionParameters(actionData);
				}

				// Get the cached Program to pass it into pattern matching.
				if (cachedPrograms.TryGetValue(actionData.ActionId, out var entry))
				{
					cachedProgram = entry.Program;
					// Canonical: same Program reference is reused across every event
					// with this ActionId, so MatchCache entries on (Program, ...)
					// have meaningful hit rates.
					cachedProgramIsCanonical = true;
				}
			}
			else
			{
				// Not an Action event: clear any Action context so it cannot leak into this
				// event's matching (e.g. a tell/ack Script event).
				symbolTable.CurrentActionParameterNames = null;
				symbolTable.CurrentActionArguments = null;

				// B.2 ext: last-executed-script fast path. Push-mode Cue/Job
				// Reactions typically consume an entry within microseconds of
				// the writer publishing it, so the entry just executed under
				// the actor's write lock is highly likely to be the very next
				// EntryId the Reaction processes. On hit we reuse the parsed
				// + reference-solved Program from the writer and skip both
				// the parse and the SolveReferences walk inside UpdateSymbolTable.
				cachedProgram = actorHandler.TryGetLastExecutedScript(eventData.EntryId);

				if (cachedProgram != null)
				{
					UpdateSymbolTableFromProgram(cachedProgram);
				}
				else
				{
					UpdateSymbolTable(script);
				}
				// cachedProgramIsCanonical stays false: the Program is per-EntryId
				// (single-use); engaging the per-Pattern MatchCache on it would
				// add entries that can never re-hit (each EntryId is unique) and
				// would retain the Program in memory unnecessarily. Pattern.Match
				// treats this as a parse-skip-only optimization.
			}

			return true;
		}

		// The declared parameter names of a cached Action, from its AUTHORITATIVE signature
		// (resolved at Define time). Used to classify $-capture placeholders during matching:
		// a name in this set is a declared @parameter (capturable; value maybe transiently
		// unresolved), a name absent from it is a genuine variable (authoring error). Returns
		// null when the Action is not cached (the caller then leaves no set, and a placeholder
		// is treated as a non-declared-parameter — but a matched ActionEvent is always cached,
		// so in practice this returns the real signature).
		private HashSet<string> GetDeclaredParameterNames(int actionId)
		{
			return GetActionShape(actionId)?.DeclaredNames;
		}

		// The invocation's argument VALUES for a cached Action, built fresh from the
		// journaled Arguments against the Action's authoritative signature. This is the
		// read-only value source the matcher consults (SymbolTable.CurrentActionArguments),
		// decoupled from any program's per-instance binding — the enabler for sharing the
		// resolved Action program read-only. A value that fails to deserialize leaves its
		// parameter unset (partial); the capture contract then treats that unresolved
		// DECLARED parameter gracefully (no hard error). Returns null when not cached.
		private LanguageException DeclarationCannotBeReadBack(int actionId, string declarations, Exception cause)
		{
			return ReactionDefinitionFault.Mark(new LanguageException(
				$"[Reaction '{Name}'] the parameter declaration of ActionId={actionId} could not be read back: " +
				$"{cause.Message}. Declaration: '{declarations}'."));
		}

		private Parameters BuildInvocationArguments(ActionEventData actionData)
		{
			ActionShape shape = GetActionShape(actionData.ActionId);
			if (shape == null)
			{
				return null;
			}

			string declarations = shape.Declarations;
			Parameters args;
			try
			{
				args = new Parameters(declarations);
			}
			catch (Exception ex)
			{
				// A declaration that cannot be read back is a CODEC defect, not a data problem in
				// this one invocation: every invocation of the Action carries the same declaration,
				// so degrading here would fail identically on every later pass while letting THIS
				// pass run to completion and advance the resume cursor past an invocation whose
				// arguments were never bound — a projection silently missing events, which is worse
				// than one that stops. So the failure stays fatal to the pass (the resume frontier
				// is persisted only after a clean replay).
				//
				// What it must NOT stay is anonymous. The codec's own message names neither the
				// Action nor the Reaction, so a production stack pointed at the string parser with
				// nothing to correlate it to. Re-throw with both, plus the declaration that failed.
				throw DeclarationCannotBeReadBack(actionData.ActionId, declarations, ex);
			}

			try
			{
				args.LoadArguments(actionData.Arguments);
			}
			catch (Exception)
			{
				// Partial values; a $-capture over the unresolved declared parameter is handled
				// gracefully by the capture contract, and the cause is recorded elsewhere.
				return args;
			}

			return args;
		}

		// Rule 1 (round 1, advisory): true when this Reaction's pattern is PURELY a DOMAIN-CALL
		// pattern — it has at least one Seek and NO Seek references `tell`. A `tell`/`delivered`
		// pattern is excluded because it is NOT a domain-call pattern: it legitimately observes
		// Script sentences. Rule 1
		// targets ONLY domain-call patterns (`[T].Method(...)`, ctor, assignment), which is
		// where "observe an Action, not a literal Script" applies. Computed once (patterns are
		// fixed after definition) and cached.
		private bool? isPureDomainReactionCache;
		private bool IsPureDomainReaction()
		{
			if (isPureDomainReactionCache.HasValue) return isPureDomainReactionCache.Value;

			bool hasPattern = false;
			bool anyNonDomain = false;
			if (reactionEngines != null)
			{
				foreach (var engine in reactionEngines)
				{
					for (int i = 0; i < engine.Patterns.Count; i++)
					{
						hasPattern = true;
						string text = engine.Patterns[i].PatternText;
						if (Lexer.SourceContainsToken(text, TokenType.tell)
					|| Lexer.SourceContainsToken(text, TokenType.delivered)
					|| Lexer.SourceContainsToken(text, TokenType.undelivered))
						{
							anyNonDomain = true;
							break;
						}
					}
					if (anyNonDomain) break;
				}
			}
			isPureDomainReactionCache = hasPattern && !anyNonDomain;
			return isPureDomainReactionCache.Value;
		}

		// Rule 1 advisory is emitted at most once per Reaction lifetime.
		private bool ruleOneScriptAdvisoryLogged;

		// Rule 1, in one place: is this entry a literal Script sentence lying outside the plane
		// this reaction reads? True only for a pure-domain reaction meeting a ScriptEvent. Both
		// enforcement points call this, so the rule has a single definition and a later flow
		// cannot re-decide it differently — the earliest point in per-event resolution skips the
		// entry, and ExtractScript refuses to hand over the text, so no caller can obtain it.
		private bool IsScriptEntryOutsideThisReactionsPlane(EventData eventData)
		{
			if (eventData is not ScriptEventData || !IsPureDomainReaction()) return false;

			if (!ruleOneScriptAdvisoryLogged)
			{
				ruleOneScriptAdvisoryLogged = true;
				// Debug, not Error: it is a diagnostic hint, not a failure — and
				// ConsoleLogger.Error requires a non-null exception. Debug is null-safe.
				actorHandler?.Logger?.Debug(
					$"[Reaction '{Name}'] skipped a literal ScriptEvent (EntryId={eventData.EntryId}): "
					+ "domain reactions observe ActorV2 Actions (Define+Invocation), not V1-style literal "
					+ "Script commands. Issue the producing command through the ActorV2 interface "
					+ "(actor.Using(script).PerformCommand(), with or without parameters) so the reaction observes an Action.");
			}
			return true;
		}

		// ===== REFERENCE RESOLUTION FOR ActionEventData (Commits C-D-E) =====
		// Runs ONLY THE FIRST TIME an ActionId is seen (cache miss).
		// Purpose: parse the script and resolve type references and IsParameter.
		//
		// PARAMETER REGISTRATION IN SymbolTable (Commit C):
		// - IN parameters:    registered with type + value (available for pattern matching).
		// - INOUT parameters: registered with type + input value.
		// - EVAL parameters:  registered with type + transactionally computed value.
		// - OUT parameters:   registered with type ONLY (no input value).
		//   REASON: OUT parameters carry no input value, they only hold results,
		//           so they are registered without a value, just with their type for static validation.
		//
		// SEMANTIC DUALITY (Commit C):
		// Parameters play a dual role in pattern matching:
		// 1. Reference by identifier: pattern "@currency:decimal" matches the NAME @currency.
		// 2. Reference by type:        pattern "_.Pagar($x:decimal)" captures any decimal.
		// 3. A literal does NOT match an identifier: pattern "200.75" does NOT match @currency (even if its value is 200.75).
		//
		// PROGRAM CACHE (Commit E):
		// The cached Program contains:
		// - AST with resolved references (known types, IsParameter=true).
		// - Parameters with types but WITHOUT values (reloaded in SolveActionParameters).
		// - LRU policy: maximum 100 entries, evict the least recently used.
		private void SolveActionReferences(ActionEventData actionData)
		{
			// Bump the processed-ActionEvents counter (Commit G).
			actionEventsProcessed++;
			LastActionAt = DateTime.UtcNow;

			if (!actorHandler.TryGetAction(actionData.ActionId, out var entry))
			{
				actionIdNotFoundErrors++;
				System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] ERROR (Commit G): ActionId={actionData.ActionId} not found in cache (total errors: {actionIdNotFoundErrors})");
				return;
			}

			// Check whether it is already cached.
			if (cachedPrograms.ContainsKey(actionData.ActionId))
			{
				cacheHits++;
				System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] ActionId={actionData.ActionId} already cached (hit #{cacheHits}), skipping");
				return;
			}

			// Cache miss - we need to parse and cache.
			cacheMisses++;
			parameterRegistrationTime.Start();

			try
			{
				// The ActorHandler already has the Program parsed and compiled with its parameters defined,
				// BUT we cannot reuse it directly because it is shared.
				// We need to parse again to obtain our own Program instance.
				var parser = ParsersPool.Rent();
				Program program;
				try
				{
					parser.SetSource(entry.Script);
					program = parser.Parse(isQuery: false, isCheck: false);
				}
				finally
				{
					ParsersPool.Return(parser);
				}

				// Validate that the cache's parameter structure matches the event's,
				// and build real Parameters for IN/INOUT/EVAL from actionData.Arguments.
				// The Action's shape comes from its frozen declarations: entry.Program.Parameters
				// is a live instance owned by the invocation that runs the Action, which another
				// thread may be filling, clearing or recycling through the pool while this reads.
				var cacheParameters = new Parameters(entry.ParameterDeclarations);

				var eventParameters = new Parameters(entry.ParameterDeclarations);

				// (b) read-only-reuse: value deserialization is NON-FATAL for the reaction's
				// matching. Observed values come from the invocation channel
				// (CurrentActionArguments), not from this program, so a bad/undeserializable
				// value must NOT prevent STRUCTURE/kind resolution (SolveReferences) or caching.
				// That ordering — value-load throwing before SolveReferences — was the §4.3 root
				// (a bad value left the action unresolved, so the match/tell never fired live and
				// only recovered on a batch replay). Record the cause and continue with the
				// signature-only Parameters; the structure resolves regardless of the value.
				try
				{
					eventParameters.LoadArguments(actionData.Arguments);
				}
				catch (Exception loadEx)
				{
					argumentsDeserializationErrors++;
					RecordResolutionError(actionData.ActionId, $"Arguments deserialization (non-fatal; matching reads the invocation channel): {loadEx.Message}", loadEx);
				}

				if (!cacheParameters.IsStructuralEquivalentTo(eventParameters)) throw new LanguageException("Parameter structure mismatch between cache and event");

				// A2 (reactions ref-resolution): seed this reaction's symbol table with the
				// Action's frozen per-Action global types before resolving the body. The
				// signature was resolved once at Define time with the actor's globals in
				// scope (ActorHandler.FreezeGlobalSignature), so a receiver global the body
				// references (e.g. a chain rooted at an actor global) is known here — and its
				// type is authoritative — regardless of which events this reaction replayed.
				// This is the precise, per-Action successor to the broad Execute-time seed
				// (which remains as a fallback belt): it fills any global the broad seed could
				// not know, e.g. one created after this reaction started observing.
				foreach (var frozenGlobal in entry.GlobalSignature)
				{
					if (frozenGlobal.Value != null && !symbolTable.HasVariable(frozenGlobal.Key))
					{
						symbolTable.SetVariable(frozenGlobal.Key, null, frozenGlobal.Value);
					}
				}

				// Logging: show registered parameters.
				// Playbill final refactor: IsNow is no longer filtered (there is no SystemParameter — everything is a user param).
				// Compiled out of a release build for the same reason as its twin in
				// SolveActionParameters: rendering the values is work whose only consumer is a
				// conditional call. This one runs once per ActionId rather than per event, so
				// it costs far less -- it is guarded to keep one rule for both.
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] Parameters registered for ActionId={actionData.ActionId}:");
				foreach (var param in eventParameters)
				{
					string modifierStr = param.ParameterModifier == Parameter.In ? "IN" :
										 param.ParameterModifier == Parameter.Out ? "OUT" :
										 param.ParameterModifier == Parameter.InOut ? "INOUT" :
										 param.ParameterModifier == Parameter.Eval ? "EVAL" : "UNKNOWN";

					string valueStr = param.ParameterModifier == Parameter.Out ? "(no value - OUT)" :
									  (param.IsEmpty ? "(empty)" : param.GetValue()?.ToString() ?? "(null)");

					System.Diagnostics.Debug.WriteLine($"  - {param.Name} : {param.ParameterType.Name} [{modifierStr}] = {valueStr}");
				}
#endif

				// Load parameters into the program and resolve references. Do NOT recompute
				// Eval parameters here: the Reaction is a static matcher, not the transactional
				// writer. Their value was computed at command time and is already loaded into
				// eventParameters from the journaled arguments blob. Re-executing the eval
				// expression on this observer path (with a type-only, value-less seeded symbol
				// table) dereferences a null global and throws a NullReferenceException, which
				// SolveActionReferences swallows — leaving the action unresolved so the match
				// (and its tell) never fires on the live push, only on a full batch replay.
				// Non-fatal for the same reason (values are read from the invocation channel).
				// This still sets program.Parameters (before any eval), which Pattern.Match uses
				// for the per-event Now; it just must not abort structure resolution + caching.
				try
				{
					program.LoadArguments(eventParameters, recomputeEvalParameters: false);
				}
				catch (Exception loadEx)
				{
					RecordResolutionError(actionData.ActionId, $"Program argument load (non-fatal; matching reads the invocation channel): {loadEx.Message}", loadEx);
				}
				program.SolveReferences(eventParameters, withStaticValidation: true);

				// Store the Program with its Parameters in the cache.
				// IMPORTANT: Parameters stays bound to the Program and is NOT returned to the pool.
				// If the cache is full, evict the least recently used entry.
				if (cachedPrograms.Count >= MAX_CACHE_SIZE)
				{
					int lruActionId = cachedPrograms.OrderBy(kvp => kvp.Value.LastAccessTick).First().Key;
					cachedPrograms.Remove(lruActionId);
					System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] Cache full, evicted ActionId={lruActionId} (LRU)");
				}

				cacheAccessTick++;
				cachedPrograms[actionData.ActionId] = new CachedActionProgram { Program = program, LastAccessTick = cacheAccessTick };

				// Count parameters for metrics.
				// Playbill final refactor: IsNow is no longer filtered — every parameter is a user parameter.
				int userParamCount = 0;
				foreach (var param in eventParameters)
				{
					userParamCount++;
				}
				parametersRegistered += userParamCount;
				parameterRegistrationTime.Stop();

				System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] Cached ActionId={actionData.ActionId} with {userParamCount} parameters (cache size: {cachedPrograms.Count}/{MAX_CACHE_SIZE}, miss #{cacheMisses})");

				// Extract global variable declarations and add them to the symbol table.
				var declarations = program.Declarations;
				if (declarations != null)
				{
					foreach (var id in declarations)
					{
						if (id.IsGlobalVariable && id.ForcedType != null)
						{
							symbolTable.SetVariable(id.Name, null, id.ForcedType);
						}
					}
				}

				System.Diagnostics.Debug.WriteLine($"[SolveActionReferences] Cached Program for ActionId={actionData.ActionId}");
			}
			catch (Exception ex)
			{
				// Classify the error type and update metrics (Commit G).
				string phase;
				if (ex.Message.Contains("LoadArguments") || ex.Message.Contains("Parameter structure mismatch"))
				{
					argumentsDeserializationErrors++;
					phase = "Arguments deserialization";
				}
				else
				{
					parseErrors++;
					phase = "Parse/Validation";
				}

				// Swallowing keeps matching alive, but the cause must remain diagnosable:
				// this is precisely the failure that leaves an observed action's @parameters
				// unresolved (they then reach the matcher without a bound value). Debug-only
				// output is invisible in a release leader, so capture the message and route
				// it through the actor Logger.
				RecordResolutionError(actionData.ActionId, $"{phase} failed in SolveActionReferences: {ex.Message}", ex);
			}
		}

		// Capture the most recent reference-resolution failure and surface it through the
		// actor Logger (Debug output alone is a no-op in release builds).
		private void RecordResolutionError(int actionId, string message, Exception ex)
		{
			lastResolutionErrorActionId = actionId;
			lastResolutionErrorMessage = message;
			System.Diagnostics.Debug.WriteLine($"[Reaction '{Name}'] {message} (ActionId={actionId})");
			IPuppeteerLogger logger = actorHandler?.Logger;
			if (logger != null)
			{
				logger.Error($"[Reaction '{Name}'] {message} (ActionId={actionId}). The observed action's @parameters may reach the matcher unresolved.", ex);
			}
		}

		// ===== PARAMETER RELOAD FOR ActionEventData (Commits D-E) =====
		// Runs ON EVERY ActionEventData (after the first cache miss).
		// Purpose: reload parameter values into the cached Program.
		//
		// The Program was already parsed in SolveActionReferences (cache hit).
		// We only need to refresh parameter values from Arguments,
		// which is much more efficient than re-parsing the whole script.
		//
		// LRU optimization (Commit E):
		// - Update lastAccessTick to keep the Program in cache.
		// - Increment cacheHits for performance metrics.
		private void SolveActionParameters(ActionEventData actionData)
		{
			// Get the cached Program and update its access timestamp.
			if (!cachedPrograms.TryGetValue(actionData.ActionId, out var cacheEntry))
			{
				System.Diagnostics.Debug.WriteLine($"[SolveActionParameters] WARNING: ActionId={actionData.ActionId} not in cache");
				return;
			}

			// Update the LRU tick for this entry (Commit E). A mutable holder makes this a
			// field write; as a value tuple it was a re-insertion into the dictionary -- a hash
			// and a bucket write per journal entry, to move an integer.
			cacheEntry.LastAccessTick = ++cacheAccessTick;
			cacheHits++;

			try
			{
				// Reload ONLY parameter values (structure is already resolved).
				cacheEntry.Program.Parameters.LoadArguments(actionData.Arguments);

				// Playbill final refactor: IsNow is no longer filtered.
				// The whole rendering loop is compiled out of a release build, not just the
				// writes: Debug.WriteLine is [Conditional("DEBUG")], so the CALL disappears
				// while surrounding statements would not. Rendering a value means GetValue()
				// (boxing a value type) plus a ToString() allocation, per parameter per event,
				// for a consumer that no longer exists. This runs on the hottest path the
				// reaction has -- once for every journaled invocation it reads.
#if DEBUG
				System.Diagnostics.Debug.WriteLine($"[SolveActionParameters] Reloaded parameter values for ActionId={actionData.ActionId}:");
				foreach (var param in cacheEntry.Program.Parameters)
				{
					string modifierStr = param.ParameterModifier == Parameter.In ? "IN" :
										 param.ParameterModifier == Parameter.Out ? "OUT" :
										 param.ParameterModifier == Parameter.InOut ? "INOUT" :
										 param.ParameterModifier == Parameter.Eval ? "EVAL" : "UNKNOWN";

					string valueStr = param.ParameterModifier == Parameter.Out ? "(no value - OUT)" :
									  (param.IsEmpty ? "(empty)" : param.GetValue()?.ToString() ?? "(null)");

					System.Diagnostics.Debug.WriteLine($"  - {param.Name} : {param.ParameterType.Name} [{modifierStr}] = {valueStr}");
				}
#endif
			}
			catch (Exception ex)
			{
				// Classify the error type (Commit G).
				argumentsDeserializationErrors++;
				RecordResolutionError(actionData.ActionId, $"LoadArguments failed in SolveActionParameters: {ex.Message}", ex);
			}
		}

		// PHASES 3+2: statically validate Where expressions at startup and pre-process
		// SeekName.@Symbol references into placeholders that are resolved at runtime.
		// Where compilation: the parsed Program is cached on the engine
		// (CachedWhereProgram) so MatchTree.EvaluateWhere can compile-once /
		// execute-many via Program.ExecuteExpression instead of re-parsing per event.
		// The only cross-seek symbol is SeekName.@OccurredAt (the occurrence time of an event that
		// matched an earlier seek of the same trajectory). Time is the sole system value the
		// matcher carries per matched event; Ip/User are Playbill-only and EntryId is a
		// Program-level property, so none is a valid cross-seek symbol.
		// Beyond SeekName.@OccurredAt, 'SeekName.@name' reads the argument 'name' of the entry
		// that opened that EARLIER Seek's node (the same entry SeekName.@OccurredAt reads), and a
		// plain '@name' reads the argument 'name' of the entry being matched. Both read the
		// frozen journaled value, never the actor's live state: an entry argument is as
		// stateless as a capture. The reserved system symbols never resolve to an argument.
		private static readonly System.Text.RegularExpressions.Regex SeekScopedRefPattern =
			new System.Text.RegularExpressions.Regex(@"(\w+)\.@(\w+)\b", System.Text.RegularExpressions.RegexOptions.Compiled);

		// Test-only switch that forces EvaluateWhere down the re-parse fallback path
		// by suppressing population of engine.CachedWhereProgram. Used by parity and
		// micro-benchmark tests to A/B the cached vs uncached implementations on the
		// same journal. Set to true under [TestInitialize] and reset under
		// [TestCleanup] in tests that need it; left false in production paths.
		internal static bool BypassWhereCompilationCacheForTests = false;

		private void CompileWhereExpressions()
		{
			// PHASE 2: valid seek names used to resolve SeekName.@X references.
			var seekNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var engine in reactionEngines)
			{
				seekNames.Add(engine.PatternDescription);
				engine.ResetEntryArguments();
			}

			// The captures bound by Seeks 0..k: a Where of Seek k reads them by name, so a name
			// among them is a capture, never an entry argument.
			var capturesSoFar = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (forEachSpec != null)
			{
				foreach (var tupleVar in forEachSpec.TupleVars) capturesSoFar.Add(tupleVar);
			}

			for (int engineIndex = 0; engineIndex < reactionEngines.Count; engineIndex++)
			{
				var engine = reactionEngines[engineIndex];
				engine.CollectCaptureNames(capturesSoFar);
				if (!engine.HasWhere) continue;

				// Pre-process: rewrite patterns like 'Compra.@OccurredAt' -> '_seek_Compra_OccurredAt'
				// and 'Start.@len' -> '_seek_Start_len', and record the mapping.
				var refs = new Dictionary<string, (string seekName, string symbolName)>();
				string normalized = SeekScopedRefPattern.Replace(engine.WhereExpression, match =>
				{
					string seek = match.Groups[1].Value;
					string symbol = match.Groups[2].Value;
					if (!seekNames.Contains(seek))
					{
						// Not a registered Seek name; leave it unchanged so the parser
						// interprets it as a member access and reports the natural error (member not found).
						return match.Value;
					}
					bool isOccurredAt = string.Equals(symbol, "OccurredAt", StringComparison.OrdinalIgnoreCase);
					if (!isOccurredAt)
					{
						if (ReactionEngine.ReservedSystemSymbols.Contains(symbol))
						{
							// '@Now', '@User', '@Ip' and '@EntryId' are no entry argument; left as
							// written, the DSL rejects them as symbols out of a Where's scope.
							return match.Value;
						}
						RetainScopedEntryArgument(engine, engineIndex, seek, symbol);
					}
					string placeholder = "_seek_" + seek + "_" + symbol;
					refs[placeholder] = (seek, symbol);
					return placeholder;
				});

				engine.NormalizedWhereExpression = normalized;
				engine.SeekScopedRefs = refs.Count > 0 ? refs : null;

				var entryArgumentNames = new List<string>();
				foreach (string name in ParameterSigilNames(normalized))
				{
					if (ReactionEngine.ReservedSystemSymbols.Contains(name)) continue;
					if (capturesSoFar.Contains(name)) continue;
					if (!entryArgumentNames.Contains(name, StringComparer.OrdinalIgnoreCase)) entryArgumentNames.Add(name);
				}
				engine.SetEntryArgumentNames(entryArgumentNames);

				string wrappedScript = "Check(" + normalized + ") Error '__where_failed__';";

				try
				{
					var parser = ParsersPool.Rent();
					Program program;
					try
					{
						parser.SetSource(wrappedScript);
						program = parser.Parse(isQuery: true, isCheck: false);
					}
					finally
					{
						ParsersPool.Return(parser);
					}

					var bareNames = new List<string>();
					foreach (var id in program.Collect<Id>())
					{
						string name = id.Name.TrimStart('@');
						if (name.Length == 0 || name.StartsWith("_seek_", StringComparison.Ordinal)) continue;
						if (entryArgumentNames.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
						if (!bareNames.Contains(name, StringComparer.OrdinalIgnoreCase)) bareNames.Add(name);
					}
					engine.SetBareWhereNames(bareNames);

					// Where compilation: cache the parsed Program. SolveReferences + Compile
					// are deferred to the first per-event invocation (lazy JIT) because the
					// concrete parameter types are not known until a Pattern produces a
					// match. Force compiled mode regardless of the actor's policy: a Where
					// is evaluated N times per Reaction.Execute (one per candidate event),
					// so amortizing a single Compile is always net-positive vs the previous
					// per-event re-parse path.
					program.AdjustCompilationMode(useInterpretedMode: false, CompilationModePolicy.AlwaysCompiled);
					if (!BypassWhereCompilationCacheForTests)
					{
						engine.CachedWhereProgram = program;
					}
				}
				catch (LanguageException ex)
				{
					throw new LanguageException($"Error parsing the Where expression of Seek '{engine.PatternDescription}': {ex.Message}");
				}
			}

			ClassifyBodyEntryArguments(capturesSoFar, seekNames);

			foreach (var engine in reactionEngines)
			{
				engine.SealRequiredEntryArguments();
			}
		}

		// Entry arguments in the action's BODY (Causation.Continue, Program.Emit with its `when:`
		// check, Outbox.Emit payload). The body runs when the trajectory completes, so:
		//   '@name'          reads the argument 'name' of the entry that opened the CLOSING
		//                    Seek's node (for a plain or One() closing Seek, the closing entry);
		//   'SeekName.@name' reads the argument of the entry that opened that Seek's node.
		// Both bind as a parameter of the body under a name of their own, with the Where's rules:
		// a capture of the trajectory wins, the reserved system symbols never resolve to an
		// argument, an Out argument is refused, and the Seek whose entry is read admits only an
		// Action that declares the name. A '@name' the body assigns or declares, or that names an
		// actor variable when the Reaction executes, keeps its meaning.
		private List<(string parameterName, string seekName, string argumentName)> bodyEntryArguments;
		private string bodyScriptForCmd;
		private string bodyScriptForChk;
		private string bodyOutboxPayloadTemplate;

		internal List<(string parameterName, string seekName, string argumentName)> BodyEntryArguments => bodyEntryArguments;

		// What the closing entry of the match being acted on declares, for the body's diagnostics.
		// Set by the matcher around the action, null otherwise.
		internal Parameters ClosingEntryArguments { get; set; }

		private string ScriptForCmdToRun => bodyScriptForCmd ?? scriptForCmd;
		private string ScriptForChkToRun => bodyScriptForChk ?? scriptForChk;

		private static readonly System.Text.RegularExpressions.Regex BodyDeclarationPattern =
			new System.Text.RegularExpressions.Regex(@"\b(?:var|keep)\s+@?(\w+)", System.Text.RegularExpressions.RegexOptions.Compiled);
		private static readonly System.Text.RegularExpressions.Regex BodyAssignmentPattern =
			new System.Text.RegularExpressions.Regex(@"(?<![\w.])@?(\w+)\s*=(?!=)", System.Text.RegularExpressions.RegexOptions.Compiled);
		private static readonly System.Text.RegularExpressions.Regex StringLiteralPattern =
			new System.Text.RegularExpressions.Regex(@"'[^']*'|""[^""]*""", System.Text.RegularExpressions.RegexOptions.Compiled);

		private void ClassifyBodyEntryArguments(HashSet<string> captures, HashSet<string> seekNames)
		{
			bodyEntryArguments = null;
			bodyScriptForCmd = null;
			bodyScriptForChk = null;
			bodyOutboxPayloadTemplate = null;
			if (reactionEngines.Count == 0) return;

			var bodies = new List<string>();
			switch (actionType)
			{
				case ReactionActionType.Program:
				case ReactionActionType.Causation:
					if (!string.IsNullOrEmpty(scriptForCmd)) bodies.Add(scriptForCmd);
					if (actionType == ReactionActionType.Program && !string.IsNullOrEmpty(scriptForChk)) bodies.Add(scriptForChk);
					break;
				case ReactionActionType.Outbox:
					if (!string.IsNullOrEmpty(outboxPayloadTemplate)) bodies.Add(outboxPayloadTemplate);
					break;
			}
			if (bodies.Count == 0) return;

			ReactionEngine closing = reactionEngines[reactionEngines.Count - 1];
			closing.KeepEntryArguments();

			var declaredByBody = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (string body in bodies)
			{
				string withoutLiterals = StringLiteralPattern.Replace(body, string.Empty);
				foreach (System.Text.RegularExpressions.Match m in BodyDeclarationPattern.Matches(withoutLiterals)) declaredByBody.Add(m.Groups[1].Value);
				foreach (System.Text.RegularExpressions.Match m in BodyAssignmentPattern.Matches(withoutLiterals)) declaredByBody.Add(m.Groups[1].Value);
			}

			var found = new List<(string parameterName, string seekName, string argumentName)>();
			string Normalize(string body)
			{
				if (string.IsNullOrEmpty(body)) return null;
				string normalized = SeekScopedRefPattern.Replace(body, match =>
				{
					string seek = match.Groups[1].Value;
					string symbol = match.Groups[2].Value;
					if (!seekNames.Contains(seek) || ReactionEngine.ReservedSystemSymbols.Contains(symbol)) return match.Value;

					ReactionEngine source = reactionEngines.First(e => string.Equals(e.PatternDescription, seek, StringComparison.OrdinalIgnoreCase));
					if (source.IsExact && source.ExactCount.Value == 0)
					{
						throw ReactionDefinitionFault.Mark(new LanguageException(
							$"Reaction '{name}': its body reads '{seek}.@{symbol}', but Seek '{seek}' is None()/Exactly(0): it admits no entry, so it has no argument to read."));
					}
					source.RetainEntryArgument(symbol);
					string placeholder = "_seek_" + seek + "_" + symbol;
					if (!found.Any(f => string.Equals(f.parameterName, placeholder, StringComparison.OrdinalIgnoreCase)))
						found.Add((placeholder, source.PatternDescription, symbol));
					return "@" + placeholder;
				});

				foreach (string argument in ParameterSigilNames(StringLiteralPattern.Replace(normalized, string.Empty)))
				{
					if (argument.StartsWith("_seek_", StringComparison.Ordinal)) continue;
					if (ReactionEngine.ReservedSystemSymbols.Contains(argument)) continue;
					if (captures.Contains(argument)) continue;
					if (declaredByBody.Contains(argument)) continue;
					if (actorHandler.SymbolTable.HasVariable(argument)) continue;
					if (found.Any(f => string.Equals(f.parameterName, argument, StringComparison.OrdinalIgnoreCase))) continue;

					closing.RetainEntryArgument(argument);
					found.Add((argument, null, argument));
				}
				return string.Equals(normalized, body, StringComparison.Ordinal) ? null : normalized;
			}

			if (actionType == ReactionActionType.Outbox)
			{
				bodyOutboxPayloadTemplate = Normalize(outboxPayloadTemplate);
			}
			else
			{
				bodyScriptForCmd = Normalize(scriptForCmd);
				if (actionType == ReactionActionType.Program) bodyScriptForChk = Normalize(scriptForChk);
			}

			bodyEntryArguments = found.Count > 0 ? found : null;
		}

		// The arguments the closing entry declares, as the body's diagnostics name them.
		private string DescribeClosingEntryArguments()
		{
			Parameters arguments = ClosingEntryArguments;
			if (arguments == null) return "The closing entry's arguments are not known here (it is not an Action invocation).";
			var names = new List<string>();
			foreach (var argument in arguments)
			{
				if (argument.ParameterModifier == Parameter.Out) continue;
				names.Add("@" + argument.Name);
			}
			return names.Count == 0
				? "The closing entry declares no argument."
				: "The closing entry declares: " + string.Join(", ", names) + ".";
		}

		// 'SeekName.@name' in the Where of Seek 'reader' reads an argument of the entry that opened
		// an EARLIER Seek of the same trajectory. That Seek then keeps its entry's arguments on its
		// node and admits only an entry whose Action declares 'name'.
		private void RetainScopedEntryArgument(ReactionEngine reader, int readerIndex, string seekName, string name)
		{
			int sourceIndex = reactionEngines.FindIndex(e => string.Equals(e.PatternDescription, seekName, StringComparison.OrdinalIgnoreCase));
			if (sourceIndex >= readerIndex)
			{
				throw ReactionDefinitionFault.Mark(new LanguageException(
					$"The Where of Seek '{reader.PatternDescription}' reads '{seekName}.@{name}', but Seek '{seekName}' is not an earlier Seek of the trajectory. Read the matched entry's own argument as '@{name}'; 'SeekName.@{name}' reads an earlier Seek's entry."));
			}

			ReactionEngine source = reactionEngines[sourceIndex];
			if (source.IsExact && source.ExactCount.Value == 0)
			{
				throw ReactionDefinitionFault.Mark(new LanguageException(
					$"The Where of Seek '{reader.PatternDescription}' reads '{seekName}.@{name}', but Seek '{seekName}' is None()/Exactly(0): it admits no entry, so it has no argument to read."));
			}
			source.RetainEntryArgument(name);
		}

		// The names a Where writes with the parameter sigil, '@name', outside string literals.
		// 'SeekName.@name' has been rewritten into a placeholder before this runs, and a sigil
		// right after a '.' is skipped as well: it never denotes the matched entry's argument.
		// The lexer absorbs the sigil, so the parsed Program cannot tell '@name' from 'name';
		// the sigil is what marks the intent to read an argument, so it is read from the text.
		internal static List<string> ParameterSigilNames(string expression)
		{
			ArgumentNullException.ThrowIfNull(expression);

			var names = new List<string>();
			int i = 0;
			while (i < expression.Length)
			{
				char c = expression[i];
				if (c == '\'' || c == '"')
				{
					int close = expression.IndexOf(c, i + 1);
					i = close < 0 ? expression.Length : close + 1;
					continue;
				}
				if (c == '@')
				{
					int j = i - 1;
					while (j >= 0 && char.IsWhiteSpace(expression[j])) j--;
					bool afterDot = j >= 0 && expression[j] == '.';

					int k = i;
					while (k < expression.Length && expression[k] == '@') k++;
					int nameStart = k;
					while (k < expression.Length && (char.IsLetterOrDigit(expression[k]) || expression[k] == '_')) k++;
					if (!afterDot && k > nameStart && !char.IsDigit(expression[nameStart]))
					{
						names.Add(expression.Substring(nameStart, k - nameStart));
					}
					i = k;
					continue;
				}
				i++;
			}
			return names;
		}

		// An entry the Seek's patterns admit but whose Action does not declare an argument the
		// Seek reads is not admitted by the Seek (see MatchTree.AdmitsEntryArguments). That is a
		// property of the Action's signature, so it is reported once per Seek and ActionId,
		// naming the argument and what the Action does declare: a misspelled '@name' surfaces here.
		private HashSet<(ReactionEngine, int)> reportedUndeclaredEntryArguments;

		internal void ReportUndeclaredEntryArgument(ReactionEngine engine, int actionId, string name)
		{
			ArgumentNullException.ThrowIfNull(engine);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);

			reportedUndeclaredEntryArguments ??= new HashSet<(ReactionEngine, int)>();
			if (!reportedUndeclaredEntryArguments.Add((engine, actionId))) return;

			HashSet<string> declared = GetDeclaredParameterNames(actionId);
			string declaredText = declared == null || declared.Count == 0 ? "none" : string.Join(", ", declared.Select(d => "@" + d));
			actorHandler?.Logger?.Debug(
				$"[Reaction '{Name}'] Seek '{engine.PatternDescription}' does not admit the entries of ActionId={actionId}: it reads the entry argument '@{name}', " +
				$"and that Action declares no argument '{name}' (it declares: {declaredText}).");
		}

		private void UpdateSymbolTable(string script)
		{
			try
			{
				// Parse the script using the symbol table.
				var parser = ParsersPool.Rent();
				Program program;
				try
				{
					parser.SetSource(script);
					program = parser.Parse(isQuery: false, isCheck: false);
				}
				finally
				{
					ParsersPool.Return(parser);
				}

				// We need a temporary Parameters for SolveReferences.
				// The parser adds variables during parsing, but SolveReferences
				// validates and completes type information.
				var tempParams = actorHandler.ParametersPool.Rent();
				try
				{
					program.SolveReferences(tempParams, withStaticValidation: true);

					UpdateSymbolTableFromProgram(program);
				}
				finally
				{
					tempParams.PurgeUserParameters();
					actorHandler.ParametersPool.Return(tempParams);
				}

				System.Diagnostics.Debug.WriteLine($"[UpdateSymbolTable] Script: {script}");
				System.Diagnostics.Debug.WriteLine($"[UpdateSymbolTable] Symbols in table: {string.Join(", ", symbolTable.Symbols)}");
			}
			catch (Exception ex)
			{
				// If the script does not parse, ignore it.
				System.Diagnostics.Debug.WriteLine($"[UpdateSymbolTable] ERROR parsing script: {script}, Error: {ex.Message}");
			}
		}

		// B.2 ext: extract global variable declarations from an already-parsed
		// and reference-solved Program. Used by the last-executed-script fast
		// path so the Reaction's symbolTable receives the same globals as
		// UpdateSymbolTable(script) without re-parsing.
		private void UpdateSymbolTableFromProgram(Program program)
		{
			ArgumentNullException.ThrowIfNull(program);

			var declarations = program.Declarations;
			if (declarations == null) return;
			foreach (var id in declarations)
			{
				if (id.IsGlobalVariable && id.ForcedType != null)
				{
					symbolTable.SetVariable(id.Name, null, id.ForcedType);
				}
			}
		}

		private void ClearProgramCache()
		{
			if (cachedPrograms != null)
			{
				cachedPrograms.Clear();
				cachedPrograms = null;
			}
			if (actionShapes != null)
			{
				actionShapes.Clear();
				actionShapes = null;
			}
		}

		// ===== SCRIPT EXTRACTION FROM EventData (Commits A-B) =====
		// Difference between event types:
		//
		// 1. ScriptEventData (ActorV1 legacy):
		//    - Carries the full script as a string.
		//    - Used for inline commands without pre-compilation.
		//
		// 2. ActionEventData (ActorV2 compiled):
		//    - Carries an ActionId + Arguments (serialized parameters).
		//    - The script lives in ActorHandler's cache (actionCommands).
		//    - Parameters are NOT expanded as literals (IMPORTANT).
		//    - SEMANTIC DUALITY is preserved: @param is the identifier, not its literal value.
		//
		// Example ActionEventData:
		//   Cached script: "obj.DoSomething(@currency);"
		//   Arguments:     "currency=200.75"
		//   Returned script: "obj.DoSomething(@currency);" (NOT expanded to 200.75)
		//
		// Pattern matching registers @currency in SymbolTable with type+value,
		// allowing matches both by identifier (@currency) and by type (decimal).
		private string ExtractScript(EventData eventData)
		{
			switch (eventData)
			{
				case ScriptEventData scriptData:
					// Rule 1 held at the point that PRODUCES the input, not only at the point
					// that consumes it: a pure-domain reaction never obtains script text from a
					// Script entry, so a future caller reaching here by another path inherits
					// the rule instead of having to remember it.
					return IsScriptEntryOutsideThisReactionsPlane(eventData) ? null : scriptData.Script;

				case ActionEventData actionData:
					// Check whether the ActionId exists in the compiled-actions cache.
					if (actorHandler.TryGetAction(actionData.ActionId, out var entry))
					{
						Debug.WriteLine($"[Reaction.ExtractScript] ActionEventData found: ActionId={actionData.ActionId}, returning script from cache (with @parameters): '{entry.Script}'");
						// Return the script with @parameters (NOT expanded).
						// Parameters are registered in SymbolTable with type+value,
						// but the AST keeps the @param identifiers for pattern matching.
						return entry.Script;
					}
					else
					{
						Debug.WriteLine($"[Reaction.ExtractScript] WARNING: ActionEventData with ActionId={actionData.ActionId} not found in cache");
						return null;
					}

				default:
					return null;
			}
		}

		string DB.IActorEventJournalClient.ActorName => actorHandler.Name;

		IPuppeteerLogger DB.IActorEventJournalClient.Logger => actorHandler.Logger;

		bool DB.IActorEventJournalClient.IsNew { set => isNew = value; }

		bool DB.IActorEventJournalClient.IsActionKnown(int actionId)
		{
			// Use reflection to access the private actionCommands field.
			var actionCommandsField = typeof(ActorHandler).GetField(ActorHandler.ActionCommandsFieldName,
				System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
			if (actionCommandsField == null) return false;

			var actionCommands = actionCommandsField.GetValue(actorHandler);
			var containsMethod = actionCommands.GetType().GetMethod(ActorHandler.ContainsActionMethodName);
			if (containsMethod == null) return false;

			return (bool)containsMethod.Invoke(actionCommands, new object[] { actionId });
		}

		void DB.IActorEventJournalClient.AddKnownAction(int actionId, string actionScript, string parameters)
		{
			// Delegate to ActorHandler so it adds the action to the cache.
			((DB.IActorEventJournalClient)actorHandler).AddKnownAction(actionId, actionScript, parameters);
		}

		void DB.IActorEventJournalClient.AddKnownActionFromDefine(int actionId, string defineStatementText)
		{
			// Phase 4 of the Action refactor: delegate to ActorHandler.
			((DB.IActorEventJournalClient)actorHandler).AddKnownActionFromDefine(actionId, defineStatementText);
		}
		void DB.IActorEventJournalClient.BeginJournalReplay(long totalEventsToApply)
		{
		}

		bool DB.IActorEventJournalClient.CanContinueReplay(long currentEntryId)
		{
			return true;
		}

		internal void ReplayEvent(DB.EventData eventData)
		{
			ArgumentNullException.ThrowIfNull(eventData);

			// Global relevance filter (trajectory index). A routed Action event whose ActionId
			// structurally satisfies NO Seek (mask == 0) can never match anything, so skip the
			// per-event argument materialization (ResolveEventForMatching's BuildInvocationArguments
			// / SolveActionParameters) entirely — the dominant cost of an irrelevant event. Only the
			// housekeeping tick runs, then the cursor advances.
			//
			// The tick must still run for window/settle firing PARITY with the full scan: under the
			// full scan a RESOLVABLE Action resolves-and-ticks even when it matches no Seek. It is
			// gated on TryGetAction so an UNKNOWN ActionId does NOT tick here — under the full scan
			// an unknown ActionId makes ResolveEventForMatching return false (no tick); that case
			// falls through to the resolve path below to keep identical behavior. Only diagnostic
			// counters (SeekEntered, actionEventsProcessed) drift, never a match/elision.
			if (actorHandler.ReactionEventRoutingEnabled
				&& eventData is ActionEventData relevanceProbe
				&& actorHandler.TryGetAction(relevanceProbe.ActionId, out _)
				&& GetOrComputeSeekMask(relevanceProbe.ActionId) == 0)
			{
				matchTree.TickHousekeeping(eventData.EntryId, eventData.OccurredAt);
				lastProcessedEntryId = eventData.EntryId;
				return;
			}

			// PERF (Tier 1): resolve the per-event work ONCE before the level loop.
			// Script extraction, cached-Program resolution and parameter (re)load do
			// not depend on `level`; previously they ran inside ConsumeEvent on every
			// iteration, repeating LoadArguments + dictionary lookups MaxDepth times
			// for the same event. The only level-dependent work is the per-level
			// match attempt (matchTree.TryMatchAtLevel), which stays inside the loop.
			if (ResolveEventForMatching(eventData, out string script, out Program cachedProgram, out bool cachedProgramIsCanonical))
			{
				// Per-event window/settle housekeeping runs once here, before the per-level
				// dispatch (formerly inside TryMatchAtLevel's level==0 case). Same timing as
				// before: once per resolved event, ahead of level 0.
				matchTree.TickHousekeeping(eventData.EntryId, eventData.OccurredAt);

				if (actorHandler.ReactionEventRoutingEnabled)
				{
					// Trajectory index: attempt only the Seek levels this event can advance.
					RouteEventToSeeks(eventData, script, cachedProgram, cachedProgramIsCanonical);
				}
				else
				{
					// Naive full scan: attempt every Seek level (the pre-routing behavior).
					for (int level = 0; level < MaxDepth; level++)
					{
						matchTree.TryMatchAtLevel(level, eventData, reactionEngines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
					}
				}
			}

			lastProcessedEntryId = eventData.EntryId;
		}

		// Event routing (trajectory index). Attempts only the Seek levels that CAN advance on
		// this event: (a) the ActionId's structural mask has the level's bit set — a NECESSARY
		// condition for Pattern.Match to succeed (see Pattern.StructurallyAdmits) — and (b) for
		// level>0, a predecessor cursor sits at level-1 (ExpandExistingMatches has nothing to
		// expand otherwise). Both conditions are necessary, so the levels skipped here could
		// not have produced a match: results are identical to the full scan, only cheaper. A
		// non-Action event (which a Reaction should not observe — it matches Actions) routes to
		// all levels defensively.
		private void RouteEventToSeeks(DB.EventData eventData, string script, Program cachedProgram, bool cachedProgramIsCanonical)
		{
			long mask;
			if (eventData is ActionEventData actionData)
				mask = GetOrComputeSeekMask(actionData.ActionId);
			else
				mask = (reactionEngines.Count >= 63) ? long.MaxValue : ((1L << reactionEngines.Count) - 1);

			for (int level = 0; level < MaxDepth; level++)
			{
				if ((mask & (1L << level)) == 0) continue;                             // ActionId cannot structurally satisfy this Seek
				if (level > 0 && matchTree.OpenNodesAtDepth(level - 1) == 0) continue;  // no predecessor cursor at level-1 to expand
				matchTree.TryMatchAtLevel(level, eventData, reactionEngines, script, symbolTable, cachedProgram, cachedProgramIsCanonical);
			}
		}

		// Structural mask of an Action body: bit k set <=> Seek k structurally admits the body
		// (all of its OnMatch patterns pass their QuickTest). Value-blind and invariant per
		// ActionId. mask == 0 => the body matches no Seek (globally irrelevant to this Reaction).
		private long ComputeSeekMask(string actionBodyText)
		{
			long mask = 0L;
			for (int k = 0; k < reactionEngines.Count; k++)
			{
				if (reactionEngines[k].StructurallyAdmits(actionBodyText))
					mask |= (1L << k);
			}
			return mask;
		}

		// Seek mask for an ActionId, memoized (lazy first-sighting build). Computed from the
		// Action's FIXED body (entry.Script) via the registry — no argument values needed. An
		// unknown ActionId (should not happen: Define precedes Invoke) is treated as irrelevant
		// WITHOUT caching, so a later sighting recomputes once it is registered.
		private long GetOrComputeSeekMask(int actionId)
		{
			if (actionIdSeekMask.TryGetValue(actionId, out long mask))
				return mask;

			if (!actorHandler.TryGetAction(actionId, out var entry) || entry.Script == null)
				return 0L;

			mask = ComputeSeekMask(entry.Script);

			// A Seek that reads entry arguments admits only an Action that declares them: also
			// a property of the Action's signature, so it narrows the same memoized mask.
			for (int k = 0; k < reactionEngines.Count; k++)
			{
				long bit = 1L << k;
				if ((mask & bit) == 0) continue;
				ReactionEngine engine = reactionEngines[k];
				if (engine.RequiredEntryArguments == null) continue;

				HashSet<string> declared = GetDeclaredParameterNames(actionId);
				if (engine.DeclaresRequiredEntryArguments(declared)) continue;

				mask &= ~bit;
				string missing = engine.RequiredEntryArguments.First(name => declared == null || !declared.Contains(name));
				ReportUndeclaredEntryArgument(engine, actionId, missing);
			}

			actionIdSeekMask[actionId] = mask;
			return mask;
		}

		// What a Reaction does with an entry whose processing faults (its matching, or the
		// Program / Continue a match runs). There is no retry in either mode: the engine does
		// not guess whether running it again would be right.
		//
		// Cue: report and continue. A Cue is live; one poison entry must not stall every
		// entry after it, nor fail the command that journaled it (that act is already
		// committed). The cursor advances past the entry, the effect it would have caused
		// (a tell, an emit) is lost, and the report names the entry so an operator can
		// compensate by hand.
		//
		// Job that elides (Metadata.Elide): report and continue, like a Cue. Each elision is
		// its own transaction, so an entry whose processing faulted is simply not elided: the
		// journal stays exactly as coherent as if the pattern had not matched there. A retry
		// would gain nothing either, since a deterministic fault reproduces on the same entry.
		// A fault in the Reaction's definition (ReactionDefinitionFault) is not the entry's,
		// so it stops this Job as it stops any other.
		//
		// Any other Job: report loudly and stop. Its action has an effect (an emit, a tell)
		// that skipping would lose, and a Job's position is a promise that everything before
		// it was processed. The checkpoint stays before the faulted entry
		// (MatchTree.ConsumesFaultedMatch, and the frontier is persisted only by a pass that
		// completes), so once the cause is fixed and the Job executed again it resumes AT that
		// entry. The stop throws out of Execute, naming the Reaction, the entry and the Action.
		//
		// The report goes to the actor's IPuppeteerLogger, which is the console logger unless
		// the host installed another one, so it is delivered with or without a host logger.
		private bool ContinuesPastFaultedEntry =>
			mode == ReactionMode.Cue
			|| (actionType == ReactionActionType.Metadata && metadataKind == MetadataKind.Elide);

		// The actor this Reaction acts on stopped serving after a journal write failed. What
		// it refuses from then on is not the entry's fault, and its effect has not happened.
		internal bool ActorStopped => actorHandler.IsStopped;

		internal void OnEventFaulted(long entryId, int actionId, Exception ex)
		{
			ArgumentNullException.ThrowIfNull(ex);

			Exception cause = Misfire.Unwrap(ex);
			string causeText = $"{cause.GetType().FullName ?? cause.GetType().Name}: {cause.Message}";

			// Neither policy below applies to an entry the stopped actor refused: skipping it
			// would lose an effect that a crash at the same instant would not lose. The
			// position stays before the entry and the read stops here, so the Reaction of the
			// rebuilt actor resumes AT it, as after a restart.
			if (ActorStopped)
			{
				ReportFault(
					$"[Reaction '{Name}'] stopped at EntryId={entryId} (ActionId={actionId}): its actor stopped serving after a journal write failed. " +
					"Its position stays before this entry; the Reaction of the rebuilt actor resumes from it.", cause);
				throw actorHandler.StoppedRefusal();
			}

			// A definition fault reproduces on every entry, so an eliding Job does not continue
			// past it: that would leave the whole journal unelided behind a stream of reports.
			// A Cue still does, because a live Cue never stops.
			bool continues = mode == ReactionMode.Cue
				|| (ContinuesPastFaultedEntry && !ReactionDefinitionFault.Is(ex));

			if (continues)
			{
				if (entryId > lastProcessedEntryId) lastProcessedEntryId = entryId;

				string consequence = mode == ReactionMode.Cue
					? "whatever it would have done for this entry did not happen"
					: "the entry is left as it is in the journal (not elided)";
				ReportFault(
					$"[Reaction '{Name}'] skipped EntryId={entryId} (ActionId={actionId}): {causeText}. " +
					$"The {mode} continues past it; {consequence}, and it is not retried.", cause);
				return;
			}

			string stop =
				$"Reaction '{Name}' stopped at EntryId={entryId} (ActionId={actionId}): {causeText}. " +
				"Its checkpoint stays before this entry: fix the cause and execute the Reaction again to resume from it.";

			ReportFault($"[Reaction '{Name}'] {stop}", cause);
			try
			{
				Console.Error.WriteLine($"[Puppeteer REACTION STOPPED] {stop}");
			}
			catch (Exception)
			{
				// The console may be unavailable on the host; the logger already has the report.
			}

			// A pattern-authoring error keeps its type, so a caller that tells an authoring
			// mistake from a data fault still can; its message gains the stop's coordinates.
			if (cause is PatternCaptureException) throw new PatternCaptureException(stop);
			throw new LanguageException(stop);
		}

		// Reporting is part of handling the fault, never a second fault: a logger that throws
		// must not turn a reported skip into a dead loop.
		private void ReportFault(string message, Exception cause)
		{
			try
			{
				actorHandler.Logger.Error(message, cause);
			}
			catch (Exception)
			{
				System.Diagnostics.Debug.WriteLine(message);
			}
		}

		void DB.IActorEventJournalClient.ReplayEvent(DB.EventData eventData)
		{
			ReplayEvent(eventData);
		}

		// Reads are driven through ActorReactions, whose EndJournalReplay ends the pass.
		void DB.IActorEventJournalClient.EndJournalReplay(bool forcedToEnd)
		{
		}

		long DB.IActorEventJournalClient.GetLastProcessedEntryId(int followerId)
		{
			return 0;
		}

		// PHASE 5A-2: automatic retry of pending actions (detected > confirmed).
		private void RetryPendingActions(long reactionId, Dictionary<int, (long detected, long confirmed)> checkpointTuples)
		{
			ArgumentNullException.ThrowIfNull(checkpointTuples);

			if (actionType != ReactionActionType.Metadata || metadataKind != MetadataKind.Elide)
			{
				// Only the Metadata-Elide subtype (old MarkAsSkip) uses
				// transactional checkpoints with gap detection.
				return;
			}

			foreach (var kvp in checkpointTuples)
			{
				int seekLevel = kvp.Key;
				long detected = kvp.Value.detected;
				long confirmed = kvp.Value.confirmed;

				if (detected > confirmed)
				{
					// Gap detected: a match was detected and saved, but the action did not execute.
					System.Diagnostics.Debug.WriteLine($"[Reaction] Gap detected at seekLevel={seekLevel}: detected={detected}, confirmed={confirmed}");

					// In this simplified model, the gap indicates that PerformCommand failed.
					// The next rehydration will NOT re-encounter this match (events already elided),
					// so the gap is IRRECOVERABLE under this design.
					//
					// OPTION: log a critical error and keep going (do not block the flow).
					System.Diagnostics.Debug.WriteLine($"[Reaction] WARNING: Unrecoverable gap. Match was detected but action failed. Manual intervention may be required.");
					System.Diagnostics.Debug.WriteLine($"[Reaction] ReactionId={reactionId}, SeekLevel={seekLevel}, DetectedEntryId={detected}, ConfirmedEntryId={confirmed}");

					// FUTURE TODO: if we implement Solution 2 (Confirmation Queue),
					// here we would consult ReactionPendingActions and retry.
				}
				else if (detected == confirmed && detected > 0)
				{
					System.Diagnostics.Debug.WriteLine($"[Reaction] Checkpoint OK at seekLevel={seekLevel}: detected={detected}, confirmed={confirmed}");
				}
			}
		}
	}
}
