using Puppeteer.Attention;
using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.Follower;
using Puppeteer.EventSourcing.Interpreter;
using Puppeteer.EventSourcing.Interpreter.Formatters;
using Puppeteer.EventSourcing.Interpreter.Libraries;
using Puppeteer.EventSourcing.Playbill;
using Puppeteer.Tell;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing
{
	internal class ActorHandler : IActorEventJournalClient, IActorIntrospection
	{
		private readonly SymbolTable symbolTable;
		private readonly DomainLibraries libraries;
		internal Assembly[] LibraryAssemblies { get; }

		internal readonly ConcurrentParametersPool ParametersPool;
		internal readonly ConcurrentParsersPool ParsersPool;

		internal const int MAX_NORMAL_LOAD_POOL_SIZE = 250;

		private Diary dairy = null;

		// Test seam: exposes the journal so a test can observe the replication of a buffered
		// journal (pending count, replicated watermark, local high-water) and wait for it to
		// catch up before asserting. Production drives that catch-up through rehydration and
		// Distill, which drain the queue themselves.
		internal Diary Journal => dairy;

		private readonly Actor actor;

		// Execution-mode policy, owned by the handler because the handler IS the actor's
		// identity: one journal, one write lock, one Program cache. Several Actor faces can
		// share a single handler (the V1->V2 bridge reuses it), and they must not disagree
		// about the engine — AdjustCompilationMode mutates a cached Program in place and
		// ReleaseStatements drops its AST irreversibly, so two policies over one cache is a
		// race, not a preference. Production leaves this Automatic and lets the invocation
		// path pick the engine; the explicit values exist to pin the mode from the test
		// suite, which is why the Actor-side setter is not part of the published surface.
		private CompilationModePolicy compiledModePolicy = CompilationModePolicy.Automatic;

		internal CompilationModePolicy CompiledModePolicy
		{
			get => compiledModePolicy;
			set => compiledModePolicy = value;
		}

		// Iteration budget for one act, owned by the handler for the same reason as
		// the mode above: the act it bounds is the handler's, and every Actor face
		// sharing this handler must agree on it. The default is derived from the
		// measured cost of a turn (see ForEachRuntime); an actor whose repertoire
		// legitimately walks longer sequences raises it explicitly, and the raise is
		// a decision on the record rather than a limit nobody chose.
		private long maxForEachTurnsPerAct = Interpreter.Libraries.ForEachRuntime.DEFAULT_MAX_TURNS_PER_ACT;

		internal long MaxForEachTurnsPerAct
		{
			get => maxForEachTurnsPerAct;
			set
			{
				if (value <= 0) throw new LanguageException($"{nameof(MaxForEachTurnsPerAct)} {value} must be greater than 0: an act that may iterate nothing cannot run a 'foreach' at all.");
				maxForEachTurnsPerAct = value;
			}
		}

		private DateTime timeStamp;
		private DateTime dateOfLastActivity;

		private readonly Reactions reactions;

		private static readonly object myLock = new object();

		internal readonly string Name;

		internal ActorHandler(Actor actor, String name)
			: this(actor, name, Array.Empty<Assembly>())
		{
		}

		internal ActorHandler(Actor actor, string name, params Assembly[] libraryAssemblies)
		{
			ArgumentNullException.ThrowIfNull(actor);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);
			ArgumentNullException.ThrowIfNull(libraryAssemblies);

			// If the caller does not supply libraries, fall back to the actor's assembly (back-compat).
			// The idiomatic path is to pass the domain DLLs explicitly.
			LibraryAssemblies = libraryAssemblies.Length > 0
				? libraryAssemblies
				: new[] { actor.GetType().Assembly };

			libraries = DomainLibraries.GetOrLoad(LibraryAssemblies);

			symbolTable = new SymbolTable();
			symbolTable.ActorHandler = this;
			if (actor is ActorV1)
				symbolTable.SetVariable("ItIsThePresent", true, typeof(bool));
			this.Name = name;
			this.actor = actor;

			this.ParametersPool = new ConcurrentParametersPool(MAX_NORMAL_LOAD_POOL_SIZE);
			this.ParsersPool = new ConcurrentParsersPool(libraries, symbolTable, MAX_NORMAL_LOAD_POOL_SIZE);

			this.reactions = new Reactions(this);
		}

		internal SymbolTable SymbolTable { get { return symbolTable; } }

		internal DomainLibraries Libraries => libraries;

		// Per-actor logger (source-of-truth). The default ConsoleLogger is useful in
		// development: Error -> stderr, Debug -> stdout. The host injects its impl
		// (Serilog, MEL, NLog) via Actor.UseLogger(...). Each ActorHandler has
		// its own sink; two actors in the same process can have different
		// loggers without clobbering each other.
		private IPuppeteerLogger logger = new ConsoleLogger();
		public IPuppeteerLogger Logger => logger;
		internal void UseLogger(IPuppeteerLogger newLogger)
		{
			if (newLogger == null) throw new ArgumentNullException(nameof(newLogger));
			logger = newLogger;
		}

		// Transport for the cross-actor Tell primitive. Default null; the developer
		// configures it explicitly when the actor needs to participate in tells.
		// Plan 4 introduced the plumbing; Plan 5 wired outbound dispatch + journal;
		// Plan 6 (this one) auto-registers the ack handler on assignment so that
		// acks coming back from the receiver are journaled in this actor's log.
		// Single-assignment: setting a non-null Transport when one is already
		// configured throws — actors do not silently swap transports while live.
		private ITransport _transport;
		internal ITransport Transport
		{
			get => _transport;
			set
			{
				if (value != null && _transport != null && !ReferenceEquals(value, _transport))
				{
					throw new LanguageException("ActorHandler.Transport is already configured. Re-assigning a different transport while the actor is live would orphan in-flight tells. Build a new actor (or accept the same transport instance).");
				}
				if (value != null && !ReferenceEquals(value, _transport))
				{
					value.RegisterAckHandler(HandleAckEnvelope);
					// Plan 10: the failure handler is the non-delivery mirror of the
					// ack handler — the transport invokes it when it declares an
					// envelope dead (dead-letter / exhausted retries), and the actor
					// journals the non-delivery verdict through the same 1-writer path.
					value.RegisterFailureHandler(HandleTellFailure);
				}
				_transport = value;
			}
		}

		// ---- Attention mechanism (`remember`) ----
		//
		// The clock port. Default null; the host configures it (Actor.UseAttentionClock)
		// when the actor's repertoire arms commitments. On assignment the actor registers
		// itself as the wake handler, so the clock's knocks arrive at HandleWakeCall.
		// Single-assignment, exactly like Transport: swapping clocks under a live actor
		// would orphan the wakes the old one holds.
		private IAttentionClock _attentionClock;
		internal IAttentionClock AttentionClock
		{
			get => _attentionClock;
			set
			{
				if (value != null && _attentionClock != null && !ReferenceEquals(value, _attentionClock))
				{
					throw new LanguageException("ActorHandler.AttentionClock is already configured. Re-assigning a different clock while the actor is live would orphan pending commitments. Build a new actor (or accept the same clock instance).");
				}
				if (value != null && !ReferenceEquals(value, _attentionClock))
				{
					value.RegisterWakeHandler(HandleWakeCall);
				}
				_attentionClock = value;
				// The clock is usually configured AFTER the actor rehydrated (the storage
				// is wired in the constructor path, the clock by the host afterwards), so
				// the post-replay reconciliation found no clock to arm. Arm every pending
				// commitment the agenda holds now; re-scheduling is idempotent.
				if (value != null) ArmPendingCommitmentsFromAgenda();
			}
		}

		private void ArmPendingCommitmentsFromAgenda()
		{
			var pending = new List<Appointment>();
			attentionAgenda.ReadPending(pending);
			foreach (Appointment appointment in pending)
			{
				ScheduleNextWake(appointment);
			}
		}

		// The actor's own reading of the present when a knock arrives. The knock carries
		// no time, so this is the only clock the mechanism ever consults: production reads
		// the wall clock, tests pin it. A test seam parallel to OutboxRelay.SetOutboxStorage.
		internal Func<DateTime> AttentionNow = () => DateTime.Now;

		// The pending commitments of THIS incarnation. Never persisted and never shared
		// with another incarnation: a rebuilt actor starts empty and RearmPendingAppointments
		// refills it from the journal it replayed.
		private readonly AttentionAgenda attentionAgenda = new AttentionAgenda();
		internal AttentionAgenda AttentionAgenda => attentionAgenda;

		// Post-commit drain of the commitments armed by the command that just journaled.
		// Runs OUTSIDE the write lock and after the entry is durable, so the sentence that
		// arms the commitment exists before the clock is asked anything — the order the
		// tell drain keeps. The row enters the agenda first and the clock is asked second:
		// a crash between the two costs a re-arm on the next rehydration, never a
		// commitment, because the arming act itself is what replay rebuilds the row from.
		private void DrainPendingArmings()
		{
			if (symbolTable.PendingArmingCount == 0) return;
			while (symbolTable.TryDequeuePendingArming(out Appointment appointment))
			{
				attentionAgenda.Upsert(appointment);
				ScheduleNextWake(appointment);
			}
		}

		// Hand the clock the next activation's wait, in the actor's own frame: the
		// scheduled instant comes from the closed-form schedule, the present from the
		// actor's clock, and only their difference — a duration — crosses the port.
		private void ScheduleNextWake(Appointment appointment)
		{
			IAttentionClock clock = _attentionClock;
			if (clock == null) return;
			if (!appointment.IsPending) return;
			DateTime scheduledFor = appointment.ScheduledFor(appointment.AttemptsDone + 1);
			TimeSpan delay = scheduledFor - AttentionNow();
			if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
			clock.ScheduleWake(Name, appointment.AppointmentId, delay);
		}

		// The knock. It is contentless — the clock says "wake" and the actor reads its
		// own Now to decide. Early: not due yet, re-arm and write nothing (adjusting a
		// cache is not an act). Due: gate on the until/while condition; if it closes the
		// commitment, journal the terminal sentence; otherwise perform the body as an
		// ordinary command carrying attempt/attempts/armedEntryId/scheduledFor — a real,
		// journaled look — and arm the next one. Orphan and duplicate knocks are ignored.
		// The clock can therefore make the actor late, never wrong: correctness lives in
		// the journal and in this gate, liveness alone lives in the clock.
		//
		// A stopped actor ignores its knocks: no attempt is counted and nothing is
		// re-armed, since this agenda dies with the instance and the rebuilt actor re-arms
		// its commitments from the journal (RearmPendingAppointments). A stop that lands
		// while a knock is being handled ends that knock the same way, without throwing
		// into the clock's thread.
		private void HandleWakeCall(WakeCall call)
		{
			if (IsStopped) return;
			try
			{
				HandleWakeCallServing(call);
			}
			catch (ActorStoppedException)
			{
			}
		}

		private void HandleWakeCallServing(WakeCall call)
		{
			if (!string.Equals(call.ActorName, Name, StringComparison.Ordinal)) return;
			if (!attentionAgenda.TryGet(call.AppointmentId, out Appointment appointment)) return;
			if (!appointment.Settled && symbolTable.IsAppointmentSettled(appointment.AppointmentId))
			{
				appointment.Settled = true;
				attentionAgenda.Upsert(appointment);
			}
			if (!appointment.IsPending) return;

			int attempt = appointment.AttemptsDone + 1;
			DateTime scheduledFor = appointment.ScheduledFor(attempt);
			DateTime now = AttentionNow();
			if (now < scheduledFor)
			{
				_attentionClock?.ScheduleWake(Name, appointment.AppointmentId, scheduledFor - now);
				return;
			}

			if (appointment.ConditionKind != AttentionConditionKind.None)
			{
				bool holds = EvaluateAttentionCondition(appointment);
				bool closes = appointment.ConditionKind == AttentionConditionKind.Until ? holds : !holds;
				if (closes)
				{
					SettleAppointment(appointment, now);
					return;
				}
			}

			Parameters arguments = BuildActivationArguments(appointment, attempt, scheduledFor);
			SymbolTable previousActivation = symbolTable.EnterAttentionActivation();
			try
			{
				PerformCmd(appointment.BodyText, arguments, now);
			}
			catch (ActorStoppedException)
			{
				throw;
			}
			catch (Exception activationFailure)
			{
				// A body that misfires is still a look: the enact path journaled the
				// attempt as one self-contained entry (or refused it with none), and a
				// domain failure must not hang the clock. Reported, never rethrown.
				logger.Error($"Attention: activation {attempt}/{appointment.Times} of commitment #{appointment.AppointmentId} on actor '{Name}' failed.", activationFailure);
			}
			finally
			{
				SymbolTable.ExitAttentionActivation(previousActivation);
			}

			appointment.AttemptsDone = attempt;
			attentionAgenda.Upsert(appointment);
			if (appointment.IsPending)
			{
				ScheduleNextWake(appointment);
			}
			else
			{
				EvictAttentionBodyIfUnreferenced(appointment);
			}
		}

		// The until/while predicate is evaluated as a check under the read lock:
		// `check(<condition>) error 'attention';` is blocked exactly when the condition
		// is false. Nothing is journaled here — the look that follows, or the settling
		// sentence, is what leaves the trace. The predicate reads the actor's own state
		// and the values frozen at arming; between actors there is speech, not
		// perception, so it cannot read another actor's.
		private bool EvaluateAttentionCondition(Appointment appointment)
		{
			string checkScript = $"check({appointment.ConditionText}) error 'attention';";
			Parameters arguments = RebuildFrozenArguments(appointment);
			PerformChk(checkScript, arguments, out bool blocked);
			return !blocked;
		}

		// Journal the commitment's terminal sentence, `remember settled @appointmentId;`.
		// The gate lets RememberSettledStatement.Execute accept the mechanism's own
		// emission while still refusing a script that tries to forge one.
		//
		// The id travels as an ARGUMENT, never interpolated into the text. Interpolating
		// it was the engine doing what it forbids its authors to do: a different script
		// string per commitment, so a new Action minted for every settlement — or, with no
		// user parameter at all, a literal Script, which the matcher skips outright. One
		// constant sentence means one ActionId, minted the first time an actor settles
		// anything and reused forever after, and an entry a Reaction can observe.
		private void SettleAppointment(Appointment appointment, DateTime now)
		{
			Parameters parameters = ParametersPool.Rent();
			parameters[Parameter.In, AttentionParameters.SettledAppointmentId, typeof(long)] = appointment.AppointmentId;
			SymbolTable previousSettling = symbolTable.EnterAttentionSettling();
			try
			{
				PerformCmd($"remember settled @{AttentionParameters.SettledAppointmentId};", parameters, now);
			}
			finally
			{
				SymbolTable.ExitAttentionSettling(previousSettling);
				ParametersPool.Return(parameters);
			}
			appointment.Settled = true;
			attentionAgenda.Upsert(appointment);
			_attentionClock?.CancelWake(Name, appointment.AppointmentId);
			EvictAttentionBodyIfUnreferenced(appointment);
		}

		// The values frozen at arming, rebuilt through the parameter plane's own reader —
		// the same header/blob pair a `define action` row round-trips.
		private static Parameters RebuildFrozenArguments(Appointment appointment)
		{
			Parameters arguments = new Parameters(Parameters.CanonicalDeclarationsToParametersString(appointment.FrozenDeclarations));
			arguments.LoadArguments(appointment.FrozenArguments);
			return arguments;
		}

		// Frozen values plus the mechanism's bookkeeping. Each activation is
		// self-contained: which attempt, of how many, of which commitment, due when.
		private static Parameters BuildActivationArguments(Appointment appointment, int attempt, DateTime scheduledFor)
		{
			Parameters arguments = RebuildFrozenArguments(appointment);
			arguments[Parameter.In, AttentionParameters.Attempt, typeof(int)] = attempt;
			arguments[Parameter.In, AttentionParameters.Attempts, typeof(int)] = appointment.Times;
			arguments[Parameter.In, AttentionParameters.ArmedEntryId, typeof(long)] = appointment.AppointmentId;
			arguments[Parameter.In, AttentionParameters.ScheduledFor, typeof(DateTime)] = scheduledFor;
			return arguments;
		}

		// An activation carries its commitment and attempt number in its arguments. Its
		// entry is noted as a member of the commitment's group, live and on replay. On
		// replay the attempt is noted too, so the post-rehydration reconciliation knows
		// how far each schedule had advanced when the journal ends. Called from Perform.
		private void NoteActivation(long entryId, Parameters parameters)
		{
			object armed = parameters[AttentionParameters.ArmedEntryId].GetValue();
			object attempt = parameters[AttentionParameters.Attempt].GetValue();
			if (armed is long armedEntryId && attempt is int attemptNumber && armedEntryId > 0 && attemptNumber > 0)
			{
				if (entryId > 0) attentionAgenda.NoteMember(armedEntryId, entryId);
				if (symbolTable.RecoveringState) symbolTable.NoteReplayedAttempt(armedEntryId, attemptNumber);
			}
		}

		// Elision is the assembler's declaration and the substrate carries it out without
		// judging it, with one exception: it never splits a commitment. Replay rebuilds a
		// commitment from its whole group (AttentionAgenda), so eliding part of it changes
		// what the rebuilt subject does: without some activations it performs those
		// attempts again, without the arming act its activations are orphaned and a
		// pending commitment is silently lost, and without the settling sentence a closed
		// commitment comes back. An elision that touches a commitment must therefore cover
		// all of it (entries already elided count), and the commitment must be over: a
		// pending one is still growing, and its arming act is what keeps it alive across
		// a rebuild. A violating elision is refused whole, before anything is marked. The
		// substrate does not extend it to the rest of the group either: which entries to
		// elide is the assembler's decision, not the engine's.
		internal void RequireElisionKeepsCommitmentsWhole(long[] entryIds, EventElisionStorage elisionStorage)
		{
			ArgumentNullException.ThrowIfNull(entryIds);
			ArgumentNullException.ThrowIfNull(elisionStorage);
			if (entryIds.Length == 0 || !attentionAgenda.HasCommitments) return;

			var touched = new List<long>();
			foreach (long entryId in entryIds)
			{
				attentionAgenda.ReadCommitmentsOf(entryId, touched);
			}
			if (touched.Count == 0) return;

			var batch = new HashSet<long>(entryIds);
			var group = new List<long>();
			var missing = new List<long>();
			foreach (long appointmentId in touched)
			{
				if (!attentionAgenda.IsOver(appointmentId))
				{
					throw new LanguageException($"Elision refused on actor '{Name}': it touches commitment #{appointmentId} (the 'remember' armed at entry {appointmentId}), which is still pending. A pending commitment cannot be elided: replay rebuilds it from its arming act, its activations and its settling sentence. Nothing was elided.");
				}

				group.Clear();
				missing.Clear();
				attentionAgenda.ReadEntriesOf(appointmentId, group);
				foreach (long member in group)
				{
					if (!batch.Contains(member) && !elisionStorage.IsEventElided(member)) missing.Add(member);
				}
				if (missing.Count > 0)
				{
					throw new LanguageException($"Elision refused on actor '{Name}': it would split commitment #{appointmentId} (the 'remember' armed at entry {appointmentId}). Its entries [{string.Join(", ", group)}] are elided together or not at all, and [{string.Join(", ", missing)}] are neither in this elision nor already elided. Nothing was elided.");
				}
			}
		}

		// Post-rehydration reconciliation. Replay re-applied every arming act, every
		// activation and every settling sentence into the SymbolTable's recovered set;
		// here the pending commitments are rebuilt in the agenda and the clock is
		// armed once for each — including those whose due time passed while the actor was
		// down, which knock at once (delay zero) and fire in order. The substrate reports
		// exactly what lapsed; what to do about it is the body's own business.
		internal void RearmPendingAppointments()
		{
			IReadOnlyList<Appointment> recovered = symbolTable.CollectRecoveredAppointments();
			symbolTable.ClearRecoveredArmings();
			if (recovered.Count == 0) return;
			foreach (Appointment appointment in recovered)
			{
				attentionAgenda.Upsert(appointment);
				if (appointment.IsPending) ScheduleNextWake(appointment);
			}
		}

		// A commitment's body is the first verb in the system born with an expiry. Every
		// domain verb is potentially eternal — the repertoire is standing — so the command
		// cache never needed eviction; this one does. The body leaves the cache only when
		// NO pending commitment still shares it (#j identifies the body, not the
		// commitment). Eviction touches memory alone: the Define stays in the journal, so
		// a later identical body is minted again from the journal's own record.
		private void EvictAttentionBodyIfUnreferenced(Appointment appointment)
		{
			var pending = new List<Appointment>();
			attentionAgenda.ReadPending(pending);
			foreach (Appointment other in pending)
			{
				if (other.AppointmentId != appointment.AppointmentId
					&& string.Equals(other.BodyText, appointment.BodyText, StringComparison.Ordinal))
				{
					return;
				}
			}
			_attentionClock?.CancelWake(Name, appointment.AppointmentId);
			rwLock.EnterWriteLock();
			try
			{
				actionCommands.RemoveByScript(appointment.BodyText);
			}
			finally
			{
				rwLock.ExitWriteLock();
			}
		}

		// Ephemeral push channel (Paper 9 / OutputTarget). When set, the
		// projection a `Program.Emit` Reaction produces — the document
		// PerformEmit would otherwise discard — is delivered to this sink at the
		// close of the emit. Null = pull-only (today's behavior, untouched). The
		// sink receives the single immutable ToString, NEVER the pooled Output
		// buffer (rule that avoids the ExecutionOutput double-return corruption).
		// This is the ephemeral channel; the durable counterpart is the Outbox
		// Reaction plane. Assembly-agnostic: configured via StageManagerHook.SetOutputTarget,
		// exposed identically on every Choreography assembly (Performance / Ensemble
		// / StageManagerV2). It is handler-scoped (not AsyncLocal) because Reactions run
		// out-of-band on their own threads, where an AsyncLocal set by a request
		// flow would not reach.
		private IOutputSink outputTarget;
		// Formatter for the push channel (TOON by default — compact, line-
		// autonomous on the wire). Installed for the emit only, since the
		// AsyncLocal FormatterContext does not flow to the Reaction's thread.
		// Null defers to the FormatterContext default (JSON).
		private IOutputFormatter outputTargetFormatter;

		internal IOutputSink OutputTarget
		{
			get => outputTarget;
			set => outputTarget = value;
		}

		internal IOutputFormatter OutputTargetFormatter
		{
			get => outputTargetFormatter;
			set => outputTargetFormatter = value;
		}

		// Tell-only-in-Reaction-Action enforcement. Cross-actor `tell` is a
		// consequence of an intra-actor event observed by a Reaction, not a
		// command/query primitive. The flag is raised while a Reaction's
		// .Do(...) Action body executes; TellStatement.Execute throws
		// LanguageException when the flag is down. Set/cleared by Reaction
		// runtime via EnterReactionActionScope / ExitReactionActionScope; user
		// code never touches it.
		private bool inReactionAction;
		internal bool InReactionAction => inReactionAction;
		internal void EnterReactionActionScope() { inReactionAction = true; }
		internal void ExitReactionActionScope() { inReactionAction = false; }

		// Follower mode: only the primary has authority to write to the canonical
		// journal (1-writer invariant). When this flag is on, the Reactions'
		// Tell terminators DO execute (they build the envelope and enqueue
		// it into PendingTells) and the envelope IS dispatched via Transport
		// after releasing the lock — but the `tell ...` entry is NOT written to the
		// actor's shared journal. Set by Performance.Start(asFollower:true) before
		// starting the Cued reactions; the primary leaves it false (default) and
		// journals normally.
		//
		// Stage 2 (dispatch-without-journaling) implemented: the write gate
		// lives in ExecuteCommandWithWriteLock (writeNewEntry=false when
		// SuppressReactionJournaling && InReactionAction), not in TellStatement.
		internal bool SuppressReactionJournaling { get; set; }

		// Provider of the live role for the ReactionActivation gate
		// (DirectorOnly / CastOnly / Company). Default: the actor acts as
		// director/primary — a standalone actor (without Stage or Performance) is
		// the only writer of itself, so it runs DirectorOnly + Company and
		// never CastOnly. Choreography overrides it with the live role: the P2P
		// Stage passes () => IsDirector; the Theater Performance () => !isFollower
		// (changes at the handover). It is consulted on each Reaction.Execute so
		// a replicated fan-out does not re-fire the reaction on the wrong node.
		private Func<bool> actingAsDirectorProvider = () => true;
		internal bool IsActingAsDirector => actingAsDirectorProvider();
		internal void SetActingAsDirectorProvider(Func<bool> provider)
		{
			ArgumentNullException.ThrowIfNull(provider);
			actingAsDirectorProvider = provider;
		}

		// A director-role host (a Theater PerformanceV2) forbids CastOnly reactions.
		// A CastOnly reaction only ever fires on a Cast/follower node
		// (ActivationAllowsRole returns !isActingAsDirector); on a host whose
		// steady-state role is director it would be a SILENT no-op — it never fires
		// and no error is raised. The host raises this flag so a `.CastOnly()`
		// declaration throws a LanguageException EAGERLY at CreateReaction time
		// instead of silently never firing. The core builder cannot enforce this
		// (it has no host context: the role is provided at runtime via
		// SetActingAsDirectorProvider). A genuine Cast/follower node in a real
		// replication topology (the P2P Stage) never raises it, so it can still
		// declare `.CastOnly()`.
		internal bool ForbidsCastOnlyActivation { get; set; }

		// Transient check from a Causation.Continue(check:, ...). It is NOT evaluated
		// here (the origin would always satisfy it); it is baked into the TellEnvelope.Check
		// that TellStatement.Execute builds during the body's PerformCmd, so that
		// the RECEIVER runs it as a CheckThenCommand. Set/cleared by
		// ExecuteCausation; read by TellStatement via SymbolTable.
		internal string CausationTellCheck
		{
			get => symbolTable.CurrentCausationCheck;
			set => symbolTable.CurrentCausationCheck = value;
		}

		// Causal provenance of the Reaction body currently running: the id of the
		// triggering journal entry and the Reaction's name. TellStatement stamps them
		// onto the TellEnvelope so the utterance carries an explicit back-reference to
		// the act that caused it. Set/cleared by ExecuteCausation around the body's
		// PerformCmd; read by TellStatement via SymbolTable. Mirrors CausationTellCheck.
		internal string CausationTellCausalEventId
		{
			get => symbolTable.CurrentCausationCausalEventId;
			set => symbolTable.CurrentCausationCausalEventId = value;
		}

		internal string CausationTellReactionName
		{
			get => symbolTable.CurrentCausationReactionName;
			set => symbolTable.CurrentCausationReactionName = value;
		}

		// Trajectory-index event routing. When on, Reaction.ReplayEvent routes each event
		// only to the Seek levels its ActionId can structurally satisfy (and that have a
		// live predecessor cursor), instead of attempting every level. A pure performance
		// path — it prunes only provably-failing attempts, so results are identical to the
		// naive full-level scan (parity is green across the whole suite in both modes).
		// Default ON. It can be disabled process-wide via PUPPETEER_REACTION_ROUTING=0
		// (a kill-switch that restores the full-level scan); per-actor code (and tests) may
		// still override per instance.
		private static readonly bool ReactionEventRoutingDefault = ReadRoutingDefaultFromEnvironment();
		internal bool ReactionEventRoutingEnabled { get; set; } = ReactionEventRoutingDefault;

		private static bool ReadRoutingDefaultFromEnvironment()
		{
			string v = Environment.GetEnvironmentVariable("PUPPETEER_REACTION_ROUTING");
			// Explicit opt-out only; absent or any other value keeps the ON default.
			bool optOut = string.Equals(v, "0", StringComparison.Ordinal)
				|| string.Equals(v, "false", StringComparison.OrdinalIgnoreCase);
			return !optOut;
		}

		// Accessor for the Actor wrapping this handler. Used by the SymbolTable to
		// derive the domain's replay signal from RecoveringState (the flag exists on
		// the ActorV1 plane only, so the derivation needs the actor's family).
		internal Actor Actor => actor;

		// Sentinel reaction id used when the framework emits MarkEventsAsElided
		// for the tell+ack pair. The elision API requires reactionId > 0; real
		// Reaction ids grow from 1 incrementally, so we pick int.MaxValue as a
		// framework-reserved sentinel. A repo with billions of Reactions per
		// actor would have to revisit this; until then it is safely distinct
		// from any real reaction id. Plan 6 (A) of the Tell primitive roadmap.
		internal const int TELL_PAIR_ELISION_REACTION_ID = int.MaxValue;

		// Plan 6: ack ingestion. Invoked by the configured ITransport when an ack
		// is delivered from the receiver. Validates correlation against the tell
		// dedup tables, rejects orphans (no matching tell ever sent) and
		// duplicates (this envelope.Id was already acked), and journals the ack
		// sentence on the actor's own log under a fresh entry id. Acquires the
		// actor's write lock manually — there is no PerformCmd around this
		// callback, so the lock has to be taken explicitly.
		//
		// Plan 6 (A) extension: when the originating tell entry was a "single-tell
		// entry" (its script contained exactly one TellStatement), the framework
		// emits MarkEventsAsElided on the {tell, ack} pair so the journal stays
		// dense in steady state. Multi-statement entries are NOT elided —
		// MarkEventsAsElided is entry-coarse and would discard non-tell siblings.
		internal void HandleAckEnvelope(AckEnvelope envelope)
		{
			if (string.IsNullOrEmpty(envelope.Id))
			{
				Debug.WriteLine($"[Tell.Ack] rejected ack with empty envelope.Id from {envelope.Addressee}({envelope.AddresseeInstanceId}) — transport contract requires the originating tell id to round-trip.");
				return;
			}

			if (!symbolTable.IsTellEnvelopeIdKnown(envelope.Id))
			{
				Debug.WriteLine($"[Tell.Ack] orphan ack '{envelope.Id}' from {envelope.Addressee}({envelope.AddresseeInstanceId}) — no matching tell was ever sent from this actor. Likely transport bug or split-brain restart.");
				return;
			}

			if (symbolTable.IsTellEnvelopeIdAcked(envelope.Id))
			{
				Debug.WriteLine($"[Tell.Ack] duplicate ack '{envelope.Id}' from {envelope.Addressee}({envelope.AddresseeInstanceId}) — already acked previously.");
				return;
			}

			// Without a Diary the ack survives only in memory: there is no journal to
			// perform against, so the dedup set is updated directly.
			if (dairy == null)
			{
				symbolTable.MarkTellEnvelopeIdAcked(envelope.Id);
				return;
			}

			// The sentence is performed, not written: one canonical text with the values as
			// arguments, so the actor mints its ack Action once and every ack after that is
			// an invocation of it — read through this entry's arguments like any other act,
			// instead of lifted as literals out of a Script the matcher only sees through a
			// carve-out. Marking the envelope acked and eliding the {tell, ack} pair now
			// happen inside DeliveredStatement, which is also what replay runs.
			//
			// The duplicate check above is outside any lock, so two acks for the same
			// envelope arriving at once could both pass it. That is the transport's own
			// at-least-once shape, and it is harmless here: a second ack sentence replays
			// to the same state, since marking an envelope acked is idempotent.
			Parameters parameters = ParametersPool.Rent();
			parameters[Parameter.In, DeliveredParameters.EnvelopeId, typeof(string)] = envelope.Id;
			parameters[Parameter.In, DeliveredParameters.Addressee, typeof(string)] = envelope.Addressee;
			if (!string.IsNullOrEmpty(envelope.AddresseeInstanceId))
			{
				parameters[Parameter.In, DeliveredParameters.AddresseeInstance, typeof(string)] = envelope.AddresseeInstanceId;
			}

			SymbolTable previousIngestion = symbolTable.EnterDeliveredIngestion();
			try
			{
				PerformCmd(RenderDeliveredSentence(envelope), parameters, DateTime.Now);
			}
			finally
			{
				SymbolTable.ExitDeliveredIngestion(previousIngestion);
				ParametersPool.Return(parameters);
			}
		}

		// The canonical ack sentence: one text for every ack, the values as arguments.
		internal static class DeliveredParameters
		{
			internal const string EnvelopeId = "envelopeId";
			internal const string Addressee = "addressee";
			internal const string AddresseeInstance = "addresseeInstance";
		}

		// Plan 6 (A) replay-path hook: invoked from DeliveredStatement.Execute when
		// the journal replays an ack whose live MarkEventsAsElided call may have
		// been interrupted before writing the elision marker. Re-emits the
		// elision so storage converges on the elided state regardless of when
		// the interruption happened. Idempotent.
		//
		// A tell uttered by an activation of a commitment is not elided: its entry is a
		// member of the commitment's group, and eliding it alone would make a rebuilt
		// subject perform that attempt again (RequireElisionKeepsCommitmentsWhole). This
		// elision is the substrate's own, not a declaration of the assembler, so it is
		// withheld rather than refused; the pair simply stays in the journal.
		internal void TryEmitTellPairElision(long tellEntryId, long ackEntryId)
		{
			EventElisionStorage elisionStorage = dairy?.Storage?.EventElisionStorage;
			if (elisionStorage == null) return;
			if (attentionAgenda.HasCommitments)
			{
				var commitments = new List<long>(1);
				attentionAgenda.ReadCommitmentsOf(tellEntryId, commitments);
				if (commitments.Count > 0) return;
			}
			// Recomputable: the pair is already in the journal, and replaying the ack
			// emits this marker again if a crash loses it.
			elisionStorage.MarkRecomputableEventsAsElided(
				new long[] { tellEntryId, ackEntryId },
				TELL_PAIR_ELISION_REACTION_ID,
				DateTime.Now);
		}

		// Tell pairs whose ack entry is being journaled by the command in progress. They
		// are elided once that entry is written (RunPostCommitHousekeeping) and dropped if
		// the command fails. Touched only under the write lock.
		private readonly List<(long TellEntryId, long AckEntryId)> deferredTellPairElisions = new List<(long, long)>(1);

		internal void DeferTellPairElision(long tellEntryId, long ackEntryId)
		{
			deferredTellPairElisions.Add((tellEntryId, ackEntryId));
		}

		private void EmitDeferredTellPairElisions(long ackEntryId)
		{
			for (int i = deferredTellPairElisions.Count - 1; i >= 0; i--)
			{
				(long tellEntryId, long deferredAckEntryId) = deferredTellPairElisions[i];
				if (deferredAckEntryId != ackEntryId) continue;
				deferredTellPairElisions.RemoveAt(i);
				TryEmitTellPairElision(tellEntryId, deferredAckEntryId);
			}
		}

		private void DiscardDeferredTellPairElisions(long ackEntryId)
		{
			deferredTellPairElisions.RemoveAll(pair => pair.AckEntryId == ackEntryId);
		}

		// Render the canonical ack sentence:
		//   `delivered '<id>' to <Addressee>('<instanceId>');`  (instance named), or
		//   `delivered '<id>' to <Addressee>;`                  (role only)
		// — same shape DeliveredStatement.Write produces, kept in lockstep so that the
		// journal and live-emitted entries are indistinguishable.
		private static string RenderDeliveredSentence(AckEnvelope envelope)
		{
			StringBuilder sb = new StringBuilder(64);
			sb.Append("delivered @").Append(DeliveredParameters.EnvelopeId);
			sb.Append(" to @").Append(DeliveredParameters.Addressee);
			if (!string.IsNullOrEmpty(envelope.AddresseeInstanceId))
			{
				sb.Append("(@").Append(DeliveredParameters.AddresseeInstance).Append(")");
			}
			sb.Append(";");
			return sb.ToString();
		}

		// Plan 10 of the Tell primitive roadmap: non-delivery ingestion — the
		// failure-side mirror of HandleAckEnvelope. Invoked by the configured
		// ITransport (by declaration: a dead-letter / exhausted-retries callback)
		// or by the post-rehydration recovery pass (by citation). Records the
		// TERMINAL non-delivery verdict on the actor's own journal so the log
		// becomes self-sufficient about the FATE of the tell, not just its
		// issuance. Acquires the write lock manually — there is no PerformCmd
		// around this callback. The verdict is NOT pair-elided: unlike a completed
		// ack round-trip, a non-delivery is a fact worth keeping visible in the log.
		internal void HandleTellFailure(TellFailure failure)
		{
			if (string.IsNullOrEmpty(failure.Id))
			{
				Debug.WriteLine($"[Tell.Failure] rejected non-acknowledgement with empty envelope.Id (witness '{failure.Witness}') — the originating tell id must round-trip.");
				return;
			}

			if (!symbolTable.IsTellEnvelopeIdKnown(failure.Id))
			{
				Debug.WriteLine($"[Tell.Failure] orphan non-acknowledgement '{failure.Id}' (witness '{failure.Witness}') — no matching tell was ever sent from this actor. Likely transport bug or split-brain restart.");
				return;
			}

			// Terminal-fate precedence: an envelope already acked is delivered, so a
			// later failure report is stale. The rule is enforced again inside the
			// sentence, which is what makes it hold on replay too.
			if (symbolTable.IsTellEnvelopeIdAcked(failure.Id))
			{
				Debug.WriteLine($"[Tell.Failure] stale non-acknowledgement '{failure.Id}' (witness '{failure.Witness}') - already acked; delivered wins.");
				return;
			}

			if (symbolTable.IsTellEnvelopeIdUndelivered(failure.Id))
			{
				Debug.WriteLine($"[Tell.Failure] duplicate non-acknowledgement '{failure.Id}' (witness '{failure.Witness}') - already recorded.");
				return;
			}

			// The verdict is LOGICAL: it names the addressee A did not hear from, never
			// the transport. The witness (which broker testified) is provenance for
			// telemetry only - logged here, never journaled.
			if (!string.IsNullOrEmpty(failure.Witness))
			{
				Debug.WriteLine($"[Tell.Failure] non-acknowledgement '{failure.Id}' for addressee '{failure.Addressee}' testified by '{failure.Witness}'{(string.IsNullOrEmpty(failure.Reason) ? string.Empty : $" ({failure.Reason})")}.");
			}

			// Without a Diary the verdict survives only in memory: there is no journal to
			// perform against, so the terminal-fate set is updated directly.
			if (dairy == null)
			{
				symbolTable.MarkTellEnvelopeIdUndelivered(failure.Id);
				return;
			}

			// The verdict is performed, not written: one canonical text with the values as
			// arguments, so the actor mints this Action once and every verdict after that is
			// an invocation of it. Recording the terminal fate now happens inside
			// UndeliveredStatement, which is also what replay runs, so the live and
			// replay paths cannot drift. PerformCmd takes the write lock.
			//
			// The checks above are outside any lock, so two failure reports for one envelope
			// could both pass them. That is harmless: a second verdict sentence replays to
			// the same state, since recording a terminal fate is idempotent.
			Parameters parameters = ParametersPool.Rent();
			parameters[Parameter.In, UndeliveredParameters.EnvelopeId, typeof(string)] = failure.Id;
			parameters[Parameter.In, UndeliveredParameters.Addressee, typeof(string)] = string.IsNullOrEmpty(failure.Addressee) ? UNKNOWN_ADDRESSEE : failure.Addressee;

			SymbolTable previousIngestion = symbolTable.EnterUndeliveredIngestion();
			try
			{
				PerformCmd(RenderUndeliveredSentence(), parameters, DateTime.Now);
			}
			finally
			{
				SymbolTable.ExitUndeliveredIngestion(previousIngestion);
				ParametersPool.Return(parameters);
			}
		}

		// The addressee A could not name. The verdict still has to say who it did not
		// hear from, so a missing role becomes this rather than an empty argument.
		private const string UNKNOWN_ADDRESSEE = "Unknown";

		// The canonical non-delivery sentence: one text for every verdict, the values as
		// arguments. Same shape UndeliveredStatement.Write produces, kept in
		// lockstep so the journal and live-emitted entries are indistinguishable. No
		// transport name appears: A asserts only what it observed, the absence of an
		// acknowledgement from the addressee.
		internal static class UndeliveredParameters
		{
			internal const string EnvelopeId = "envelopeId";
			internal const string Addressee = "addressee";
		}

		private static string RenderUndeliveredSentence()
		{
			return "undelivered @" + UndeliveredParameters.EnvelopeId
				+ " to @" + UndeliveredParameters.Addressee + ";";
		}

		// Plan 10 of the Tell primitive roadmap: post-rehydration tell-fate
		// recovery. Closes the crash window between a tell's journal commit and its
		// post-commit dispatch: if the actor died in that window, the in-memory
		// envelope was lost, so the tell is journaled as issued yet never
		// dispatched, never acked, and — without this pass — unrecoverable.
		//
		// After replay reconstructs the dedup state, the set of PENDING tells
		// (issued, neither acked nor not-delivered) is read back from the journal.
		// For each, the transport TESTIFIES the envelope's fate (by citation) and
		// the journal records the verdict:
		//   - Delivered: only our ack was lost -> journal the ack (existing path).
		//   - Failed:    journal a non-delivery verdict with the transport as witness.
		//   - InFlight:  leave pending — the transport still owns it and will settle
		//                it later through its ack / failure handler.
		//
		// This runs OUTSIDE the rehydration write lock and after RecoveringState has
		// been cleared, so it is a deliberate post-rehydration action — not part of
		// the replay (replay must never re-emit live messages). The verdicts it
		// journals (ack / non-delivery) replay into terminal dedup state on any
		// subsequent rehydration, so the transport is cited at most once per tell.
		internal void RecoverPendingTells()
		{
			ITransport transport = _transport;
			if (transport == null) return; // No delivery authority to testify.
			if (dairy == null) return;     // No journal to record the verdict into.

			IReadOnlyList<(string EnvelopeId, TellRecoveryInfo Info)> pending = symbolTable.CollectPendingTellRecoveries();
			if (pending.Count == 0) return;

			foreach ((string envelopeId, TellRecoveryInfo info) in pending)
			{
				TellFate fate;
				try
				{
					fate = transport.GetFateAsync(envelopeId).GetAwaiter().GetResult();
				}
				catch (Exception e)
				{
					// Testimony unavailable (transport unreachable, etc.) — leave the
					// tell pending; a future declaration callback can still settle it.
					Debug.WriteLine($"[Tell.Recovery] could not obtain fate for '{envelopeId}' (addressee '{info.Addressee}'): {e.GetType().Name}: {e.Message}. Leaving pending.");
					continue;
				}

				switch (fate)
				{
					case TellFate.Delivered:
						// Only the ack round-trip was lost. Journal the ack through the
						// same single-writer path a live ack uses.
						HandleAckEnvelope(new AckEnvelope(envelopeId, info.Addressee, info.AddresseeInstanceId));
						break;
					case TellFate.Failed:
						HandleTellFailure(new TellFailure(envelopeId, info.Addressee));
						break;
					case TellFate.InFlight:
					default:
						// Leave pending — the transport retains ownership of delivery.
						break;
				}
			}
		}

		internal DateTime DateOfLastActivity
		{
			get
			{
				if (dairy == null) return DateTime.MinValue;
				return dairy.DateOfLastActivity;
			}
		}

		public ActorFollower CreateFollower(int followerId)
		{
			ActorFollower result = ActorFollower.CreateFollowerWithActor(this.actor, followerId);
			return result;
		}

		public ActorFollower CreateFollowerWithoutActor(int followerId)
		{
			ActorFollower result = ActorFollower.CreateFollowerWithoutActor(this.actor, followerId);
			return result;
		}

		internal DateTime CurrentTimeStamp
		{
			get
			{
				return this.timeStamp;
			}
		}

		internal Reactions Reactions => reactions;

		// Paper 5 / Materialize v2 — Phase 0. Sub-namespace to administer the actor's
		// destinations. The instance is materialized lazily on first access; the
		// concrete storage is obtained from the Diary via TryGetMaterializationCheckpointStorage()
		// and therefore requires EventSourcingStorage configured first (consistent with
		// how Reactions needs SetDairyStorage after EventSourcingStorage).
		private Materialization materialization;
		internal Materialization Materialization => materialization ??= new Materialization(this);

		// Journal-outbox emit — delivery side. Lazy like Materialization; resolves
		// the diary's OutboxStorage through TryGetDiaryStorage, so it needs
		// EventSourcingStorage configured first. See notes/reactions-outbox-emit.md.
		private OutboxRelay outboxRelay;
		internal OutboxRelay OutboxRelay => outboxRelay ??= new OutboxRelay(this);

		internal Puppeteer.EventSourcing.DB.MaterializationCheckpointStorage TryGetMaterializationCheckpointStorage()
		{
			return dairy?.Storage?.MaterializationCheckpointStorage;
		}

		// Record-written notifications must not run inside the actor's exclusive
		// write section: the gate tells the Diary whether the dispatching thread is
		// still that section's owner, in which case the notification is queued and
		// the write path drains it right after releasing the lock (see the
		// DrainPendingRecordNotifications calls next to each ExitWriteLock that can
		// journal). Threads that write without holding this actor's write lock (the
		// async command path under its own semaphore, replication raw writes) keep
		// the historical inline delivery.
		private void WireRecordNotificationDeferral(Diary dairy)
		{
			dairy.RecordNotificationDeferralGate = () => rwLock.IsWriteLockHeld;
		}

		// Phase 2 — Materialize v2 wire verb (a) EnviameDesde. Materialization.cs accesses
		// the DiaryStorage to enumerate raw journal records without going through the
		// public rehydration API (which filters elided ones).
		internal Puppeteer.EventSourcing.DB.DiaryStorage TryGetDiaryStorage()
		{
			return dairy?.Storage;
		}

		// paper05-lab5: harness needs the Diary facade (not just the inner storage)
		// to drive WriteScriptEntry through the buffered vs direct paths.
		internal Puppeteer.EventSourcing.DB.Diary TryGetDiary()
		{
			return dairy;
		}

		internal ActorV1.LeaderInitializationHandler OnLeaderInitialization;

		internal ActorV1.AfterRecoveringHandler OnAfterRecovering;

		private const string PRODUCTION_DOES_NOT_NEED_IT = "PRODUCTION_DOES_NOT_NEED_IT";

		internal void EventSourcingStorage(DatabaseType dbType, string connection)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connection);

			dairy = new Diary(dbType, connection, eventJournalClient: this);
			WireRecordNotificationDeferral(dairy);
			// Before the replay below, so that the replay can be judged against the
			// verdicts the live run left (JudgeAgainstTheRecord). Replay itself writes
			// nothing to the plane.
			ConfigureMisfirePlane(dbType, connection);

			Console.WriteLine($"Starting {this.GetType()}'s Actor");

			EventSourcingStorage(dairy);

			// Plan 10 of the Tell primitive roadmap: now that replay has
			// reconstructed the tell dedup state, settle the fate of any tell left
			// PENDING by the crash window (journaled-but-never-dispatched). Primary
			// path only — a follower replicates the primary's verdicts and must not
			// author its own (1-writer invariant). Runs after replay (RecoveringState
			// cleared) so it is a deliberate post-rehydration action, never part of
			// the replay.
			RecoverPendingTells();

			// Attention mechanism: replay has re-applied every arming, activation and
			// settling sentence; rebuild the pending commitments and arm the clock once
			// for each. Deliberately after replay (RecoveringState cleared), so the clock
			// is never asked to knock for history.
			RearmPendingAppointments();

			// Blessed default: the reactions' canonical checkpoint store derives from
			// the actor's own storage — durable exactly when the actor is durable, and
			// all an ordinary author needs. A relocated run (Reactions.RelocatedInMemory
			// / RelocatedTo) never changes this canonical store; it only redirects the
			// store for that run.
			reactions.SetDairyStorage(dairy.Storage);

			if (this.OnAfterRecovering != null) this.OnAfterRecovering(dbType, connection, this.Name, this.EntryId);

		}

		// Configure storage WITHOUT rehydration. Useful for IActorIntrospection: the CLI
		// wants to read raw entries from any journal without needing the domain's
		// LibraryAssemblies (which may not be available in the
		// generic puppeteer-cli binary). It only enables the raw read paths
		// (ReadRecordsAfter); invocation / rehydration / reactions stay
		// inactive. If one tries to use Perform / Tell / Reactions on an actor
		// configured through here, they will fail because the symbol table is empty and the
		// libraries were not loaded.
		internal void ConfigureStorageForIntrospection(DatabaseType dbType, string connection)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connection);
			if (dairy != null)
				throw new LanguageException($"Actor '{Name}' already has EventSourcingStorage configured.");

			dairy = new Diary(dbType, connection, eventJournalClient: this);
			WireRecordNotificationDeferral(dairy);
		}

		internal void EventSourcingStorage(DatabaseType dbType, string connection, ActorFollower actorFollower)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connection);

			dairy = new Diary(dbType, connection, eventJournalClient: actorFollower);
			WireRecordNotificationDeferral(dairy);
			ConfigureMisfirePlane(dbType, connection);

			long lastProcessedEntryId = EventSourcingStorage(dairy);

			dairy.SaveLastProcessedEntryId(actorFollower.FollowerId, lastProcessedEntryId);
		}

		private MisfirePlane misfirePlane;

		// Whether this actor keeps its misfire verdicts past the process. Off by
		// default: the notification always fires, but retaining it is a storage
		// decision the operator makes, not one the engine makes for them.
		internal bool MisfirePlaneEnabled => misfirePlane != null;

		// Opt-in lives in the connection string rather than in an API call so that it
		// can be turned on for an actor whose host code cannot be changed, and so that
		// it covers every entry path -- replay and follower catch-up included -- rather
		// than only the ones that build a fluent invocation.
		private void ConfigureMisfirePlane(DatabaseType dbType, string connection)
		{
			if (!StorageConnectionString.Extract(connection).MisfirePlaneEnabled) return;

			misfirePlane = new MisfirePlane(dbType, connection, this.Name, this.Logger);
			MisfireObserved += misfirePlane.Record;
		}

		// Reads of the plane. Replay never asks a verdict WHETHER to re-execute an entry:
		// that would make the plane an input to the reconstruction of state, and the
		// journal would stop being the only thing that decides what the actor is. It
		// re-executes every entry unchanged and asks the plane afterwards whether the
		// outcome it observed is the one the live run observed (ContradictsTheRecord).
		// The answer decides whether the rebuilt state may be SERVED, never what it holds.
		internal bool TryReadMisfire(long entryId, out Misfire misfire)
		{
			if (misfirePlane == null)
			{
				misfire = null;
				return false;
			}

			return misfirePlane.TryRead(entryId, out misfire);
		}

		internal void ReadMisfiresAfter(long afterEntryId, List<Misfire> result)
		{
			ArgumentNullException.ThrowIfNull(result);

			if (misfirePlane == null) return;

			misfirePlane.ReadAfter(afterEntryId, result);
		}

		// The entries the plane holds a verdict for, collected once per replay so the
		// entries that succeed can be checked against the record without a store read
		// each. Empty when the plane is off.
		private HashSet<long> CollectHeldVerdictIds()
		{
			var ids = new HashSet<long>();
			if (misfirePlane != null) misfirePlane.CollectEntryIds(ids);
			return ids;
		}

		private enum ReplayJudgement
		{
			// The outcome is the one the record accounts for.
			Consistent,
			// The outcome contradicts the record: the replay suspends here.
			Contradiction,
			// A failure the plane cannot yet account for, on a fenced replica whose
			// source is still delivering verdicts: noted, and judged when the verdict
			// arrives or at the handover.
			AwaitingVerdict
		}

		// What a re-execution outcome says against the record, for an ActorV2 Action
		// whose journaled text is immutable. `failure` is null when the act re-executed
		// without throwing. `observed` carries the verdict derived from the failure (null
		// when there was none); it is compared and, on a fenced replica, noted -- never
		// written to the plane, which holds only what the live run observed.
		//
		// The record is consulted, never obeyed: the act has already been re-executed
		// when this runs. Under a deterministic domain the same act fails the same way
		// or not at all, so a failure the plane does not hold, a failure other than the
		// one held, and a success where a verdict is held are each a change of the
		// domain version between the live run and this replay -- the one thing the
		// journal cannot carry and the one thing a release must not ship unnoticed.
		// Without the plane a failure cannot be classified: the join path treats that as
		// a contradiction (no oracle, no promotion); a primary keeps its permissive replay.
		//
		// One case is decided by where the replica stands rather than by the record. A
		// primary writes the entry, releases its exclusive section, and only then records
		// the verdict, so a replica reading the same store can re-execute the entry in
		// between; and a replica with a store of its own receives the verdict on a channel
		// that trails the entry by construction. For a FENCED replica the absence of a
		// verdict is therefore not final: the failure is noted and awaited, never
		// re-executed (a misfire leaves its partial mutation in memory), and judged when
		// the verdict arrives (ApplyReplicatedMisfire) or when the handover closes
		// (ReconcileReplayOutcomes). For a primary nothing is still to arrive, and the
		// absence is the contradiction.
		private ReplayJudgement JudgeAgainstTheRecord(long entryId, DateTime occurredAt, Exception failure, string commandErrorLine,
			bool strictWithoutOracle, HashSet<long> heldVerdictIds, out ReplaySuspension suspension, out Misfire observed)
		{
			ArgumentNullException.ThrowIfNull(commandErrorLine);
			ArgumentNullException.ThrowIfNull(heldVerdictIds);

			suspension = null;
			observed = null;

			if (failure == null)
			{
				if (!heldVerdictIds.Contains(entryId) || !TryReadMisfire(entryId, out Misfire heldForSuccess)) return ReplayJudgement.Consistent;

				suspension = new ReplaySuspension(ReplaySuspensionKind.MisfireNoLongerReproduces, entryId, heldForSuccess.Describe(), string.Empty);
				return ReplayJudgement.Contradiction;
			}

			observed = Misfire.From(this.Name, entryId, occurredAt, failure, commandErrorLine);

			if (!MisfirePlaneEnabled)
			{
				if (!strictWithoutOracle) return ReplayJudgement.Consistent;

				suspension = new ReplaySuspension(ReplaySuspensionKind.UnverifiableFailure, entryId, string.Empty, observed.Describe());
				return ReplayJudgement.Contradiction;
			}

			// The store rather than the collected ids: on a shared store the primary may
			// have recorded this verdict after the ids were collected.
			if (!TryReadMisfire(entryId, out Misfire held))
			{
				if (fenced)
				{
					NoteObservedFailure(observed, awaited: true);
					return ReplayJudgement.AwaitingVerdict;
				}

				suspension = new ReplaySuspension(ReplaySuspensionKind.UnrecordedFailure, entryId, string.Empty, observed.Describe());
				return ReplayJudgement.Contradiction;
			}

			if (held.SameFailureAs(observed))
			{
				if (fenced) NoteObservedFailure(observed, awaited: false);
				return ReplayJudgement.Consistent;
			}

			suspension = new ReplaySuspension(ReplaySuspensionKind.DifferentFailure, entryId, held.Describe(), observed.Describe());
			return ReplayJudgement.Contradiction;
		}

		// The ledger of a fenced replica: what it observed while replaying, kept so a
		// verdict that arrives later, or never, can be judged against it. Only misfires
		// are kept (a small set), plus the legacy Script entries of the window, whose
		// verdicts the replica derives itself and must not mistake for a primary's
		// verdict on an act it applied whole. Guarded because the verdicts arrive on the
		// replication thread while the drain runs on another.
		private readonly object replayLedgerGate = new object();
		private readonly Dictionary<long, Misfire> failuresObservedWhileFenced = new Dictionary<long, Misfire>();
		private readonly HashSet<long> verdictsAwaited = new HashSet<long>();
		private readonly HashSet<long> legacyEntriesWhileFenced = new HashSet<long>();
		// The first entry replayed under the fence: the window the ledger speaks for.
		private long fencedFromEntryId = long.MaxValue;

		private void NoteObservedFailure(Misfire observed, bool awaited)
		{
			lock (replayLedgerGate)
			{
				failuresObservedWhileFenced[observed.EntryId] = observed;
				if (awaited) verdictsAwaited.Add(observed.EntryId);
				else verdictsAwaited.Remove(observed.EntryId);
			}
		}

		private void NoteLegacyEntryWhileFenced(long entryId)
		{
			lock (replayLedgerGate) legacyEntriesWhileFenced.Add(entryId);
		}

		// Failures a fenced replica observed that no verdict has accounted for yet.
		internal int VerdictsAwaitedCount
		{
			get { lock (replayLedgerGate) return verdictsAwaited.Count; }
		}

		// A primary's verdict delivered to a replica that keeps a store of its own (the
		// channel is the host's: it subscribes to the primary's MisfireObserved and hands
		// each verdict here). Judged against the ledger before it is held: the verdict
		// resolves an awaited failure, contradicts the failure observed, or speaks of an
		// act this replica applied whole. A verdict for an entry not yet replayed is
		// simply held, and the replay finds it when it gets there.
		internal void ApplyReplicatedMisfire(Misfire misfire)
		{
			ArgumentNullException.ThrowIfNull(misfire);
			if (misfirePlane == null)
				throw new LanguageException($"Actor '{Name}' cannot hold a replicated verdict: its misfire plane is off. Opt in with 'misfires=on' in the storage connection string.");

			ReplaySuspension contradiction = null;
			lock (replayLedgerGate)
			{
				long entryId = misfire.EntryId;
				if (failuresObservedWhileFenced.TryGetValue(entryId, out Misfire observed))
				{
					if (misfire.SameFailureAs(observed)) verdictsAwaited.Remove(entryId);
					else contradiction = new ReplaySuspension(ReplaySuspensionKind.DifferentFailure, entryId, misfire.Describe(), observed.Describe());
				}
				else if (fenced && entryId >= fencedFromEntryId && entryId <= this.EntryId && !legacyEntriesWhileFenced.Contains(entryId))
				{
					contradiction = new ReplaySuspension(ReplaySuspensionKind.MisfireNoLongerReproduces, entryId, misfire.Describe(), string.Empty);
				}
			}

			if (contradiction != null)
			{
				catchUpFailed = true;
				throw LatchReplaySuspension(contradiction, new LanguageException(contradiction.Message));
			}

			misfirePlane.Record(misfire);
		}

		// Judges what the ledger holds against what the plane holds for the fenced
		// window. Run at the end of a catch-up (a verdict may have landed since the entry
		// was replayed) and at the handover, where `closing` makes a still-missing
		// verdict final: the primary never had one, so the act did not fail live.
		// Returns null when nothing contradicts; a replica that is not promoted (a
		// mirror at another site) simply keeps waiting for what is still missing.
		internal ReplaySuspension ReconcileReplayOutcomes(bool closing)
		{
			if (misfirePlane == null) return null;

			var heldIds = new List<long>();
			var collected = new HashSet<long>();
			misfirePlane.CollectEntryIds(collected);
			heldIds.AddRange(collected);
			heldIds.Sort();

			lock (replayLedgerGate)
			{
				foreach (long entryId in heldIds)
				{
					if (entryId < fencedFromEntryId || entryId > this.EntryId) continue;
					if (!TryReadMisfire(entryId, out Misfire held)) continue;

					if (failuresObservedWhileFenced.TryGetValue(entryId, out Misfire observed))
					{
						if (!held.SameFailureAs(observed))
							return new ReplaySuspension(ReplaySuspensionKind.DifferentFailure, entryId, held.Describe(), observed.Describe());
						verdictsAwaited.Remove(entryId);
						continue;
					}

					if (legacyEntriesWhileFenced.Contains(entryId)) continue;

					return new ReplaySuspension(ReplaySuspensionKind.MisfireNoLongerReproduces, entryId, held.Describe(), string.Empty);
				}

				if (!closing || verdictsAwaited.Count == 0) return null;

				long first = long.MaxValue;
				foreach (long entryId in verdictsAwaited) first = Math.Min(first, entryId);
				return new ReplaySuspension(ReplaySuspensionKind.UnrecordedFailure, first, string.Empty, failuresObservedWhileFenced[first].Describe());
			}
		}

		// The reason for a replay that stopped before executing a record: the first entry
		// not yet applied is the one it stopped at, since the drain applies in order.
		private ReplaySuspension RecordNotReapplied(Exception cause)
		{
			ArgumentNullException.ThrowIfNull(cause);

			return new ReplaySuspension(ReplaySuspensionKind.RecordNotReapplied, this.EntryId + 1, string.Empty,
				$"{cause.GetType().FullName}: {cause.Message}");
		}

		private static ReplaySuspension UnrecordedFailureOf(Misfire observed)
		{
			ArgumentNullException.ThrowIfNull(observed);

			return new ReplaySuspension(ReplaySuspensionKind.UnrecordedFailure, observed.EntryId, string.Empty, observed.Describe());
		}

		// The one case in which a rehydration writes to the misfire plane. Rare, and
		// worth spelling out in full.
		//
		// Live, a misfire is recorded in two steps that are not one durable step: the
		// entry is written to the journal inside the exclusive section, the section is
		// released, and only then is the verdict written to the plane (RaiseMisfire, and
		// Record swallows a storage failure by design so that a fault of the plane never
		// turns a domain failure into an infrastructure one). If the process dies between
		// the two steps, or the plane's storage fails right then, the journal holds the
		// attempted act and the plane holds nothing for it. On the next start of this
		// primary, on the same domain version, the act fails on replay exactly as it did
		// live, the plane cannot account for it, and the rule "not equal to the original,
		// stop" would refuse to bring the actor up although no version changed.
		//
		// What makes the case recognizable is its position. The verdict is written the
		// instant the exclusive section is released, so an act whose verdict never landed
		// because the process died must be the LAST entry of the journal: had the primary
		// gone on writing, the verdict had every chance to land. (Under concurrency a
		// command that took the section the very same instant could have written one more
		// entry before the verdict; that entry then makes the candidate look like a
		// divergence and the replay stops, which is the safe side of the error.) A failure
		// without a verdict anywhere else in the journal is what it always was: the domain
		// changed version, and the replay stops.
		//
		// The repair writes what the live run tried to write and could not: the verdict
		// the replay derived, which under a deterministic domain is the one the live run
		// derived. It goes through RaiseMisfire and not straight to the store, so the
		// observers -- and through them the channel that ships verdicts to a replica with a
		// store of its own -- carry it exactly as they would have carried the original.
		// Loudly logged: an operator reading the log must be able to tell this write from
		// the silence a rehydration otherwise keeps.
		//
		// The blind spot, named: a genuine divergence located at the very last entry of
		// the journal would be taken for this gap and given a verdict the live run never
		// gave. A domain change that refuses a class of acts fails at the first of them,
		// and the first is rarely the last entry; the case remains possible. Only a
		// fenced replica is excluded from this path: it does not write, it awaits.
		private void RepairHeadVerdictGap(Misfire derived)
		{
			ArgumentNullException.ThrowIfNull(derived);

			string account = $"Rehydration repaired the misfire plane at EntryId {derived.EntryId}: the last act of the journal failed on replay and no verdict was held for it, which is the mark of a process that died between journaling the act and recording its verdict. The verdict derived on replay is recorded now: {derived.Describe()}";
			Logger.Error(account, new LanguageException(account));
			Console.WriteLine(account);
			RaiseMisfire(derived);
		}

		// Latches the reason (the first one wins: a suspended replay is never resumed),
		// records it loudly -- Logger for APM/alerting, Console for the operator watching
		// the rollout -- and returns the exception the caller throws.
		private LanguageException LatchReplaySuspension(ReplaySuspension suspension, Exception cause)
		{
			ArgumentNullException.ThrowIfNull(suspension);
			ArgumentNullException.ThrowIfNull(cause);

			if (replaySuspension == null) replaySuspension = suspension;
			Logger.Error(suspension.Message, cause);
			Console.WriteLine(suspension.Message);
			return new LanguageException(suspension.Message);
		}

		private Parser parserForRecovering;
		private BlockingCollection<EventData> eventsQueue;

		// A runtime with no worker threads cannot JOIN a pipeline. The bodies handed to
		// Task.Run never get a thread, and the join parks on Monitor.Wait, which such a
		// runtime does not merely run slowly: it refuses it outright with
		// PlatformNotSupportedException ("Cannot wait on monitors on this runtime").
		// The wasm runtimes are that host — both the in-browser one and the standalone
		// WASI one, whichever way threads are left out — so rehydration there cannot be
		// a fan-out of stages joined at the end; it has to be a sequence. Configuring
		// storage is the first thing an actor does, so the failure lands before any
		// Perform: no actor ever starts, whatever the domain is.
		// The two probes name the capability, not a preference: a threaded wasm build
		// would also take the sequence, correctly if without the overlap. The flag lets
		// a multi-threaded host exercise that same sequence (the tests do); nothing in
		// the engine sets it.
		internal static bool ForceSequentialRehydration;
		private static bool RehydratesSequentially => ForceSequentialRehydration || HasNoWorkerThreads;

		// The capability itself, named once for everything in the engine that has to ask
		// it. Both wasm runtimes answer true and they are NOT interchangeable otherwise --
		// one refuses a blocking wait outright where the other merely has nobody to wake
		// it -- so what is shared here is the question, never the consequence.
		internal static bool HasNoWorkerThreads =>
			OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();

		private long EventSourcingStorage(Diary dairy)
		{
			// Defensive validation: a silent NRE originating here is very hard to
			// diagnose (no message, the stack only points to this method). If on some
			// path we arrive with dairy or a required collaborator null, we want an
			// explicit LanguageException stating which piece was missing.
			if (dairy == null) throw new LanguageException("Diary backend not initialized. EventSourcingStorage(Diary) was invoked with a null Diary. The caller path constructs the Diary in EventSourcingStorage(DatabaseType, string, string); if you see this, that construction silently returned null — likely a regression in the storage backend factory.");
			if (libraries == null) throw new LanguageException("DomainLibraries is null. The ActorHandler constructor populates 'libraries' via DomainLibraries.GetOrLoad(LibraryAssemblies); if you see this, the loader returned null — likely a regression in the library-loading path.");
			if (symbolTable == null) throw new LanguageException("SymbolTable is null. The ActorHandler constructor populates 'symbolTable' inline; if you see this, the field was never assigned — instance is corrupt and cannot start.");

			if (parserForRecovering == null) parserForRecovering = new Parser(libraries, symbolTable);
			// Collected before the drain so the entries that succeed can be checked
			// against the record in memory (JudgeAgainstTheRecord).
			HashSet<long> heldVerdictIds = CollectHeldVerdictIds();
			// The one failure without a verdict that may yet be the crash gap rather than a
			// divergence (see RepairHeadVerdictGap). Set by the execution stage, decided
			// once the drain is over and the head of the journal is known.
			Misfire headGapCandidate = null;
			// The bound is what gives the producer its back-pressure, and it only works
			// because a consumer drains concurrently. When the stages run in sequence
			// there is no such consumer: the producer fills the queue and then parks on
			// Add forever, which is the same stall by another route. So that path takes
			// UNBOUNDED queues and holds the journal in memory while it drains.
			bool sequential = RehydratesSequentially;
			if (eventsQueue == null) eventsQueue = sequential
				? new BlockingCollection<EventData>()
				: new BlockingCollection<EventData>(MAX_NORMAL_LOAD_POOL_SIZE);

			BlockingCollection<RehydrationUnit> preparedQueue = sequential
				? new BlockingCollection<RehydrationUnit>()
				: new BlockingCollection<RehydrationUnit>(MAX_NORMAL_LOAD_POOL_SIZE);
			BlockingCollection<RehydrationUnit> parsedQueue = sequential
				? new BlockingCollection<RehydrationUnit>()
				: new BlockingCollection<RehydrationUnit>(MAX_NORMAL_LOAD_POOL_SIZE);

			rwLock.EnterWriteLock();

			long lastEntryId = 0;
			bool deferringGlobalSignatures = false;

			try
			{
				StartDeferringGlobalSignatures();
				deferringGlobalSignatures = true;

				// The domain-facing replay signal (ItIsThePresent global)
				// derives from this flag at its setter — see SymbolTable.RecoveringState.
				symbolTable.RecoveringState = true;

				currentTransition = ActorTransitions.Recovering;

				// Rehydration pipeline (3 stages): RehydrateFromEvent -> eventsQueue ->
				// parser -> parsedQueue -> resolver -> preparedQueue -> exec.
				// Each task wraps its foreach in try/finally to guarantee CompleteAdding
				// on the output queue (and the input one) even if it throws.
				// Without this, an exception in any stage would leave the downstream workers blocked
				// indefinitely in GetConsumingEnumerable() and Task.WaitAll would never return.
				//
				// There used to be an extra stage (preparer + collector) where the parse ran in a
				// Task.Run that was awaited immediately. Since GenerateAndRentProgram uses a single
				// parserForRecovering, that did NOT parallelize the parse: it only added a Task
				// allocation + two thread-pool hops + a queue handoff (programTaskQueue) per entry.
				// It was fused into a single synchronous parse stage; the parse||resolve||exec overlap
				// is still provided by the queues and the Task.Run of each stage.
				//
				// Permissive rehydration (signed 2026-05-19):
				// if an individual record fails in any stage (parser, resolver, executor),
				// the error is logged via IPuppeteerLogger.Error with entryId + script + exception
				// and rehydration CONTINUES with the next record. This is the contract of the
				// previous Puppeteer (Dairy.cs:508-535) that was lost in the
				// multi-stage pipeline refactor; the consumer being migrated expected this
				// behaviour. If the host wants to be strict (abort on the first error),
				// it injects a custom IPuppeteerLogger that throws on Error -- the catches
				// let it escape as a faulted Task and Task.WaitAll propagates it.
				bool stageTiming = LabInstrumentation.StageTimingEnabled;
				// Snapshot of accumulated ticks BEFORE this rehydration: the LabInstrumentation
				// accumulators are static/global (they sum across all actors), so the
				// final print reports the DELTA of this run, not the process accumulated total.
				long parseTicksBefore = LabInstrumentation.ParseTicks;
				long resolveTicksBefore = LabInstrumentation.ResolveTicks;
				long executeTicksBefore = LabInstrumentation.ExecuteTicks;
				long replayCountBefore = LabInstrumentation.ReplayEventsCounted;
				long methodCacheHitsBefore = LabInstrumentation.MethodCacheHits;
				long methodCacheMissesBefore = LabInstrumentation.MethodCacheMisses;
				long methodCacheUncacheableBefore = LabInstrumentation.MethodCacheUncacheable;
				void ParserStage()
				{
					try
					{
						foreach (EventData retornableEventData in eventsQueue.GetConsumingEnumerable())
						{
							// Suspended downstream: nothing more is prepared, the records are only
							// returned so the producer can finish.
							if (replaySuspension != null)
							{
								retornableEventData.ReturnToEventDataPool();
								continue;
							}

							long parserEntryId = retornableEventData.EntryId;
							DateTime parserOccurredAt = retornableEventData.OccurredAt;
							string parserScript = (retornableEventData is ScriptEventData sed) ? sed.Script : null;
							try
							{
								long parseT0 = stageTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
								RehydrationUnit unit = GenerateAndRentProgram(retornableEventData);
								if (stageTiming) LabInstrumentation.AddParseTicks(System.Diagnostics.Stopwatch.GetTimestamp() - parseT0);
								// GenerateAndRentProgram returns a default (null Program) unit for
								// orphan Invocations (actionId cache miss), an unreachable path
								// post-Phase-4 by construction; it is silently skipped.
								if (unit.Program != null)
								{
									parsedQueue.Add(unit);
								}
							}
							catch (Exception ex)
							{
								// The inner exception's type + message is interleaved into the
								// message because some hosts (e.g. ASP.NET with loggers
								// that do not chain ex.ToString()) discard the second line
								// that ConsoleLogger.Error writes via WriteLine(exception).
								// Without this the consumer only sees "Rehydration parser failed"
								// with no clue about what actually failed.
								Logger.Error(
									$"Rehydration parser failed. EntryId={parserEntryId}, OccurredAt={parserOccurredAt:O}, Cause={ex.GetType().FullName}: {ex.Message}, Script:\n{parserScript ?? "<action invocation>"}",
									ex);
							}
							finally
							{
								// The EventData is no longer needed: GenerateAndRentProgram copied
								// EntryId/OccurredAt/Arguments into the Program and the latter does not retain the
								// EventData. It is returned to the pool exactly once, on success or
								// error (previously the collector did this after the await).
								retornableEventData.ReturnToEventDataPool();
							}
						}
					}
					finally
					{
						eventsQueue.CompleteAdding();
						parsedQueue.CompleteAdding();
					}
				}

				void ResolverStage()
				{
					try
					{
						foreach (RehydrationUnit unit in parsedQueue.GetConsumingEnumerable())
						{
							if (replaySuspension != null)
							{
								ReturnProgram(unit.Program);
								continue;
							}

							Program rentedProgram = unit.Program;
							long resolverEntryId = unit.EntryId;
							string resolverScript = rentedProgram.Script;
							try
							{
								long resolveT0 = stageTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
								if (unit.IsSharedCachedAction)
								{
									// Shared cached Action invocation: the per-invocation binding
									// (LoadArguments + SolveParameters) is deferred to the single-threaded
									// execution stage so a concurrent invocation of the same ActionId cannot
									// clobber this one's arguments before it runs. Nothing to resolve here —
									// references were resolved once when the Define populated the cache
									// (AddKnownActionFromDefine).
								}
								else if (!actionCommands.ContainsAction(rentedProgram.Script))
									// Rehydration = replay of events that were ALREADY statically validated
									// when they ran live (the write path validates). Re-validating them
									// here is redundant by definition — it would only find errors that would
									// already have been found when writing them — and it adds CPU that contends with the
									// execution stage (rehydration is CPU-bound). The old 100%-interpreted
									// Puppeteer did NOT validate on replay (it resolved lazily at execution) and
									// rehydrated faster. SolveIdReferences is kept (the binding, which
									// execution needs and the old version also did).
									//
									// withStaticValidation is tied to HasEval: ValidateStatically only has a
									// necessary effect (non-validation) in its eval branch, where it propagates
									// types of globals for cross-entry resolution. Without evals (the whole journal) the
									// full validation is skipped; with evals (rare) that propagation is preserved.
									// Replay, not admission: this text was already accepted when it ran live,
								// so an enum binding that has since become ambiguous must resolve to
								// what the text says rather than be refused (ReplayResolutionScope).
								// The globals this resolution declares exist from THIS entry on: the
								// execution stage is still applying earlier ones, and a binding it
								// makes there must not see them (SymbolTable.AtReplayHorizon).
								using (ReplayResolutionScope.Enter())
								using (SymbolTable.DeclaringAheadOfExecution(resolverEntryId))
									rentedProgram.SolveReferences(rentedProgram.Parameters, withStaticValidation: rentedProgram.HasEval);
								else if (!rentedProgram.IsCompiledMode)
									// A freshly-parsed ScriptEvent whose rendered text matches a cached
									// Action. It owns its own Parameters, so rebinding
									// them here is safe; mirrors the live interpreted cache-hit path.
									rentedProgram.SolveParameters(rentedProgram.Parameters);
								if (stageTiming) LabInstrumentation.AddResolveTicks(System.Diagnostics.Stopwatch.GetTimestamp() - resolveT0);

								preparedQueue.Add(unit);
							}
							catch (Exception ex)
							{
								// Inner exception interleaved into the message — see the
								// equivalent comment in the preparerTask. The second
								// line that ConsoleLogger.Error writes
								// (WriteLine(exception)) does not reach the host's stdout in
								// some consumers, leaving the team with no clue about the
								// LanguageException that ValidateStatically is throwing.
								Logger.Error(
									$"Rehydration resolver failed (static validation). EntryId={resolverEntryId}, Cause={ex.GetType().FullName}: {ex.Message}, Script:\n{resolverScript}",
									ex);
								ReturnProgram(rentedProgram);
							}
						}
					}
					finally
					{
						parsedQueue.CompleteAdding();
						preparedQueue.CompleteAdding();
					}
				}

				void ExecutionStage()
				{
					try
					{
						long partialProgress = 0;
						int fullProgressReached = 0;
						foreach (RehydrationUnit unit in preparedQueue.GetConsumingEnumerable())
						{
							// Suspended earlier in this drain: nothing more is applied, the rented
							// units are only returned so the upstream stages can finish.
							if (replaySuspension != null)
							{
								ReturnProgram(unit.Program);
								continue;
							}

							// An entry AFTER the candidate: the candidate was not the head of the
							// journal, so the primary kept writing after it and its verdict had every
							// chance to land. Not the crash gap; the divergence it always was.
							if (headGapCandidate != null)
							{
								ReturnProgram(unit.Program);
								throw LatchReplaySuspension(UnrecordedFailureOf(headGapCandidate), new LanguageException(UnrecordedFailureOf(headGapCandidate).Message));
							}

							Program rentedProgram = unit.Program;
							long execEntryId = unit.EntryId;
							string execScript = rentedProgram.Script;
							bool executedOk = false;
							try
							{
								// Bindings made while this entry runs (the lazy build of a compiled
								// Action, an Eval) see only the globals of the entries up to it, not
								// those the resolver stage already declared for later entries.
								using IDisposable horizon = SymbolTable.AtReplayHorizon(execEntryId);
								long execT0 = stageTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
								if (unit.IsSharedCachedAction)
								{
									// Bind THIS invocation's arguments to the shared cached program and
									// run it, all inside this single-threaded stage. Because a later
									// invocation of the same ActionId is still queued upstream (its args
									// carried in its own RehydrationUnit, NOT yet applied), it cannot
									// overwrite these values before this invocation executes — which is
									// exactly the collapse that lost every earlier in-flight tell identity.
									ApplyActionInvocationArguments(rentedProgram, unit.ActionArguments, unit.OccurredAt, unit.EntryId);
									if (!rentedProgram.IsCompiledMode)
										// Interpreted cached Action: rebind the @parameter Ids to this
										// invocation's freshly-loaded values before the interpreted walk
										// (previously done in the resolver stage). Compiled cached Actions
										// rebind lazily inside ExecuteExpression.
										rentedProgram.SolveParameters(rentedProgram.Parameters);
								}
								// Covers the LAZY resolution too: a compiled Action materialized from a
								// Define resolves on its first invocation, and that first invocation is
								// this replay, so the scope is in effect when it happens.
								using (ReplayResolutionScope.Enter())
									Perform(rentedProgram, rentedProgram.Parameters);
								if (stageTiming) LabInstrumentation.AddExecuteTicks(System.Diagnostics.Stopwatch.GetTimestamp() - execT0);
								executedOk = true;
							}
							catch (Exception ex)
							{
								// Inner exception interleaved — same reason as in
								// preparerTask/resolverTask: the consumer loses the
								// second line of ConsoleLogger.Error on hosts without
								// WriteLine(exception) capture.
								Logger.Error(
									$"Rehydration execution failed. EntryId={execEntryId}, Cause={ex.GetType().FullName}: {ex.Message}, Script:\n{execScript}",
									ex);

								if (unit.IsSharedCachedAction)
								{
									// An ActorV2 Action: its journaled text is immutable, so what the
									// failure means is decided against the record (JudgeAgainstTheRecord).
									// A misfire the plane already holds reproduces and is skipped as
									// before; a failure the record does not account for stops the
									// replay here, as a noisy exception for the team rather than a
									// subject that comes up holding a state the live one never had --
									// unless this is a fenced replica, whose verdict may still be on
									// its way and is awaited. Without the plane there is no oracle and
									// the primary keeps its permissive replay.
									ReplayJudgement judgement = JudgeAgainstTheRecord(execEntryId, unit.OccurredAt, ex, rentedProgram.GetCommandErrorLine(),
										strictWithoutOracle: false, heldVerdictIds, out ReplaySuspension suspension, out Misfire observed);
									if (judgement == ReplayJudgement.Contradiction)
									{
										// A failure without a verdict is not judged yet: if nothing follows
										// it in the journal it may be the crash gap (RepairHeadVerdictGap),
										// and only the end of the drain can tell. Every other contradiction
										// is final here.
										if (suspension.Kind == ReplaySuspensionKind.UnrecordedFailure && !fenced)
										{
											headGapCandidate = observed;
										}
										else
										{
											ReturnProgram(rentedProgram);
											throw LatchReplaySuspension(suspension, ex);
										}
									}
								}
								// Reproduced (or, legacy Script and plane off, unclassifiable): skipped, as
								// the live run skipped it. Nothing is written. Rehydration re-does what
								// was done and states nothing about it: the plane holds only what the
								// live run observed, and a replay is always judged against that, never
								// against a verdict it wrote itself.
							}
							ReturnProgram(rentedProgram);
							if (fenced && !unit.IsSharedCachedAction) NoteLegacyEntryWhileFenced(execEntryId);

							// The other contradiction: an act the record says misfired now succeeds.
							if (executedOk && unit.IsSharedCachedAction
								&& JudgeAgainstTheRecord(execEntryId, unit.OccurredAt, null, string.Empty,
									strictWithoutOracle: false, heldVerdictIds, out ReplaySuspension repaired, out _) == ReplayJudgement.Contradiction)
							{
								throw LatchReplaySuspension(repaired, new LanguageException(repaired.Message));
							}

							if (executedOk)
							{
								// Paper 5 Lab 1: counts events applied during the bulk
								// replay of EventSourcingStorage (initial Start path).
								// ReplayPendingEventsForRedBlack covers the handover tail.
								// We only count successfully executed events — a permissive
								// error does NOT count as "applied".
								LabInstrumentation.IncrementReplayEventsCounted();
								LabInstrumentation.OnReplayEventCounted?.Invoke(execEntryId);
							}

							partialProgress++;
							if (partialProgress == _onePercentEquivalentAdvance)
							{
								fullProgressReached++;
								partialProgress = 0;
								Console.Write($"{fullProgressReached}%");
							}
						}
					}
					finally
					{
						preparedQueue.CompleteAdding();
					}
				}

				if (sequential)
				{
					// Fill the event queue, then drain each stage inline, in order. Every
					// stage completes its input queue before the next one starts, so each
					// GetConsumingEnumerable drains what is already there and ends without
					// ever blocking — no worker task, no join, nothing to wait on.
					//
					// What this gives up is the OVERLAP of the three stages, which was a
					// throughput optimisation and never an ordering one: a single execution
					// consumer applied the journal in order before, and applies it in the same
					// order here. The permissive per-record error handling inside each stage is
					// untouched, and a structural throw propagates out of the stage that raised
					// it, as a faulted Task did.
					Exception producerException = null;
					try
					{
						lastEntryId = dairy.RehydrateFromEvent(this.EntryId);
					}
					catch (Exception ex)
					{
						producerException = ex;
					}
					finally
					{
						eventsQueue.CompleteAdding();
					}

					ParserStage();
					ResolverStage();
					ExecutionStage();

					if (producerException != null) throw producerException;
				}
				else
				{
					var parserTask = Task.Run(ParserStage);
					var resolverTask = Task.Run(ResolverStage);
					var executionTask = Task.Run(ExecutionStage);

					Exception producerException = null;
					try
					{
						lastEntryId = dairy.RehydrateFromEvent(this.EntryId);
					}
					catch (Exception ex)
					{
						producerException = ex;
					}
					finally
					{
						eventsQueue.CompleteAdding();
					}

					try
					{
						Task.WaitAll(parserTask, resolverTask, executionTask);
					}
					catch (AggregateException agg)
					{
						// A suspended replay is the root cause of whatever else faulted while the
						// stages drained (a producer parked on a completed queue, for one): the
						// reason is what the caller must see.
						if (replaySuspension != null) throw new LanguageException(replaySuspension.Message);

						var inner = agg.Flatten().InnerExceptions;
						if (producerException != null)
						{
							var combined = new List<Exception> { producerException };
							combined.AddRange(inner);
							throw new AggregateException(combined);
						}
						if (inner.Count == 1) throw inner[0];
						throw;
					}

					if (producerException != null) throw producerException;
				}

				deferringGlobalSignatures = false;
				FinishDeferringGlobalSignatures(freeze: true);

				// The drain is over and the head of the journal is known: a failure without a
				// verdict that nothing followed is the crash gap, and is repaired; one that
				// something followed (an elided entry counts: it was written) is a divergence.
				if (headGapCandidate != null)
				{
					if (headGapCandidate.EntryId != lastEntryId)
						throw LatchReplaySuspension(UnrecordedFailureOf(headGapCandidate), new LanguageException(UnrecordedFailureOf(headGapCandidate).Message));

					RepairHeadVerdictGap(headGapCandidate);
				}

				// Per-stage time breakdown of THIS rehydration. The pipeline runs the 3
				// stages concurrently, so wall-clock ~= max(stage) + fill/drain: the stage
				// with the most ms is the bottleneck and decides where the next improvement pays off
				// (parse -> parallel parse; resolve -> collection-during-parse; exec -> serial floor,
				// the lever is the structural cache or making the interpreter cheaper). Printed only with
				// StageTimingEnabled (or PUPPETEER_STAGE_TIMING=1).
				if (stageTiming)
				{
					double freq = System.Diagnostics.Stopwatch.Frequency;
					double parseMs = (LabInstrumentation.ParseTicks - parseTicksBefore) * 1000.0 / freq;
					double resolveMs = (LabInstrumentation.ResolveTicks - resolveTicksBefore) * 1000.0 / freq;
					double executeMs = (LabInstrumentation.ExecuteTicks - executeTicksBefore) * 1000.0 / freq;
					long timedEvents = LabInstrumentation.ReplayEventsCounted - replayCountBefore;
					long mcHits = LabInstrumentation.MethodCacheHits - methodCacheHitsBefore;
					long mcMisses = LabInstrumentation.MethodCacheMisses - methodCacheMissesBefore;
					long mcUncacheable = LabInstrumentation.MethodCacheUncacheable - methodCacheUncacheableBefore;
					Console.WriteLine(
						$"[Puppeteer rehydration timing] actor={this.Name} events={timedEvents} " +
						$"parse={parseMs:F0}ms resolve={resolveMs:F0}ms exec={executeMs:F0}ms");
					Console.WriteLine(
						$"[Puppeteer rehydration methodcache] hits={mcHits} misses={mcMisses} uncacheable={mcUncacheable}");
				}

				symbolTable.RecoveringState = false;

				currentTransition = ActorTransitions.Recovered;
			}
			finally
			{
				if (deferringGlobalSignatures) FinishDeferringGlobalSignatures(freeze: false);

				rwLock.ExitWriteLock();
			}

			parserForRecovering = null;
			eventsQueue = null;

			this.EntryId = Int64.Max(lastEntryId, this.EntryId);

			return this.EntryId;
		}
		internal void SaveLastProcessedEntryId(int followerId, long entryId)
		{
			dairy.SaveLastProcessedEntryId(followerId, entryId);
		}

		internal Action<long, byte[]> OnRecordWritten
		{
			set { if (dairy != null) dairy.OnRecordWritten = value; }
		}

		// Durable counterpart of OnRecordWritten for a replication catch-up: the same
		// wire-encoded records, but read from the journal instead of observed as they
		// are written. A host that must serve a peer's gap needs both — the callback
		// covers what is written while the peer is attached, this covers everything
		// already journaled, including entries written in an earlier process life.
		internal void ReadWireRecordsAfter(long afterEntryId, List<Puppeteer.EventSourcing.DB.JournalWireRecord> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (dairy == null)
				throw new LanguageException($"Actor '{Name}' has no EventSourcingStorage configured; there is no journal to read a catch-up from.");

			dairy.Storage.ReadWireRecordsAfter(afterEntryId, result);
		}

		// The payload encoding this actor's journal uses, for the hosting layer that has
		// to decode a record arriving from a peer. A replicated record is encoded by the
		// sender's store in exactly this shape, so applying one means decoding it the
		// way this actor's own journal would — including with its key. Assembly-internal
		// on purpose: the key is reachable from the host that owns the actor, never from
		// the public surface.
		internal (Puppeteer.EventSourcing.DB.FileSystem.PayloadCompression compression,
			Puppeteer.EventSourcing.DB.FileSystem.EncryptionMode encryption,
			byte[] key) JournalWireEncoding =>
			dairy == null
				? (Puppeteer.EventSourcing.DB.FileSystem.PayloadCompression.None,
					Puppeteer.EventSourcing.DB.FileSystem.EncryptionMode.None, null)
				: (dairy.Storage.WireCompression, dairy.Storage.WireEncryption, dairy.Storage.WireEncryptionKey);

		// The actor's shutdown, in two steps and in this order: the cued reactions are
		// asked to stop (an observation that has no loop of its own is closed right here,
		// checkpoint included), then the Diary this handler owns is released. For the
		// FileSystem backend the release seals the active journal file and closes the
		// writer's handle before this call returns, so nothing is left for a finalizer
		// to write later and the journal folder can be removed at once. The Diary is
		// created here and referenced only from here, which is what makes releasing it
		// this handler's call; components that merely borrow its storage (reactions,
		// followers, replication) read through it and hold nothing to release.
		//
		// Reads over the released storage stay valid (introspection after the exit); a
		// further record is refused. Idempotent: a second exit finds nothing to do.
		internal void GracefulExit()
		{
			reactions.GracefulShutdown();
			ReleaseDiary();
		}

		// Taken under the actor's write lock so that an act in flight commits before the
		// journal closes. A caller that already holds it (an exit requested from inside
		// an act) releases directly: ReaderWriterLockSlim does not allow re-entry.
		private void ReleaseDiary()
		{
			if (dairy == null) return;

			bool acquireLock = !rwLock.IsWriteLockHeld && !rwLock.IsReadLockHeld;
			if (acquireLock) rwLock.EnterWriteLock();
			try
			{
				dairy.Dispose();
			}
			finally
			{
				if (acquireLock) rwLock.ExitWriteLock();
			}
		}

		internal void AddRecordWrittenCallback(Action<long, byte[]> callback)
		{
			if (callback == null) throw new ArgumentNullException(nameof(callback));
			if (dairy == null) throw new LanguageException("Diary is not initialized. Call EventSourcingStorage first.");
			dairy.AddRecordWrittenCallback(callback);
		}

		// Phase 5 of the Action refactor: dropped OnNewActionDefined and
		// WriteRawActionDefinition. Both existed for the legacy
		// ActionDefinition-message replication that depended on the lateral
		// _ACTION table being populated. Post-cutover, replication propagates
		// Define + Invocation entries via OnRecordWritten → CueEvent per record
		// (signed: cross-stage atomicity is unnecessary because the director's
		// journal already persisted the pair transactionally).

		internal void WriteRawRecord(byte[] record, long entryId)
		{
			if (dairy == null) throw new LanguageException("Diary is not initialized. Call EventSourcingStorage first.");
			ThrowIfStopped();
			try
			{
				dairy.WriteRawRecord(record, entryId);
			}
			catch (Exception writeFailure)
			{
				// A replicated record is written before it is applied, so the memory is not
				// ahead here; the journal's tail is, however, whatever the failure left, and
				// this instance appends nothing more to it.
				throw StopServing(writeFailure, entryId);
			}

			// Keep the actor's high-water mark in sync with the journal.
			// ApplyReplicatedEvent advances EntryId for Script and Action
			// records (line 659), but the Define branch in
			// StageManagerHook.ApplyReplicatedEvent short-circuits after the
			// AddKnownActionFromDefine dispatch — it never reaches the
			// max-update inside ActorHandler.ApplyReplicatedEvent. Without
			// this bump the cast's CurrentEntryId would freeze at the Define
			// boundary and the very next Invocation would look like a gap
			// to Stage.ListenReplication ("expected N, got N+1"), even
			// though both records were replicated correctly. Bumping in the
			// canonical Raw-write path makes the invariant uniform: any
			// record landing on disk via WriteRawRecord advances the
			// in-memory EntryId to at least its entry id.
			this.EntryId = Int64.Max(entryId, this.EntryId);
		}

		// A replica applies a replicated record the way rehydration replays the same record
		// from its own journal, because that is what the record is: an act already journaled
		// by the Director, and already written to this replica's journal before it is applied.
		// An act whose domain code failed on the Director is journaled whole, so it fails here
		// the same way; rehydration logs and skips it, and so does the replica. A record that
		// cannot even be prepared here (a body that no longer resolves) is logged and skipped
		// too: rehydration skips it the same way, and refusing it would only stop this replica
		// at a record that its own journal already holds and its next restart replays
		// permissively. Either way the record still counts as applied: the replica's head
		// advances past it and the records after it keep flowing. Only a stopped actor ends
		// the apply, since it serves nothing at all.
		//
		// The replay signal is cleared whatever the outcome: a failure that left it raised
		// would make every later live act of this actor, once promoted, look like a replay.
		internal void ApplyReplicatedEvent(EventData eventData)
		{
			if (eventData == null) throw new ArgumentNullException(nameof(eventData));

			EnterWriteLockToServe();
			try
			{
				// A replicated entry is a replay of something already journaled elsewhere;
				// the domain-facing replay signals derive from this flag at its setter
				// (see SymbolTable.RecoveringState).
				symbolTable.RecoveringState = true;
				try
				{
					ReplayReplicatedEvent(eventData);
				}
				catch (Exception preparationFailure)
				{
					Logger.Error(
						$"Replication apply skipped a record that could not be prepared. EntryId={eventData.EntryId}, Cause={preparationFailure.GetType().FullName}: {preparationFailure.Message}",
						preparationFailure);
				}
				finally
				{
					symbolTable.RecoveringState = false;
				}

				this.EntryId = Int64.Max(eventData.EntryId, this.EntryId);
			}
			finally
			{
				rwLock.ExitWriteLock();
			}
		}

		private void ReplayReplicatedEvent(EventData eventData)
		{
			ArgumentNullException.ThrowIfNull(eventData);

			Parser parser = ParsersPool.Rent();
			Parameters scriptParameters = null;
			try
			{
				Program program;

				switch (eventData)
				{
					case ScriptEventData scriptEvent:
						if (String.IsNullOrEmpty(scriptEvent.Script)) throw new LanguageException("Script cannot be null or empty");
						parser.SetSource(scriptEvent.Script);
						program = parser.Rehydrate();
						// Honor the actor's real execution policy (see GenerateAndRentProgram):
						// an AlwaysCompiled actor must run the replayed script compiled.
						program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
						scriptParameters = ParametersPool.Rent();
						program.Parameters = scriptParameters;
						program.SolveParameters(program.Parameters);
						break;

					case ActionEventData actionEvent:
						// Phase 5 of the Action refactor: the legacy "Action with ID X
						// does not exist in the cache" throw is dropped. By construction
						// of Fase 4 (atomic Define + Invocation write, monotonic
						// entry-id order, replay processes Define entries via
						// AddKnownActionFromDefine), the cache is always populated by
						// the time we reach an Invocation row. A defensive early
						// return covers the otherwise-unreachable orphan path.
						if (!actionCommands.TryGetValue(actionEvent.ActionId, out CommandCacheEntry cacheEntry))
						{
							return;
						}
						program = cacheEntry.Program;
						program.Parameters.LoadArguments(actionEvent.Arguments);
						break;

					default:
						throw new LanguageException($"Unsupported event data type: {eventData.GetType().Name}");
				}

				// Now is a SYSTEM parameter excluded from the journal; on rehydration it is
				// re-injected from the journaled OccurredAt (deterministic, not wall-clock).
				// Applies to Script (V1, re-parsed) and Action (V2, reconstructed from the define
				// that already excludes Now). It is injected BEFORE SolveReferences/Perform: on the
				// first Perform, ExecuteExpression calls SolveReferences(program.Parameters)
				// so @Now resolves as a parameter.
				program.Parameters["Now", typeof(DateTime)] = eventData.OccurredAt;

				if (!actionCommands.ContainsAction(program.Script))
					program.SolveReferences(program.Parameters, withStaticValidation: true);
				else if (!program.IsCompiledMode)
					// Interpreted cached Action: rebind the @parameter Ids to this
					// invocation's arguments before the interpreted Perform. See the
					// matching comment in the EventSourcingStorage resolver stage.
					program.SolveParameters(program.Parameters);

				try
				{
					Perform(program, program.Parameters);
				}
				catch (Exception actFailure)
				{
					// The act failed as it failed on the Director, which journaled it whole:
					// its partial effects stand, as they stand there (Perform already took
					// back what the act said).
					Logger.Error(
						$"Replication apply skipped a failed act, as rehydration does. EntryId={eventData.EntryId}, Cause={actFailure.GetType().FullName}: {actFailure.Message}",
						actFailure);
					return;
				}

				// B.1c: free the resolved AST of compiled cached Actions during
				// replay so post-restart memory is lean. ActionEventData only —
				// the program is the actionCommands entry. ScriptEventData
				// programs are ephemeral (discarded when this method returns) and
				// under AlwaysCompiled could be published-for-matching elsewhere,
				// so leave them untouched.
				if (eventData is ActionEventData)
					program.ReleaseStatements(this.DatabaseType);
			}
			finally
			{
				if (scriptParameters != null) ParametersPool.Return(scriptParameters);
				ParsersPool.Return(parser);
			}
		}

		internal bool TryGetAction(int actionId, out CommandCacheEntry entry)
		{
			if (actionId < 0)
			{
				Debug.WriteLine($"[ActorHandler.TryGetAction] Invalid actionId: {actionId}");
				entry = null;
				return false;
			}

			bool found = actionCommands.TryGetValue(actionId, out entry);

			if (!found)
			{
				Debug.WriteLine($"[ActorHandler.TryGetAction] ActionId {actionId} not found in cache");
			}

			return found;
		}

		internal void ReturnProgram(Program rentedProgram)
		{
			if (!actionCommands.ContainsAction(rentedProgram.Script))
			{
				ParametersPool.Return(rentedProgram.Parameters);
			}
		}

		// One unit of work flowing through the rehydration pipeline (parse -> resolve
		// -> exec). It distinguishes the two replay shapes because they have opposite
		// ownership of the mutable execution state:
		//
		//  - ScriptEvent: a FRESH Program that OWNS its own rented Parameters. It is
		//    safe to bind/execute it in any stage — no other unit shares it.
		//
		//  - Action invocation: the SHARED cached Program (one instance per ActionId,
		//    reused across every invocation). Its Parameters must NOT be mutated in the
		//    concurrent parse/resolve stages: multiple invocations of the same ActionId
		//    are in flight at once, and an in-place LoadArguments for a LATER invocation
		//    would overwrite the values an EARLIER one has not executed yet — collapsing
		//    every replayed invocation to the last one's values (the multi-event tell
		//    dedup bug). So the raw per-invocation arguments ride along here and are bound
		//    to the shared Program only inside the single-threaded execution stage, where
		//    LoadArguments -> (SolveParameters) -> Perform runs to completion for one
		//    invocation before the next begins.
		internal readonly struct RehydrationUnit
		{
			internal readonly Program Program;
			internal readonly bool IsSharedCachedAction;
			internal readonly string ActionArguments;
			internal readonly DateTime OccurredAt;
			internal readonly long EntryId;

			// ScriptEvent: fresh, self-owned program (Now/EntryId already applied).
			internal RehydrationUnit(Program program, long entryId)
			{
				Program = program;
				IsSharedCachedAction = false;
				ActionArguments = null;
				OccurredAt = default;
				EntryId = entryId;
			}

			// Action invocation over the shared cached program: defer the per-invocation
			// binding (args + Now + EntryId) to the execution stage.
			internal RehydrationUnit(Program sharedProgram, string actionArguments, DateTime occurredAt, long entryId)
			{
				Program = sharedProgram;
				IsSharedCachedAction = true;
				ActionArguments = actionArguments;
				OccurredAt = occurredAt;
				EntryId = entryId;
			}
		}

		// Apply a shared cached-Action invocation's per-invocation state — the argument
		// values, the journaled Now (re-injected from OccurredAt), and the EntryId — to
		// the shared cached Program. This MUST run single-threaded with respect to that
		// Program: the rehydration EXEC stage and the serial follower replay both satisfy
		// this. It is deliberately NOT called from the concurrent parse/resolve stages,
		// where a later invocation of the same ActionId would overwrite an earlier one's
		// arguments before it executed (the multi-event tell dedup collapse). It does not
		// call SolveParameters — the callers add that where their execution model needs it.
		internal void ApplyActionInvocationArguments(Program sharedProgram, string arguments, DateTime occurredAt, long entryId)
		{
			sharedProgram.Parameters.LoadArguments(arguments);
			sharedProgram.Parameters["Now", typeof(DateTime)] = occurredAt;
			sharedProgram.EntryId = entryId;
		}

		internal RehydrationUnit GenerateAndRentProgram(EventData eventData)
		{
			switch (eventData)
			{
				case ScriptEventData executable:

					if (String.IsNullOrEmpty(executable.Script)) throw new LanguageException("Script cannot be null or empty");

					parserForRecovering.SetSource(executable.Script);

					Program program = parserForRecovering.Rehydrate();

					// Symmetry with PrepareCommand: the
					// live path always calls SetContextInfo() after parsing so that
					// each Statement has its Program backref. We replicate it here after
					// Rehydrate() so the rehydrated program is structurally
					// identical to the freshly-parsed one and the visitors that rely on
					// statement.Program (today EvalStatement) do not fail silently during
					// rehydration.
					program.SetContextInfo();

					// Honor the actor's real execution policy, exactly as the live script path
					// does (PrepareCommand: AdjustCompilationMode(useInterpretedMode: true,
					// this.CompiledModePolicy)). Rehydrate() leaves the program interpreted
					// (IsCompiledMode = false); without this an AlwaysCompiled actor would run the
					// replayed script via Perform -> ExecuteExpression while its Ids report
					// interpreted mode, throwing "Cannot generate Expression-based storage in
					// interpreted mode". Under Automatic/AlwaysInterpreted the mode stays
					// interpreted (unchanged behavior); only AlwaysCompiled is corrected.
					program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);

					program.Parameters = ParametersPool.Rent();

					program.SolveParameters(program.Parameters);

					// Now is a SYSTEM parameter excluded from the journal; it is re-injected
					// from the journaled OccurredAt. Safe to apply here because this program
					// instance is exclusive to this event.
					program.Parameters["Now", typeof(DateTime)] = eventData.OccurredAt;
					program.EntryId = eventData.EntryId;

					return new RehydrationUnit(program, eventData.EntryId);

				case ActionEventData executable:

					if (executable.ActionId < 0) throw new LanguageException("ActionId cannot be negative");

					// An EMPTY arguments blob is NOT rejected here: it is the canonical encoding
					// of a zero-argument invocation (see Parameters.LoadArguments), and whether a
					// blob matches an invocation depends on the TARGET Action's parameter list —
					// known only at the binding stage. Rejecting it eagerly dropped every
					// invocation of a parameterless Action during replay; permissive rehydration
					// logged the failure and continued, so the actor recovered a state silently
					// missing those acts.

					// Phase 5 of the Action refactor: the legacy "Action with ID X
					// does not exist in the cache" throw is dropped. The cache is
					// always populated by the time an Invocation is processed (atomic
					// Define + Invocation write, monotonic ordering, replay populates
					// via AddKnownActionFromDefine). A defensive early return covers
					// the otherwise-unreachable orphan path — caller must tolerate
					// a null Program (subsequent code is short-circuited).
					if (!actionCommands.TryGetValue(executable.ActionId, out CommandCacheEntry commandCache))
					{
						return default;
					}

					// Do NOT LoadArguments into the shared cached program here. This runs in
					// the concurrent parser stage while other invocations of the SAME ActionId
					// are still queued for execution; an in-place mutation would clobber their
					// not-yet-executed values. The binding is deferred to the single-threaded
					// execution stage (see the executionTask), carrying the raw args along.
					return new RehydrationUnit(commandCache.Program, executable.Arguments, eventData.OccurredAt, eventData.EntryId);

				default:
					throw new LanguageException($"Unsupported event data type: {eventData.GetType().Name}");
			}
		}


		string IActorEventJournalClient.ActorName => this.Name;

		long IActorEventJournalClient.GetLastProcessedEntryId(int followerId) => dairy.GetLastProcessedEntryId(followerId);

		private long _onePercentEquivalentAdvance = Int64.MaxValue;
		void IActorEventJournalClient.BeginJournalReplay(long totalEventsToApply)
		{
			if (totalEventsToApply < 0) throw new LanguageException($"Total events to apply '{totalEventsToApply}' cannot be negative.");

			_onePercentEquivalentAdvance = (long)(totalEventsToApply / 100.0 + 1.0);
		}

		bool IActorEventJournalClient.CanContinueReplay(long currentEntryId)
		{
			return true;
		}

		void IActorEventJournalClient.ReplayEvent(EventData retornableEventData)
		{
			ArgumentNullException.ThrowIfNull(retornableEventData);

			// The actor accepts replayed records only while one of its own rehydration
			// pipelines is open; the queue is released when that pipeline closes. A record
			// arriving afterwards means some reader is still delivering to the actor after
			// its replay ended — the record has nowhere to go and would be lost. Named here
			// rather than left as a dereference of a released field, because the backends
			// that log-and-continue per batch would otherwise surface it as a bare
			// NullReferenceException and keep going with an incomplete replay.
			var queue = eventsQueue;
			if (queue == null)
				throw new LanguageException(
					$"Actor '{Name}' received a journal record to replay while no rehydration is in progress. "
					+ "A replay's destination belongs to the read that opened it: a reader delivering to this "
					+ "actor must do so within the rehydration it started.");

			queue.Add(retornableEventData);
		}

		void IActorEventJournalClient.EndJournalReplay(bool forcedToEnd)
		{
			if (this.OnLeaderInitialization != null) this.OnLeaderInitialization();
		}

		internal async Task EventSourcingStorageAsync(DatabaseType dbType, string connection, string needsUniqueIdentifierForPaymentHub)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connection);


			bool qaAndStageNeedsToGenerateAnUniqueReferenceBecauseTheyUseSamePaymentHub = needsUniqueIdentifierForPaymentHub != PRODUCTION_DOES_NOT_NEED_IT;
			if (!qaAndStageNeedsToGenerateAnUniqueReferenceBecauseTheyUseSamePaymentHub)
				Debug.WriteLine($"Recovering state in Production mode...");
			else
				Debug.WriteLine("Recovering state in NOT Production mode...");

			rwLock.EnterWriteLock();
			try
			{
				// The domain-facing replay signals derive from this flag at its setter
				// (see SymbolTable.RecoveringState).
				symbolTable.RecoveringState = true;

				dairy = new Diary(dbType, connection, this);
				WireRecordNotificationDeferral(dairy);
				await dairy.RehydrateFromEventAsync();
			}
			finally
			{

				rwLock.ExitWriteLock();
			}
			symbolTable.RecoveringState = false;

			// Attention mechanism: same post-replay reconciliation as the primary path.
			RearmPendingAppointments();

			if (this.OnAfterRecovering != null) this.OnAfterRecovering(dbType, connection, this.Name, this.EntryId);
		}


		private readonly ReaderWriterLockSlim rwLock = new ReaderWriterLockSlim();
		private readonly SemaphoreSlim _block = new SemaphoreSlim(1, 1);
		private static string runningScript = "";

		// Fail-stop. A journal write that fails while the process lives leaves the memory
		// ahead of the journal: the act already ran, and the journal may not hold it. From
		// then on this instance serves nothing, so nobody observes a state the journal
		// cannot rebuild, nothing is admitted because of it, and nothing it would cause is
		// recorded on top of it. The answer is the one a crash at that instant gives: the
		// in-memory instance is dead, the journal is what remains, and the actor comes back
		// by being rebuilt from it (the host exits this instance and opens a new one on the
		// same storage, the recovery path a restart already uses).
		//
		// Set once, by the act whose write failed, while it still holds the write lock, and
		// never cleared on this instance. Every serving entry checks it AFTER taking its
		// lock (EnterWriteLockToServe / EnterReadLockToServe): a request that queued behind
		// the failing act wakes up after the fault is set and is refused without reading or
		// touching the state that act left.
		private volatile Exception journalFailure;
		private long failedWriteEntryId;

		internal bool IsStopped => journalFailure != null;

		// Test/introspection: requests parked on the actor's lock right now. A test waits on
		// it to know that a request is queued behind an act in flight.
		internal int RequestsWaitingOnTheLock => rwLock.WaitingReadCount + rwLock.WaitingWriteCount;

		internal ActorStoppedException StoppedRefusal()
		{
			Exception failure = journalFailure;
			if (failure == null) throw new LanguageException($"Actor '{Name}' is serving; there is no stop to report.");

			return new ActorStoppedException(Name, isTheFailedWrite: false,
				$"Actor '{Name}' stopped serving: the journal write of EntryId={failedWriteEntryId} failed after the act ran in memory, " +
				"so its memory may be ahead of its journal. It refuses every command and query until it is rebuilt from its journal: " +
				"exit this instance and open a new actor on the same storage.",
				failure);
		}

		private void ThrowIfStopped()
		{
			if (journalFailure != null) throw StoppedRefusal();
		}

		private void EnterWriteLockToServe()
		{
			rwLock.EnterWriteLock();
			if (journalFailure == null) return;

			rwLock.ExitWriteLock();
			throw StoppedRefusal();
		}

		private void EnterReadLockToServe()
		{
			rwLock.EnterReadLock();
			if (journalFailure == null) return;

			rwLock.ExitReadLock();
			throw StoppedRefusal();
		}

		// Called by the writer whose journal write failed, with the write lock held (the
		// replicated-record path, whose memory is not ahead, holds none). Everything the act
		// queued for after its commit is dropped -- the tells it would hand over, the
		// commitments it would arm -- since that commit never happened, and the journal is
		// let go of the way a crash leaves it, so that nothing of this instance reaches it
		// again. Returns what the failing caller receives.
		private ActorStoppedException StopServing(Exception failure, long entryId)
		{
			ArgumentNullException.ThrowIfNull(failure);

			if (journalFailure == null)
			{
				failedWriteEntryId = entryId;
				journalFailure = failure;
			}

			symbolTable.DiscardPendingTells();
			symbolTable.DiscardPendingArmings();
			dairy?.Abandon();

			PuppeteerDiagnostics.ActorStops.Add(1, PuppeteerDiagnostics.ActorTag(Name));
			PuppeteerDiagnostics.ReportToOperator(Logger, "ACTOR STOPPED",
				$"Actor '{Name}' stopped serving: the journal write of EntryId={entryId} failed ({failure.Message}). " +
				"It refuses every request until it is rebuilt from its journal.",
				failure);

			return new ActorStoppedException(Name, isTheFailedWrite: true,
				$"Actor '{Name}' stopped serving: the journal write of this act (EntryId={entryId}) failed after it ran in memory. " +
				"Whether the act is recorded is the journal's to tell: rebuild the actor from its journal (exit this instance and " +
				"open a new actor on the same storage) and ask it.",
				failure);
		}

		// Re-entrancy contract of the actor's lock, stated instead of leaked. A command
		// owns the write lock for its WHOLE body (PerformCmd / PerformCmdAsync /
		// PerformCheckThenCmd) and a read-only surface owns the read lock (PerformQry /
		// PerformChk / PerformEmit). So C# that a body invoked — a puppet method, a
		// persistence hook — calling back into THIS SAME actor to perform another command is a
		// recursive acquisition on the same thread. The BCL answers that with a bare
		// LockRecursionException that names neither the actor, nor the command, nor the
		// alternative; from a read lock it is worse ("write lock may not be acquired with
		// read lock held"), and on the async path the nested _block.WaitAsync would not
		// throw at all, it would deadlock.
		//
		// Re-entrancy stays forbidden BY DESIGN, and not merely for lack of a recursive
		// lock: the nested entry could rebind the cached Program the command in flight is
		// executing (one per Action, shared by its invocations), and its journal entry
		// would land inside the commit scope of the outer one. So the nested call is
		// rejected here with a typed error that names the supported shapes.
		//
		// The contract covers every perform surface, not only the command. A `perform` is one
		// of PerformChk / PerformCommand / PerformEnact / PerformQry — an Enact rides on the
		// command path, so it is guarded there — and over those surfaces:
		//   * no perform may nest another perform,
		//   * no perform may nest a Reaction,
		//   * a Reaction may nest one perform AT A TIME: its check takes and RELEASES the read
		//     lock before its command takes the write lock. Sequential, never overlapping, so
		//     a Reaction's own perform reaches this guard holding nothing and passes.
		// The first two rules are derivable from the lock, and derivable EXACTLY, because
		// ReaderWriterLockSlim reports ownership PER THREAD: a second caller arriving on a
		// different thread holds nothing here and is serialized by the lock instead. That is
		// ordinary concurrency and stays legal — nesting means same thread AND same actor.
		//
		// Reading the actor mid-perform is not merely a lock problem, which is why the query
		// and check surfaces are refused rather than allowed to read: while the verb is in
		// flight there is no settled state to observe. Its journal entry is not committed, so
		// a nested read would see state mid-mutation and a nested Reaction would walk a
		// journal whose current entry does not exist yet.
		internal const string PERFORM_COMMAND = "command";
		internal const string PERFORM_QUERY = "query";
		internal const string PERFORM_CHECK = "check";
		internal const string PERFORM_EMIT = "reaction's emit";
		internal const string PERFORM_REACTION = "reaction";

		private void GuardAgainstNestedPerform(string inbound, string script)
		{
			if (!rwLock.IsWriteLockHeld && !rwLock.IsReadLockHeld) return;

			string holder = rwLock.IsWriteLockHeld
				? "a command"
				: "a query, a check or a reaction's emit";

			string holderNoun = rwLock.IsWriteLockHeld ? "command" : "read-only perform";

			string advice;
			if (inbound == PERFORM_COMMAND)
			{
				advice =
					"A command's body — including any C# it invokes — must not perform another command on its OWN actor. " +
					"Supported instead: (a) let the act the body already journals be the anchor and declare a Reaction over " +
					"this actor's own journal (it runs after the commit, on its own thread; Outbox.Emit records durably and " +
					"Program.Emit pushes to the reaction's OutputTarget), or (b) perform the command on a DIFFERENT actor, " +
					"which is legal from inside a command body.";
			}
			else if (inbound == PERFORM_REACTION)
			{
				advice =
					"A Reaction observes the journal AFTER the commit, on its own thread, so it cannot be driven from " +
					"inside the very perform it would observe — that entry does not exist yet. Supported instead: declare " +
					"the Reaction as a Cue and let the commit trigger it, or call Execute from outside any perform.";
			}
			else
			{
				advice =
					$"A perform is not re-entrant: the {holderNoun} in flight owns this actor until it completes, and " +
					"while it is in flight there is no settled state to read. Supported instead: read what the body " +
					$"already has in the SAME script, or perform the {inbound} on a DIFFERENT actor.";
			}

			// A Reaction is named, not scripted, so the subject of the sentence changes with it.
			string subject = inbound == PERFORM_REACTION
				? $"The attempted Reaction was: {script}."
				: $"The attempted script was: {script}.";

			throw new LanguageException(
				$"Actor '{this.Name}' cannot perform a nested {inbound}: this thread is already executing {holder} " +
				$"on this same actor, which owns the actor's lock until it completes. {subject} " +
				advice);
		}

		// Rule 2 of the contract above, reached from the Reaction execution chokepoint
		// (Reaction.Execute, which both Reactions.Execute and the Cued/Continuous path funnel
		// through). The Reaction is named instead of a script because that is what an author
		// would recognise here.
		internal void GuardAgainstNestedReaction(string reactionName)
		{
			GuardAgainstNestedPerform(PERFORM_REACTION, reactionName);
		}

		internal string RunningScript
		{
			get
			{
				return runningScript;
			}
		}

		internal bool ItsANewOne { get; private set; }

		bool IActorEventJournalClient.IsNew
		{
			set
			{
				this.ItsANewOne = value;
			}
		}


		internal long EntryId { get; private set; }

		internal long CurrentEntryId => EntryId;

		private long TakeAndIncrementEntryId()
		{
			return ++EntryId;
		}

		// === Misfire plane ===
		//
		// A verb that passes its precondition, is enacted, and then fails is journaled
		// WHOLE and WITHOUT an error tag: the journal is a faithful record of attempted
		// verbs, not a channel for error metadata. The verdict on that attempt travels
		// here instead, keyed by the EntryId the attempt occupies, so a reader can join
		// the two without either one contaminating the other.
		//
		// Subscribers receive the verdict AFTER the exclusive section has been released
		// (their work is not charged to the actor's single-writer critical path) and
		// BEFORE the original exception reaches the caller, which is still the party
		// responsible for answering the failed request.
		internal event Action<Misfire> MisfireObserved;

		// True when the failed call actually reserved an entry, i.e. when the failure
		// happened at or after `Perform` and therefore left an attempted verb in the
		// journal to speak about.
		//
		// The test is the entry id counter, read against a value taken INSIDE the same
		// exclusive section: the enact reserves its id before executing, so a counter
		// that advanced means the verb was pronounced. A counter that did not advance
		// means the call died while preparing -- it never became an act, it left no
		// entry, and there is no id to key a verdict to. Reading the counter after the
		// lock is released would be a different question with a plausible-looking
		// answer: another command may have advanced it, and the verdict would be
		// attributed to an innocent entry.
		//
		// Covers two failures that share this shape: the verb misfired while executing,
		// and the verb executed but failed while being journaled. The latter is the
		// executed-not-persisted window; it is reported here too because a reader asking
		// "what happened at this id" deserves an answer in both cases.
		private bool TryCaptureMisfire(long entryIdBeforeEnact, DateTime occurredAt,
			Exception enactException, Program program, out Misfire misfire)
		{
			// A misfire is a failed act that the journal RECORDS. An act whose journal write
			// failed is not one: the actor stopped serving, and the journal is what says
			// whether the act exists at all.
			if (enactException == null || program == null || this.EntryId <= entryIdBeforeEnact
				|| enactException is ActorStoppedException)
			{
				misfire = null;
				return false;
			}

			misfire = Misfire.From(this.Name, this.EntryId, occurredAt, enactException, program.GetCommandErrorLine());
			return true;
		}

		// The live path: the verdict is also left on the failure it describes, so the
		// invocation that rethrows it can tell the host which entry the failed act occupies.
		private void RaiseMisfire(Misfire misfire, Exception failure)
		{
			ArgumentNullException.ThrowIfNull(failure);

			if (misfire != null) MisfireTrail.Attach(failure, misfire);
			RaiseMisfire(misfire);
		}

		// Dispatches a captured verdict. Never called while holding the write lock.
		// An observer that throws must not turn a domain failure into an engine
		// failure, nor mask the original exception on its way to the caller.
		private void RaiseMisfire(Misfire misfire)
		{
			if (misfire == null) return;

			Action<Misfire> observers = MisfireObserved;
			if (observers == null) return;

			try
			{
				observers(misfire);
			}
			catch (Exception observerException)
			{
				Logger.Error(
					$"A misfire observer threw while handling EntryId={misfire.EntryId}. The engine continues and the original failure still reaches the caller.",
					observerException);
			}
		}

		private int _currentActionId = 0;
		private int TakeAndIncrementActionId()
		{
			return ++_currentActionId;
		}


		// Playbill final refactor: V1 entry path. The (ip, user) signature survives for compat
		// with StageManagerHook.PerformCmd(script) but the values are ignored — ip/user no longer
		// travel as script parameters. The Now injection (V1 backward compat) is done by
		// the PerformCmd(script, parameters, now) overload after PrepareCommand so as not to
		// alter the IsScript/IsNewAction decision.
		internal string PerformCmd(string script, string ip, string user)
		{
			Parameters parameters = ParametersPool.Rent();

			var result = PerformCmd(script, parameters);

			ParametersPool.Return(parameters);

			return result;
		}

		private enum JournalEntry
		{
			Unknown,
			IsExistingAction,
			IsNewAction,
			IsScript
		}

		internal static readonly Parameters EMPTY_PARAMETERS = EmptyParameters();

		// Phase 4.5 + Playbill final refactor: EMPTY_PARAMETERS no longer preloads ip/user
		// (removed from the journal) nor Now (no longer a system param — only the V1 entry path
		// injects it via the indexer; V2 declares Now explicitly if the script needs it).
		private static Parameters EmptyParameters()
		{
			Parameters parameters = new Parameters();
			return parameters;
		}



		bool IActorEventJournalClient.IsActionKnown(int actionId)
		{
			if (actionId < 0) throw new ArgumentNullException(nameof(actionId));
			return actionCommands.ContainsAction(actionId);
		}

		void IActorEventJournalClient.AddKnownAction(int actionId, string actionScript, string parameters)
		{
			if (actionId < 0) throw new ArgumentNullException(nameof(actionId));
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actionScript);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(parameters);

			this._currentActionId = Int32.Max(actionId, this._currentActionId);


			Parser parser = ParsersPool.Rent();

			parser.SetSource(actionScript);
			Program program = parser.Parse(isQuery: false, isCheck: false);

			ParsersPool.Return(parser);

			program.SetContextInfo();
			// Honor the actor's real execution policy (see AddKnownActionFromDefine): an
			// AlwaysInterpreted actor must materialize this cached Action interpreted so
			// its @parameter Ids bind on the interpreted replay path.
			program.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
			program.Parameters = new Parameters(parameters);
			// An interpreted cached Action resolves its references on its first use, in
			// journal order (see AddKnownActionFromDefine).
			if (!program.IsCompiledMode)
				program.ResolveReferencesOnFirstUse();
			// A2: same frozen signature as the Define-replay path (AddKnownActionFromDefine).
			// An Action materialized through this route must not leave an observing Reaction
			// without the authoritative types of the globals its body references.
			_ = actionCommands.Add(actionId, actionScript, program, program.Parameters, program.Parameters.ParametersAsString(), FreezeGlobalSignature(actionScript, program.Parameters));
		}

		// Phase 4 of the Action refactor (project_puppeteer_action_refactor_plan.md):
		// populates the action cache from a Define entry encountered during replay.
		// The Define entry carries the canonical DSL sentence
		//   `define action <id> (params) as <body> end;`
		// which Phase 1's parser reads back as a Program containing one
		// DefineActionStatement. We extract the body and build a Program for just
		// the body (not the wrapper), the same shape the live cache stores.
		//
		// Cache key: the canonical body text (= program.ConvertToString of the body
		// statements). Q1 = (a) signed at start of Phase 4: post-replay, a write
		// path that re-encounters the same logical body re-resolves to this cached
		// entry (by canonicalising its parsed program before lookup).
		void IActorEventJournalClient.AddKnownActionFromDefine(int actionId, string defineStatementText)
		{
			if (actionId < 0) throw new ArgumentNullException(nameof(actionId));
			ArgumentNullException.ThrowIfNullOrWhiteSpace(defineStatementText);

			this._currentActionId = Int32.Max(actionId, this._currentActionId);

			Parser definePass = ParsersPool.Rent();
			definePass.SetSource(defineStatementText);
			Program defineProgram = definePass.Parse(isQuery: false, isCheck: false);
			ParsersPool.Return(definePass);

			DefineActionStatement defineStmt = defineProgram.Collect<DefineActionStatement>().FirstOrDefault();
			if (defineStmt == null)
			{
				throw new LanguageException($"AddKnownActionFromDefine: parsed Define statement text did not yield a DefineActionStatement (actionId={actionId}). Text: '{defineStatementText}'");
			}

			// Body text = each body statement rendered with Statement.Write at tabs=0 in
			// IN_MEMORY mode. The Define body was journaled carrying the output statements
			// the author wrote, so the parsed defineStmt.Body still holds them and this
			// re-render reproduces the authored body exactly.
			System.Text.StringBuilder bodySb = new System.Text.StringBuilder();
			foreach (Statement source in defineStmt.Body)
			{
				source.Write(bodySb, 0, DatabaseType.IN_MEMORY);
			}
			string bodyText = bodySb.ToString();

			// Re-parse the authored body as a standalone Program — that is what the
			// cache stores. Side-stepping a Program "shrink" operation keeps the AST
			// path uniform with the live cache miss path.
			Parser bodyPass = ParsersPool.Rent();
			bodyPass.SetSource(bodyText);
			Program bodyProgram = bodyPass.Parse(isQuery: false, isCheck: false);
			ParsersPool.Return(bodyPass);

			bodyProgram.SetContextInfo();
			// Honor the actor's real execution policy. The live cache-miss path builds
			// the same Action with this.CompiledModePolicy (PrepareCommand),
			// so an AlwaysInterpreted actor must materialize this replayed Action
			// interpreted as well. Hardcoding Automatic left the cached Action COMPILED
			// while Perform ran it via Execute() (the interpreted walker never calls
			// ExecuteExpression, the only path that lazily resolves a compiled Action), so
			// its @parameter Ids were never bound and replay threw "Variable '<param>'
			// has not been defined". This also aligns the tell-bearing corollary: a body
			// with a tell is interpreted (IsCompiledMode = !ContainsTell) under any policy.
			bodyProgram.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);

			string parametersDeclarationText = Parameters.CanonicalDeclarationsToParametersString(defineStmt.ParametersText);
			// A ZERO-parameter header — `define action <id> () as ... end;` — must still yield an
			// EMPTY set, never null: the replay binding path dereferences Program.Parameters once
			// per invocation (ApplyActionInvocationArguments, ApplyReplicatedEvent) and so does
			// every Reaction observing the Action, so a null left a parameterless Action's
			// invocation unreplayable.
			bodyProgram.Parameters = new Parameters(parametersDeclarationText);

			// The `define action` canonical header EXCLUDES the system parameter Now
			// (UserParametersAsCanonicalText / ArgumentsAsString drop it, symmetric with the
			// live path where Now is injected via SetNow and re-injected on replay from the
			// journaled OccurredAt). A parametric body that references Now must nonetheless
			// reconstruct the SAME Parameters shape the live command had: without the Now slot
			// present here, the interpreted reference resolution below binds every @parameter
			// Id EXCEPT Now, leaving the body's Now reference unresolved against a signature
			// that no longer declares it. The per-invocation value injection
			// (Parameters["Now"] = OccurredAt) then arrives too late, because a known Action
			// does NOT re-run SolveReferences per invocation (only SolveParameters). Restore
			// the slot so the interpreted resolver binds Now as a parameter, exactly as live.
			// Compiled Actions resolve lazily on first Perform from the injected value and do
			// not depend on this, but keeping the reconstructed shape faithful is
			// policy-invariant — the CompilationModePolicy must not alter journal semantics.
			if (bodyProgram.ReferencesNow)
			{
				bodyProgram.Parameters ??= new Parameters();
				bodyProgram.Parameters.EnsureNowSlot();
			}

			// An interpreted cached Action is executed by Program.Execute() on every
			// replayed invocation, and that walker binds each @parameter Id from the
			// resolved idParameters (SolveParameters -> Id.DeclareAsLocalParameter, gated
			// on !IsCompiledMode). Resolve the references once here — the replay analog of
			// the live cache-miss SolveReferences — so idParameters is populated for the
			// per-invocation SolveParameters at the replay sites. Its references are
			// resolved on its first use, not here: the Define is read on the journal-reader
			// thread while the entries before it may still be queued in the replay
			// pipeline, so a global those entries create does not exist yet and the body
			// bound it as a fresh, empty symbol. Resolved on first use, it binds in journal
			// order on the execution stage, as a compiled Action already does inside
			// ExecuteExpression.
			if (!bodyProgram.IsCompiledMode && bodyProgram.Parameters != null)
				bodyProgram.ResolveReferencesOnFirstUse();

			// Key by the DatabaseType-consistent canonical render so the live command path
			// (PrepareCommand, which keys by the same render)
			// resolves this rehydrated Action on the first re-issue instead of journaling a
			// duplicate Define. The render is a parse -> render fixed point, so the key
			// computed here equals the one the live path computes for the same body. The
			// cache key uses this actor's DatabaseType so both paths agree regardless of
			// backend.
			string cacheKey = bodyProgram.ConvertToString(this.DatabaseType);

			// A2 (reactions ref-resolution): a Reaction observing this Action reuses its
			// frozen { globalName -> ForcedType } map to seed its own symbol table, so its
			// reference resolution no longer depends on which events it replayed. During a
			// replay drain the Define is read while the entries before it are still being
			// applied, on a thread other than the stages that apply them: resolving the
			// probe here would declare the body's globals in the actor's symbol table
			// concurrently with those stages and freeze types that do not exist yet. The
			// freeze waits for the end of the drain (FinishDeferringGlobalSignatures).
			lock (deferredGlobalSignaturesGate)
			{
				if (deferredGlobalSignatures != null)
				{
					CommandCacheEntry deferredEntry = actionCommands.Add(actionId, cacheKey, bodyProgram, bodyProgram.Parameters, bodyProgram.Parameters.ParametersAsString());
					deferredGlobalSignatures.Add(new DeferredGlobalSignature(deferredEntry, bodyText, new Parameters(parametersDeclarationText)));
					return;
				}
			}

			IReadOnlyDictionary<string, Type> globalSignature = FreezeGlobalSignature(bodyText, bodyProgram.Parameters);
			_ = actionCommands.Add(actionId, cacheKey, bodyProgram, bodyProgram.Parameters, bodyProgram.Parameters.ParametersAsString(), globalSignature);
		}

		// Actions materialized from a Define entry while a replay drain runs, whose global
		// signature is frozen once the drain is over. Non-null only while a drain runs.
		private readonly object deferredGlobalSignaturesGate = new object();
		private List<DeferredGlobalSignature> deferredGlobalSignatures;
		private int globalSignatureDeferralDepth;

		private readonly struct DeferredGlobalSignature
		{
			internal readonly CommandCacheEntry Entry;
			internal readonly string BodyText;
			internal readonly Parameters ShapeParameters;

			internal DeferredGlobalSignature(CommandCacheEntry entry, string bodyText, Parameters shapeParameters)
			{
				Entry = entry;
				BodyText = bodyText;
				ShapeParameters = shapeParameters;
			}
		}

		// Called by the thread that holds the write lock before a replay drain starts its
		// journal reader.
		private void StartDeferringGlobalSignatures()
		{
			lock (deferredGlobalSignaturesGate)
			{
				if (globalSignatureDeferralDepth++ == 0) deferredGlobalSignatures = new List<DeferredGlobalSignature>();
			}
		}

		// Called by the thread that holds the write lock once the journal reader and every
		// replay stage have finished, so the probes resolve single-threaded against the state
		// the drain reconstructed. A drain that failed stops deferring without freezing.
		private void FinishDeferringGlobalSignatures(bool freeze)
		{
			List<DeferredGlobalSignature> pending;
			lock (deferredGlobalSignaturesGate)
			{
				if (globalSignatureDeferralDepth == 0) return;
				if (--globalSignatureDeferralDepth > 0) return;
				pending = deferredGlobalSignatures;
				deferredGlobalSignatures = null;
			}

			if (!freeze) return;
			foreach (DeferredGlobalSignature deferred in pending)
			{
				deferred.Entry.FreezeDeferredGlobalSignature(FreezeGlobalSignature(deferred.BodyText, deferred.ShapeParameters));
			}
		}

		// A2 (reactions ref-resolution): resolve a throwaway copy of the Action body
		// against the actor's symbol table to capture the immutable global signature
		// { name -> ForcedType }. A throwaway Program is used on purpose so the cached
		// Action's own resolution state is never disturbed — compiled Actions resolve
		// lazily inside ExecuteExpression on first Perform, and resolving the cached
		// instance here would race that lazy pass. Runs single-threaded under the write
		// lock: on the live path at admission, and for a replay drain once the drain is
		// over (FinishDeferringGlobalSignatures), never on the journal-reader thread while
		// the replay stages are still applying entries.
		//
		// The probe adopts the actor's compilation policy so its DeclareAsGlobalVariable
		// behaves like the real Action: a compiled probe only BINDS to globals that
		// already exist in the actor's table (no table mutation), while an interpreted
		// probe mirrors the interpreted Define resolution the caller already performs.
		// withStaticValidation:false is enough — SolveReferences populates each global
		// RValue's ForcedType from the actor's symbol entry regardless of validation.
		private IReadOnlyDictionary<string, Type> FreezeGlobalSignature(string bodyText, Parameters shapeParameters)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(bodyText);

			Parser parser = ParsersPool.Rent();
			Program probe;
			try
			{
				parser.SetSource(bodyText);
				probe = parser.Parse(isQuery: false, isCheck: false);
			}
			finally
			{
				ParsersPool.Return(parser);
			}

			probe.SetContextInfo();
			probe.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);

			// A fresh Parameters (rebuilt from the declaration text, DomainLibraries for
			// enum-typed params) keeps the probe's parameter binding from touching the
			// shape Parameters the cached Program holds — which on the LIVE path is the
			// caller's rented bag, still in use right after this returns.
			//
			// Rebuilt from the CANONICAL DECLARATIONS (the same `name:type` header a Define
			// journal entry carries), NOT from ParametersAsString: that form also serializes
			// an Eval parameter's SCRIPT, and a script containing a comma does not survive
			// the ctor's comma-split ("Parameter name is not valid"). The probe only needs
			// the SHAPE — it binds @parameter Ids, it never evaluates one.
			string probeDeclarations = shapeParameters != null
				? Parameters.CanonicalDeclarationsToParametersString(shapeParameters.UserParametersAsCanonicalText())
				: string.Empty;
			Parameters probeParameters = string.IsNullOrEmpty(probeDeclarations)
				? new Parameters()
				: new Parameters(probeDeclarations);

			probe.SolveReferences(probeParameters, withStaticValidation: false);

			Dictionary<string, Type> signature = null;
			foreach (Id id in probe.Collect<Id>())
			{
				if (id.IsGlobalVariable && id.ForcedType != null)
				{
					signature ??= new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase);
					signature[id.Name] = id.ForcedType;
				}
			}

			return signature;
		}


		// What one command needs to run. Each call owns its own: the preparation happens
		// before the write lock, while calls run in parallel, so it cannot live on the actor.
		private class CommandPrepared
		{
			internal string Script;
			internal Program Program;
			internal CommandCacheEntry CacheEntry;
			internal JournalEntry Entry;
			internal string FormatedScriptForDairy;
			internal bool NeedsToSolveParameters;
			internal bool NeedsToSolveReferences;
			// A new Action is registered under this key when it is admitted.
			internal string IdentityKey;
			// The endpoint text differs from the identity key, so admission aliases it.
			internal bool AliasesScript;
			// Issued through the Action interface (ActorV2): an Action even without user parameters.
			internal bool IsActionInterface;
		}

		// Compilation and cache model for Commands (PerformCmd):
		//
		// A script behaves as F(x1,x2,...,xn). The first time it is parsed, all references are resolved
		// (SolveReferences: LValues, RValues, global variables, parameters) and the compiled Program is cached.
		// On subsequent invocations, the compiled lambda F is reused; only the parameters are rebound
		// (SolveParameters) with the new values instance.
		//
		// Cache: actionCommands (by script string).
		// - Script interface (ActorV1) without user parameters: interpreted mode, NOT cached, persisted as a Script in the journal.
		// - Script interface with user parameters, or Action interface (ActorV2) with or without them:
		//   compiled mode, IS cached with an ActionId, persisted as an Action in the journal.
		//
		// The write lock admits one command at a time and blocks every endpoint of the actor, so
		// preparation is split in two halves around it:
		// - PrepareCommand runs BEFORE the lock, in parallel with other calls. It finds the
		//   command's Action in the cache or, on a miss, parses and renders a Program of its
		//   own. It writes nothing shared.
		// - AdmitCommand runs UNDER the lock and decides only what depends on the journal
		//   order: whether the body is a new Action, whose Define must precede every
		//   invocation of it, and which ActionId it takes.
		// Execution then reuses the cached Program, which is safe because commands run one at
		// a time. This differs from PerformQry/PerformChk/PerformEmit, which use a read lock
		// and can run in parallel (see documentation in those methods).
		private CommandPrepared PrepareCommand(string script, Parameters parameters, bool isActionInterface)
		{
			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");
			ArgumentNullException.ThrowIfNull(parameters);

			var command = new CommandPrepared { Script = script, IsActionInterface = isActionInterface };

			// The cache is keyed by the body AND the parameter shape the call bound: a Define
			// fixes the positional list its invocations are journaled against, so a call of a
			// known body that binds another list is a different Action (see ParameterShape).
			if (actionCommands.TryGetValue(script, parameters, out CommandCacheEntry cachedAction))
			{
				// CACHE HIT: the Program was already parsed, compiled and its references resolved.
				// Only the parameters need to be rebound with the new values (SolveParameters).
				UseExistingAction(command, cachedAction);
				return command;
			}

			// CACHE MISS: first time this script is seen.
			Parser parser = ParsersPool.Rent();

			parser.SetSource(script);
			command.Program = parser.Parse(isQuery: false, isCheck: false);

			ParsersPool.Return(parser);

			command.Program.SetContextInfo();

			// HasAnyUserParameter excludes the system Now: the classification only
			// depends on the user parameters (see Parameters.HasAnyUserParameter).
			// The Action interface is excluded too: a command issued through it is an
			// Action whatever its arity. Classifying it by its empty parameter list
			// journaled a verb without arguments as a Script row, which a domain
			// reaction does not observe, so the reaction on that verb never fired.
			if (!isActionInterface && (parameters == EMPTY_PARAMETERS || !parameters.HasAnyUserParameter()))
			{
				// Without user parameters this is a V1 Script: it is journaled as a
				// Script row carrying its canonical text. The command text is NEVER
				// rewritten into a synthesized Action — a rewrite at the text level
				// cannot tell an authored LABEL (an output statement's alias, an
				// upgrade guard's name) from a VALUE, so it silently changed what the
				// command meant.
				command.Entry = JournalEntry.IsScript;
				command.Program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
				command.FormatedScriptForDairy = command.Program.ConvertToString(this.DatabaseType);
				command.NeedsToSolveReferences = RunsInterpreted(command.Program);
				return command;
			}

			// With user parameters this is an Action. One canonical render serves both
			// roles: it is the Script-row payload / Eval re-render base AND the Action
			// IDENTITY key.
			//
			// The render carries the output statements the author wrote. It must: a
			// print is part of the command's OUTPUT contract, so two commands whose
			// mutation is identical but whose prints differ are DIFFERENT Actions and
			// must not share one cached Program (otherwise the second re-issues the
			// first's rendered output). It is also what the journal stores, so the
			// destination replaying an entry rebuilds the body the origin recorded --
			// output statements included, at the position they were authored.
			//
			// The render is DatabaseType-consistent with the rehydration path
			// (AddKnownActionFromDefine, which rebuilds the Action from the journaled
			// Define body): keying both paths by it lets a rehydrated Action be matched
			// -- not duplicated -- on the first live re-issue. The raw text is registered
			// as an alias so repeated identical calls still fast-hit without re-rendering.
			command.FormatedScriptForDairy = command.Program.ConvertToString(this.DatabaseType);
			// A body that renders empty cannot key the cache; fall back to the raw
			// endpoint text so the non-empty-key contract holds.
			string identityKey = string.IsNullOrWhiteSpace(command.FormatedScriptForDairy) ? script : command.FormatedScriptForDairy;
			command.AliasesScript = !string.Equals(identityKey, script, StringComparison.Ordinal);

			// (Assembled Verb) This branch is where a composition becomes a capability
			// rather than a copy. A body already known is journaled as an INVOCATION of
			// the existing Action (IsExistingAction) — identity plus fresh arguments —
			// while a new body is journaled once as its DEFINITION (IsNewAction). One
			// definition, many exercises: the separation the assembled-verb paper
			// measures with two same-body performs and a one-definition journal.
			if (actionCommands.TryGetValue(identityKey, parameters, out CommandCacheEntry existingAction))
			{
				// Same body already known (rehydrated, or a differently-spelled
				// earlier call). Reuse it as an invocation — mirrors the raw cache-hit
				// path above: the Program is already reference-resolved, only the
				// per-call parameters rebind.
				UseExistingAction(command, existingAction);
				return command;
			}

			// A new body, as far as this call can tell. Whether it really is new is decided
			// at admission, under the lock: a concurrent call may admit the same body first.
			command.Entry = JournalEntry.IsNewAction;
			command.IdentityKey = identityKey;
			command.Program.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
			// On a cache miss, SolveReferences is always needed to resolve the program's full
			// structure (LValues, RValues, global variables, parameters).
			command.NeedsToSolveReferences = RunsInterpreted(command.Program);
			return command;
		}

		private void UseExistingAction(CommandPrepared command, CommandCacheEntry action)
		{
			ArgumentNullException.ThrowIfNull(command);
			ArgumentNullException.ThrowIfNull(action);

			command.Entry = JournalEntry.IsExistingAction;
			command.Program = (Program)action.Program;
			command.CacheEntry = action;
			command.IdentityKey = null;
			command.NeedsToSolveReferences = false;
			command.NeedsToSolveParameters = RunsInterpreted(command.Program);
		}

		// A compiled Program resolved its references and bound its parameter slots once, when it
		// was compiled; an interpreted one does both on every run.
		private bool RunsInterpreted(Program program)
		{
			return !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
		}

		// Under the write lock. Returns the command to execute: the prepared one, or a fresh
		// preparation when the Action it found was evicted in between.
		private CommandPrepared AdmitCommand(CommandPrepared command, Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(command);
			ArgumentNullException.ThrowIfNull(parameters);

			if (command.Entry == JournalEntry.IsExistingAction && command.CacheEntry.IsEvicted)
			{
				// The attention mechanism evicted the Action after this call found it. Nothing
				// can evict it again while the lock is held, so preparing anew settles it.
				command = PrepareCommand(command.Script, parameters, command.IsActionInterface);
			}

			// The declaration contract is checked against puppet memory first, before anything
			// below can touch the symbol table: the global signature probe of a new Action
			// resolves its body, and an interpreted resolution declares the slots it writes.
			command.Program.ValidateDeclarationsAgainstPuppetMemory(parameters);

			if (command.Entry == JournalEntry.IsNewAction)
			{
				if (actionCommands.TryGetValue(command.IdentityKey, parameters, out CommandCacheEntry admittedFirst))
				{
					// A concurrent call admitted the same body first: this one is an invocation.
					UseExistingAction(command, admittedFirst);
				}
				else
				{
					// A2 (reactions ref-resolution): freeze the Action's resolved global
					// signature HERE too, not only when a Define is replayed
					// (AddKnownActionFromDefine). A Reaction observing this Action seeds its own
					// symbol table from that map (Reaction.SolveActionReferences); with the map
					// empty it has no authoritative type for a receiver global the body
					// references, so under AlwaysInterpreted its reference resolution failed
					// ("Unknown property or method 'X' on type 'Object'"), the observed action's
					// @parameters reached the matcher unresolved and the match never completed —
					// the projection silently did not fire until a restart replayed the Define.
					// The signature must not depend on whether this process defined the Action or
					// read it back. It reads the actor's globals, so it is taken under the lock.
					command.CacheEntry = actionCommands.Add(
						this.TakeAndIncrementActionId(),
						command.IdentityKey,
						command.Program,
						parameters,
						parameters.ParametersAsString(),
						FreezeGlobalSignature(command.IdentityKey, parameters));
				}
			}

			if (command.AliasesScript) actionCommands.AddScriptAlias(command.Script, command.CacheEntry);
			return command;
		}

		// Write-lock phase timing (LabInstrumentation.WriteLockTimingEnabled). A mark of 0
		// means timing is off, so every call below is a single branch in production.
		private static long StartWriteLockPhaseMark()
		{
			return LabInstrumentation.WriteLockTimingEnabled ? Stopwatch.GetTimestamp() : 0;
		}

		private static void MarkWriteLockPhase(LabInstrumentation.WriteLockPhase phase, ref long mark)
		{
			LabInstrumentation.OnWriteLockPhaseEnded?.Invoke(phase);
			if (mark == 0) return;
			long now = Stopwatch.GetTimestamp();
			LabInstrumentation.AddWriteLockPhaseTicks(phase, now - mark);
			mark = now;
		}

		private static void EndWriteLockHold(long holdMark)
		{
			if (holdMark == 0) return;
			LabInstrumentation.AddWriteLockPhaseTicks(LabInstrumentation.WriteLockPhase.Hold, Stopwatch.GetTimestamp() - holdMark);
			LabInstrumentation.IncrementWriteLockHolds();
		}

		// Prepares the journal's arguments blob outside the write lock. An actor without a
		// journal never writes one, so it pays nothing.
		private JournalArguments PrepareJournalArguments(Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(parameters);
			return dairy == null ? JournalArguments.NotJournaled : parameters.PrepareJournalArguments(this.DatabaseType);
		}

		// Executes the already-prepared program under the write lock.
		// Flow: LoadArguments -> SolveReferences/SolveParameters -> Perform -> persist to the journal.
		// writeNewEntry is false during rehydration (RecoveringState) so events are not re-persisted.
		private string ExecuteCommandWithWriteLock(CommandPrepared commandPrepared, Parameters parameters, JournalArguments journalArguments, DateTime now, string Ip, string User, out long journaledEntryId, bool recomputeEvalParameters = true)
		{
			if (commandPrepared == null) throw new ArgumentNullException(nameof(commandPrepared));
			if (parameters == null) throw new ArgumentNullException(nameof(parameters));
			ArgumentNullException.ThrowIfNull(journalArguments);

			journaledEntryId = 0;
			string result = null;
			bool executionError = false;
			// SuppressReactionJournaling (follower mode, Stage 2): lets the
			// script execute under the write-lock (TellStatement.Execute builds the
			// envelope and enqueues it) but does NOT write to the canonical journal, so the
			// 1-writer invariant is preserved. The PendingTells drain after
			// the lock release dispatches the envelope via Transport just like on
			// the primary. The gate only applies INSIDE a Reaction's .Do(...) Action
			// (InReactionAction == true) — direct user PerformCmds
			// (in production they never reach the follower because the gate is closed,
			// but tests can invoke them) journal normally. Cross-ref:
			// project_follower_materialize_roles.md.
			bool writeNewEntry = dairy != null && !symbolTable.RecoveringState
				&& !(SuppressReactionJournaling && InReactionAction);
			long nextEntryId = -1;
			long phaseMark = StartWriteLockPhaseMark();

			// recomputeEvalParameters:false on the check-then-command path — the WriteLock
			// re-check already evaluated Eval params once (command-time); the command reuses
			// that value instead of re-executing the eval expression.
			commandPrepared.Program.LoadArguments(parameters, recomputeEvalParameters);

			if (commandPrepared.NeedsToSolveReferences) commandPrepared.Program.SolveReferences(parameters, withStaticValidation: true);
			if (commandPrepared.NeedsToSolveParameters) commandPrepared.Program.SolveParameters(parameters);
			// A compiled program that has not been built yet (a new Action, or a Script under
			// AlwaysCompiled) is built here, before an entry id is reserved, so a body the
			// static validation refuses journals nothing -- the same outcome the interpreted
			// path gets from the SolveReferences above. Built lazily inside Perform, the
			// refusal arrived after the reservation and was journaled as an entry that can
			// never run, so the journal depended on the compilation policy.
			if ((commandPrepared.Entry == JournalEntry.IsNewAction || commandPrepared.Entry == JournalEntry.IsScript)
				&& commandPrepared.Program.IsCompiledMode && this.CompiledModePolicy != CompilationModePolicy.AlwaysInterpreted)
				commandPrepared.Program.Build(parameters);

			// The inputs are final here (Eval computed, re-check done): fix the journaled
			// arguments BEFORE the Program runs, so they are the ones the command received.
			if (writeNewEntry) journalArguments.Complete();
			MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Bind, ref phaseMark);

			// Hoisted out of the try so the write-time-failure catch can reuse the Define
			// entry id it reserved here: a failed PARAMETRIC command journals a self-contained
			// `define action` + invocation (not a bare-identifier body) — see the catch below.
			long defineEntryIdForCutover = -1;
			try
			{
				executionError = true;
				// Phase 4 of the Action refactor: a first invocation (IsNewAction)
				// emits TWO journal rows atomically — the Define declaration and
				// the first Invocation. Take BOTH entry ids upfront so the Define
				// precedes the Invocation in the monotonic journal order. The
				// Program.EntryId attaches to the Invocation row (the actual
				// effect of running the body); TellStatement and friends see this
				// same id during execution and on replay (LoadProgram sets it
				// from the Invocation row).
				if (writeNewEntry)
				{
					if (commandPrepared.Entry == JournalEntry.IsNewAction)
					{
						defineEntryIdForCutover = this.TakeAndIncrementEntryId();
					}
					nextEntryId = this.TakeAndIncrementEntryId();
				}

				// Plan 6 (A) of the Tell primitive roadmap: propagate the entry id
				// to the Program so TellStatement.Execute can stash the
				// (envelope.Id -> entryId) mapping for later ack-side elision.
				// Rehydration sets Program.EntryId in LoadProgram; the live path
				// is where we set it here.
				commandPrepared.Program.EntryId = nextEntryId;

				result = Perform(commandPrepared.Program, parameters);
				MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Perform, ref phaseMark);

				// Eval determinism: the dairy snapshot was taken in PrepareCommand
				// BEFORE Perform, when EvalStatement.forDairy was still null — that
				// is why it rendered the LITERAL form `Eval(<expr>);` (not deterministic
				// on replay because it re-evaluates an expression that depends on
				// runtime state). We re-render here, with the program already executed: each executed
				// Eval has its forDairy populated with the EVALUATED assignment (e.g.
				// `available = 5;`), so the journal stays deterministic. An Eval that
				// did not execute (conditional/branch not taken) keeps forDairy==null and
				// still renders the literal, which is correct: replay
				// re-evaluates it in its own context. Gated on HasEval so as not to pay the
				// double ConvertToString on scripts without Eval.
				if (commandPrepared.Program.HasEval)
				{
					commandPrepared.Program.InvalidateDairyRenderCache();
					commandPrepared.FormatedScriptForDairy = commandPrepared.Program.ConvertToString(this.DatabaseType);
				}

				executionError = false;
				if (writeNewEntry)
				{
					string argumentValues;
					switch (commandPrepared.Entry)
					{
						case JournalEntry.IsScript:
							if (!String.IsNullOrWhiteSpace(commandPrepared.FormatedScriptForDairy))
							{
								dairy.WriteScriptEntry(nextEntryId, commandPrepared.FormatedScriptForDairy, now);
							}
							break;

						case JournalEntry.IsExistingAction:
							argumentValues = journalArguments.Value;
							var actionId = commandPrepared.CacheEntry.Id;
							dairy.WriteInvocationEntry(actionId, nextEntryId, now, argumentValues);
							break;

						case JournalEntry.IsNewAction:
							if (actionCommands == null) throw new LanguageException("commandsCache is null");

							var nextActionId = commandPrepared.CacheEntry.Id;
							argumentValues = journalArguments.Value;
							// Phase 4 cutover: emit Define + first Invocation as TWO
							// journal rows atomically. defineText is the canonical
							// `define action <id> (<params>) as <body> end;`
							// sentence Phase 1's parser reads back during replay.
							// The body carries the output statements the author wrote, so the
							// once-written Define sentence replays to the same program the
							// origin recorded.
							string defineText = DefineActionStatement.ComposeJournalText(
								nextActionId,
								parameters.UserParametersAsCanonicalText(),
								commandPrepared.Program.ConvertToString(this.DatabaseType));
							dairy.WriteDefineWithFirstInvocation(
								nextActionId,
								defineText,
								defineEntryIdForCutover,
								nextEntryId,
								now,
								argumentValues);
							break;
						default:
							throw new LanguageException($"The dairy entry is not valid: {commandPrepared.Entry}");
					}
				}
			}
			catch (Exception executionEx)
			{
				DiscardDeferredTellPairElisions(nextEntryId);
				if (executionError && writeNewEntry && nextEntryId >= 0)
				{
					try
					{
						JournalFailedAct(commandPrepared, parameters, journalArguments, now, defineEntryIdForCutover, nextEntryId, executionEx);
					}
					catch (Exception failedActWriteFailure)
					{
						// The failed act is not rolled back in memory -- its replay fails the
						// same way and leaves the same partial effects -- so a journal that
						// lacks it is behind the memory exactly as for an act that succeeded.
						throw StopServing(failedActWriteFailure, nextEntryId);
					}
				}
				if (executionError) throw;
				// executionError == false: the IN-MEMORY execution already succeeded and the failure
				// occurred while journaling the command (rendering the entry, serializing the
				// arguments, or the backend write itself). Memory advanced and the journal may
				// not hold the act: the actor stops serving (StopServing) instead of letting the
				// next request read, or build on, a state the journal cannot rebuild.
				if (writeNewEntry) throw StopServing(executionEx, nextEntryId);
				throw;
			}

			MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Journal, ref phaseMark);
			RunPostCommitHousekeeping(commandPrepared, nextEntryId, writeNewEntry);
			MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Housekeeping, ref phaseMark);

			// The id reserved for THIS command under the write lock, or 0 when it journaled
			// nothing. Callers that key a second write by the command's entry (the playbill)
			// take it from here: the handler's EntryId, read after the lock is released, may
			// already belong to a later command.
			if (writeNewEntry) journaledEntryId = nextEntryId;

			return result;
		}

		// The attempted command is persisted WHOLE in the journal after its execution failed.
		// Extracted from ExecuteCommandWithWriteLock's catch so that a failure of this write is
		// told apart from the execution failure it records.
		private void JournalFailedAct(CommandPrepared commandPrepared, Parameters parameters, JournalArguments journalArguments,
			DateTime now, long defineEntryIdForCutover, long nextEntryId, Exception executionEx)
		{
			ArgumentNullException.ThrowIfNull(commandPrepared);
			ArgumentNullException.ThrowIfNull(parameters);
			ArgumentNullException.ThrowIfNull(journalArguments);
			ArgumentNullException.ThrowIfNull(executionEx);

			commandPrepared.FormatedScriptForDairy = commandPrepared.Program.ConvertToString(dairy.DatabaseType);
			if (!String.IsNullOrWhiteSpace(commandPrepared.FormatedScriptForDairy))
			{
				// The attempted command is persisted WHOLE in the journal (without an error tag).
				// The failure information lives in the IPuppeteerLogger.Error sink and can reach
				// the host via custom logger injection (Serilog/MEL/NLog/bridge-to-email). This
				// way the journal is a faithful record of the attempted commands, not a transport
				// channel for error metadata.
				Logger.Error(
					$"Script execution failed at write-time. EntryId={nextEntryId}, OccurredAt={now:O}, Script:\n{commandPrepared.FormatedScriptForDairy}",
					executionEx);

				// The entry must be SELF-CONTAINED so replay reproduces the attempted command
				// faithfully and fails the SAME way (permissively logged and skipped). For a
				// PARAMETRIC command the body alone is NOT replayable: it references the
				// @parameters as bare identifiers (the journal never carries '@') and lacks the
				// `define action (<params>)` declaration that binds them, so a plain Script row
				// would die on replay with "Variable '<name>' has not been defined" (or break the
				// compiled framing the body needs) on every restart — indistinguishable from real
				// corruption. So we mirror the happy-path shape for the command's Entry kind.
				switch (commandPrepared.Entry)
				{
					case JournalEntry.IsNewAction:
						// First invocation of a parametric command: emit Define + first Invocation
						// atomically, reusing the Define id reserved before Perform — no id gap.
						int newActionId = commandPrepared.CacheEntry.Id;
						string defineText = DefineActionStatement.ComposeJournalText(
							newActionId,
							parameters.UserParametersAsCanonicalText(),
							commandPrepared.Program.ConvertToString(this.DatabaseType));
						dairy.WriteDefineWithFirstInvocation(
							newActionId,
							defineText,
							defineEntryIdForCutover,
							nextEntryId,
							now,
							journalArguments.Value);
						break;

					case JournalEntry.IsExistingAction:
						// The action body was declared by an earlier entry; only the invocation
						// (with this call's argument values) is new and self-contained.
						dairy.WriteInvocationEntry(
							commandPrepared.CacheEntry.Id,
							nextEntryId,
							now,
							journalArguments.Value);
						break;

					default:
						// A non-parametric Script: the rendered body
						// is already a complete, replayable sentence — persist it as-is.
						dairy.WriteScriptEntry(nextEntryId, commandPrepared.FormatedScriptForDairy, now);
						break;
				}
			}
		}

		// Housekeeping for a command that has already executed and journaled. It is kept
		// out of the reserve-execute-write path above so that path reads as exactly what
		// it is, with no bookkeeping interleaved between the write and the return. Same
		// write lock, same relative order as before: only the lexical home changed.
		//
		// The two halves are complementary decisions about the executed Program's AST,
		// which is why they belong in one place: an IsScript Program is PUBLISHED into
		// the window (whose consumers walk its statements, so it must keep its AST),
		// while an Action Program, which no consumer walks, RELEASES it.
		private void RunPostCommitHousekeeping(CommandPrepared commandPrepared, long entryId, bool writeNewEntry)
		{
			ArgumentNullException.ThrowIfNull(commandPrepared);

			if (deferredTellPairElisions.Count > 0) EmitDeferredTellPairElisions(entryId);

			if (writeNewEntry && commandPrepared.Entry == JournalEntry.IsScript)
			{
				// B.2 ext: publish into the last-executed-script sliding
				// window. Followers that consume this entry immediately
				// afterwards (push-mode Reactions / Cue feeds) can reuse
				// the parsed Program via TryGetLastExecutedScript and
				// skip the parse. ActionEvents already benefit from
				// actionCommands LRU and are intentionally NOT cached here.
				PublishLastExecutedScript(entryId, commandPrepared.Program);
			}

			// B.1c: free the resolved AST of the compiled Program now that it
			// executed and journaled. Restricted to Action entries (the cached,
			// unbounded actionCommands Programs) — NOT IsScript. IsScript
			// Programs are published to the lastExecutedScript window and
			// consumed there for pattern matching (PreparePatternMatching walks
			// their statements), so they must keep the AST. That window is
			// bounded (T=32) so retaining its ASTs is negligible; the unbounded
			// cache we trim is actionCommands. Matching of Actions re-parses
			// entry.Script into a separate per-Reaction copy, so releasing the
			// Action's own AST is invisible to it. Self-gated on compiled +
			// executable inside ReleaseStatements.
			if (commandPrepared.Entry == JournalEntry.IsNewAction || commandPrepared.Entry == JournalEntry.IsExistingAction)
			{
				commandPrepared.Program.ReleaseStatements(this.DatabaseType);
			}
		}

		internal string PerformCmd(string script, Parameters parameters)
		{
			return PerformCmd(script, parameters, DateTime.Now);
		}

		// The Action interface (ActorV2): the command is journaled as an Action even when it
		// binds no user parameters.
		// journaledEntryId: the entry this command journaled, 0 when it journaled nothing.
		internal string PerformActionCmd(string script, Parameters parameters, out long journaledEntryId)
		{
			return PerformCmd(script, parameters, DateTime.Now, isActionInterface: true, out journaledEntryId);
		}

		internal string PerformCmd(string script, Parameters parameters, DateTime now)
		{
			return PerformCmd(script, parameters, now, isActionInterface: false, out _);
		}

		// PerformCmd (sync): executes a source against the actor and persists to the journal.
		// Concurrency: prepared before the WRITE LOCK, admitted and executed under it (see PrepareCommand).
		// Cache: actionCommands — Programs with parameters are compiled and cached with an ActionId.
		// Journal: writes the event (Script or Action) to the diary if not in rehydration.
		private string PerformCmd(string script, Parameters parameters, DateTime now, bool isActionInterface, out long journaledEntryId)
		{
			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");
			if (parameters == null) throw new LanguageException("Can not send null parameters");

			journaledEntryId = 0;

			// Before touching any shared state: a nested command on this same actor is
			// rejected with the contract, not with a raw threading error.
			GuardAgainstNestedPerform(PERFORM_COMMAND, script);

			// Outside the write lock, while requests are parallel (see JournalArguments).
			JournalArguments journalArguments = PrepareJournalArguments(parameters);

			string result = null;
			// Captured inside the exclusive section, dispatched outside it (see
			// TryCaptureMisfire / RaiseMisfire).
			Misfire capturedMisfire = null;

			try
			{
				runningScript = script;

				string Ip = "";
				string User = "";

				CommandPrepared command = PrepareCommand(script, parameters, isActionInterface);

				// Now is a SYSTEM parameter injected by the framework (V1 and V2) with
				// the command's value. It is per-call (thread-safe) and visible to pattern
				// matching as id.IsParameter, but it is EXCLUDED from the Action signature
				// and from the argument blob (Parameters.IsSystemNow). It is injected AFTER
				// PrepareCommand so the IsScript/IsNewAction decision observes
				// only the user parameters, not the system Now.
				// Lever 1: it is only injected if the program references @Now (ReferencesNow);
				// commands that do not use the clock pay neither box nor set. OccurredAt comes from the
				// local 'now', not from the parameter. Lever 3: typed SetNow (no lookup+ImplicitCast).
				if (parameters != EMPTY_PARAMETERS && command.Program.ReferencesNow)
				{
					parameters.SetNow(now);
				}

				long lockMark = StartWriteLockPhaseMark();
				EnterWriteLockToServe();
				MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Wait, ref lockMark);
				long holdMark = lockMark;

				try
				{
					command = AdmitCommand(command, parameters);
					MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Admit, ref lockMark);

					long entryIdBeforeEnact = this.EntryId;
					try
					{
						result = ExecuteCommandWithWriteLock(command, parameters, journalArguments, now, Ip, User, out journaledEntryId);
					}
					catch (Exception enactException)
					{
						TryCaptureMisfire(entryIdBeforeEnact, now, enactException, command.Program, out capturedMisfire);
						throw;
					}
				}
				finally
				{
					EndWriteLockHold(holdMark);
					rwLock.ExitWriteLock();
					// Post-commit fan-out: the journal entry is already durable, so the
					// record-written subscribers are notified OUTSIDE the exclusive
					// section — their work is no longer charged to the actor's
					// single-writer critical path. Drained in the finally (the drain
					// never throws) so a command that journaled and then failed still
					// publishes what it durably wrote.
					dairy?.DrainPendingRecordNotifications();
				}

				// Plan 5 of the Tell primitive roadmap: drain envelopes that
				// TellStatement.Execute enqueued during program.Execute. Sending happens
				// outside the actor's write lock (released above) and after the journal
				// entry has been committed by ExecuteCommandWithWriteLock. The journal
				// sentence is durable before delivery is attempted, and transport
				// failures do not roll back the journal — coherent with the signed
				// principle "delivery is the transport's problem; correlation is the
				// journal's".
				//
				// The actor is synchronous INSIDE the assembled verb — the author's domain
				// methods and constructors run on one thread, under one lock, because the
				// act has to be one consistent thing. That island ends at the actor's
				// edge, and this drain is already past it. So the handover does not wait
				// for delivery: it is the transport's from the moment it is handed over,
				// which is what ITransport already says ("the retry / timeout / dead
				// letter / backoff policy lives in the implementation, NOT in Puppeteer").
				// That also puts tell back alongside its two siblings: a push hands its
				// document to IOutputSink and returns, and the outbox is pumped by the
				// host through OutboxRelay.Dispatch.
				HandOverPendingTells();

				// Attention mechanism: the commitments this command armed. Same post-commit
				// position as the tell drain, for the same reason — the arming sentence is
				// durable before the clock is asked anything.
				DrainPendingArmings();
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformCmd {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message} script:{script}");
				// The write lock is already released here (the inner finally ran), so the
				// observers do not run inside the exclusive section.
				RaiseMisfire(capturedMisfire, e);
				throw;
			}

			// Playbill final refactor: timeStamp is no longer read from parameters["Now"] (V2 may not
			// declare it). The `now` arriving as an argument is the authoritative source.
			timeStamp = now;

			return result;
		}

		// Playbill final refactor: V1 entry path async. ip/user are ignored. The Now injection
		// (V1 backward compat) is done by the PerformCmdAsync(script, parameters) overload
		// after the IsScript/IsNewAction branch so as not to alter the persistence decision.
		internal async Task<string> PerformCmdAsync(string script, string ip, string user)
		{
			Parameters parameters = ParametersPool.Rent();

			var result = await PerformCmdAsync(script, parameters);

			ParametersPool.Return(parameters);

			return result;
		}

		// PerformCmdAsync: async version of PerformCmd.
		// Concurrency: _block (SemaphoreSlim) queues the async callers without parking a thread
		// each on the write lock; the write lock then excludes them from every other endpoint.
		// Preparation, admission, execution and journal are the sync path's (PrepareCommand /
		// AdmitCommand / ExecuteCommandWithWriteLock).
		//
		// The journal row is appended UNDER the write lock, as on every other command path.
		// Entry ids are reserved under that lock and the journal is appended in arrival
		// order, so the only way rows land in EntryId order is that the writer that reserved
		// an id also appends it before releasing the lock. Appending after the release let
		// another endpoint reserve and append a later id first: an invocation could precede
		// the Define of its Action, and replay dropped it as an orphan. Only the tell handover,
		// which follows the commit, is awaited.
		internal async Task<string> PerformCmdAsync(string script, Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(script);
			ArgumentNullException.ThrowIfNull(parameters);

			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");

			// Nested-command contract (see GuardAgainstNestedPerform). Checked BEFORE
			// _block.WaitAsync: on this path a nested entry would not even reach the write
			// lock, it would block forever on the semaphore.
			GuardAgainstNestedPerform(PERFORM_COMMAND, script);

			string result = null;
			DateTime now = DateTime.MinValue;
			// Captured inside the exclusive section, dispatched outside it (see
			// TryCaptureMisfire / RaiseMisfire).
			Misfire capturedMisfire = null;

			// Outside the writers' exclusion, while requests are parallel (see JournalArguments).
			JournalArguments journalArguments = PrepareJournalArguments(parameters);

			// Prepared before the write lock, admitted under it (see PrepareCommand).
			CommandPrepared command = PrepareCommand(script, parameters, isActionInterface: false);

			await _block.WaitAsync();

			try
			{
				runningScript = script;
				now = DateTime.Now;

				// Now is a SYSTEM parameter injected by the framework (V1 and V2),
				// excluded from the journal signature/args (Parameters.IsSystemNow). The
				// IsScript/IsNewAction decision was already made above over the user
				// parameters, so injecting Now here does not alter it.
				// Lever 1: only if the program references @Now. Lever 3: typed SetNow.
				if (parameters != EMPTY_PARAMETERS && command.Program.ReferencesNow)
				{
					parameters.SetNow(now);
				}

				// The lock is thread-affine: nothing inside this section awaits.
				long lockMark = StartWriteLockPhaseMark();
				EnterWriteLockToServe();
				MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Wait, ref lockMark);
				long holdMark = lockMark;

				try
				{
					command = AdmitCommand(command, parameters);
					MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Admit, ref lockMark);

					long entryIdBeforeEnact = this.EntryId;
					try
					{
						result = ExecuteCommandWithWriteLock(command, parameters, journalArguments, now, "", "", out _);
					}
					catch (Exception enactException)
					{
						TryCaptureMisfire(entryIdBeforeEnact, now, enactException, command.Program, out capturedMisfire);
						throw;
					}
				}
				finally
				{
					EndWriteLockHold(holdMark);
					rwLock.ExitWriteLock();
					// Post-commit fan-out outside the exclusive section (see the sync PerformCmd).
					dairy?.DrainPendingRecordNotifications();
				}

				// Plan 5 of the Tell primitive roadmap: drain envelopes that
				// TellStatement.Execute enqueued during program.Execute. Sending happens
				// here — outside the actor's write lock and after the journal entry has
				// been committed — so transport latency does not block subsequent
				// commands and the journal sentence is durable before delivery is
				// attempted. Transport failures do not roll back the journal: the
				// sentence "tell sent" is factual; delivery is the transport's problem.
				//
				// This is the drain as it should read: the await yields the thread instead
				// of parking it. The actor's synchronous island is the INSIDE of the
				// assembled verb — the author's domain code — and it ended before this
				// point. See the sync PerformCmd drain, which has to block only because
				// that entry point returns a string rather than a Task.
				if (symbolTable.PendingTellCount > 0)
				{
					ITransport transportSnapshot = Transport;
					while (symbolTable.TryDequeuePendingTell(out TellEnvelope envelope))
					{
						if (transportSnapshot != null)
						{
							await transportSnapshot.SendAsync(envelope);
						}
					}
				}

				// Attention mechanism: async mirror of the sync post-commit drain.
				DrainPendingArmings();
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformCmd {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message} script:{script}");
				// The write lock is already released here, so the observers do not run
				// inside the exclusive section.
				RaiseMisfire(capturedMisfire, e);
				throw;
			}
			finally
			{
				_block.Release();
			}

			// Now is no longer guaranteed in parameters (it may be EMPTY_PARAMETERS). The `now`
			// captured at the start of the command is the authoritative source of the timestamp.
			timeStamp = now;

			return result;
		}


		// PerformQry: executes a read-only query against the actor. Does not persist to the journal.
		// Concurrency: READ LOCK — multiple queries can run in parallel with each other
		// and in parallel with other read locks (PerformChk, PerformEmit).
		// SetReadOnlyMode(true) protects the SymbolTable against accidental writes.
		//
		// Cache: cachedQueries (ConcurrentDictionary) — shared with PerformChk and PerformEmit.
		// Which texts are compiled and cached is decided by CachesByText.
		//
		// Note on needsToSolveReferences on cache hit:
		// In production (CompiledModePolicy=Automatic) a cached Program always has
		// IsCompiledMode=true, so needsToSolveReferences evaluates to false.
		// The original SolveReferences (cache miss) already resolved the program's full structure;
		// on cache hit only parameters are rebound via SolveParameters.
		// needsToSolveReferences is true on cache hit ONLY with AlwaysInterpreted (unit tests).
		internal string PerformQry(string script, Parameters parameters)
		{
			return PerformQry(script, parameters, isActionInterface: false, capture: null);
		}

		// Whether a read-only program (query, check) is compiled and cached under its text.
		// The cache is keyed by text, so it is bounded only when the text is a stable shape:
		// it binds parameters, it is the internal parameterless entry (EMPTY_PARAMETERS), or
		// it came through the Action interface, whose values always travel as parameters and
		// never in the text, whatever its arity. The remaining case is a script-interface text
		// without parameters: that interface concatenates values into the text, so every
		// distinct value is a distinct text; it runs interpreted and is not cached.
		// Classifying an Action-interface text by its parameter count left a parameterless
		// one uncached: every call re-parsed it and, under a compiled policy, rebuilt its
		// lambda.
		private static bool CachesByText(Parameters parameters, bool isActionInterface)
		{
			ArgumentNullException.ThrowIfNull(parameters);
			return isActionInterface || parameters == EMPTY_PARAMETERS || parameters.HasAnyParameter();
		}

		// The Action interface (ActorV2): see CachesByText.
		internal string PerformActionQry(string script, Parameters parameters)
		{
			return PerformQry(script, parameters, isActionInterface: true, capture: null);
		}

		// Same Action-interface query, with its document copied into the caller's rented
		// buffer while the read lock is held, instead of returned as a string.
		internal void PerformActionQryInto(string script, Parameters parameters, RentedOutput capture)
		{
			ArgumentNullException.ThrowIfNull(capture);
			PerformQry(script, parameters, isActionInterface: true, capture);
		}

		private string PerformQry(string script, Parameters parameters, bool isActionInterface, RentedOutput capture)
		{
			ArgumentNullException.ThrowIfNull(script);
			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");
			if (parameters == null) throw new LanguageException("Can not send null parameters");

			// Re-entrancy contract (see GuardAgainstNestedPerform). A query nested in any
			// perform is refused for the same reason a command is, and the raw BCL answer here
			// was worse: EnterReadLock on a thread already holding the write lock throws
			// LockRecursionException naming nothing.
			GuardAgainstNestedPerform(PERFORM_QUERY, script);

			bool needsToSolveParameters = false;
			bool needsToSolveReferences = false;
			string result = null;

			if (!cachedQueries.TryGetValue(script, out Program program))
			{
				// CACHE MISS: parse with isQuery:true (blocks global variable declaration).
				Parser parser = ParsersPool.Rent();

				parser.SetSource(script);
				program = parser.Parse(isQuery: true, isCheck: false);

				ParsersPool.Return(parser);

				program.SetContextInfo();

				if (CachesByText(parameters, isActionInterface))
				{
					program.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
					cachedQueries.TryAdd(script, program);
				}
				else
				{
					program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
				}
				// Cache miss: resolve the full structure (LValues, RValues, globals, parameters)
				needsToSolveReferences = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}
			else
			{
				// CACHE HIT: Program already compiled, references already resolved.
				// In Automatic: IsCompiledMode=true -> both false -> nothing is done (the compiled lambda is reused directly).
				// In AlwaysInterpreted (tests): both true -> references and parameters are re-resolved.
				needsToSolveReferences = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
				needsToSolveParameters = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}

			// Now is a per-call SYSTEM parameter (V1 and V2): each query carries its own
			// Now in its rented Parameters, so it is thread-safe under the read lock
			// (not shared global state). Excluded from the journal signature/args — queries
			// are not persisted, but the Parameters symmetry keeps it coherent.
			DateTime nowForQry = DateTime.Now;
			// Lever 1: only if the query references @Now. Lever 3: typed SetNow.
			if (parameters != EMPTY_PARAMETERS && program.ReferencesNow)
			{
				parameters.SetNow(nowForQry);
			}

			EnterReadLockToServe();

			symbolTable.SetReadOnlyMode(true);

			try
			{
				result = BindAndPerform(program, parameters, needsToSolveReferences, needsToSolveParameters, capture);
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformCmd {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message} script:{script}");
				throw;
			}
			finally
			{
				symbolTable.SetReadOnlyMode(false);
				rwLock.ExitReadLock();
			}

			// Playbill final refactor: timeStamp is no longer read from parameters["Now"] (V2 may not
			// declare it). The local nowForQry is the authoritative source.
			timeStamp = nowForQry;

			return result;
		}

		// PerformEmit: action of a Cue Reaction. Executes a read-only script against the actor
		// to produce external side effects (e.g. sending data over Kafka).
		// Does NOT persist to the journal — the Reaction's checkpoint tracks the execution.
		// Concurrency: READ LOCK — same semantics as PerformQry.
		// SetReadOnlyMode(true) protects the SymbolTable against accidental writes.
		// Parser: isQuery:true — blocks global variable declaration.
		// Cache: cachedQueries — compiled and cached with the same rules as PerformQry.
		// Returns void (not string) because the result is an external side effect, not a return value.
		// Emit against the actor's DEFAULT push destination. Kept for every caller that
		// does not carry a per-reaction sink.
		internal string PerformEmit(string script, Parameters parameters)
		{
			return PerformEmit(script, parameters, outputTarget, outputTargetFormatter);
		}

		// Emit against an EXPLICIT push destination. A Reaction resolves its own effective
		// sink (its own if the declaring scope installed one, else the actor's default) and
		// passes it here, because whether the projection document is CAPTURED at all
		// depends on there being somewhere to push it.
		internal string PerformEmit(string script, Parameters parameters, IOutputSink sinkForThisEmit, IOutputFormatter formatForThisEmit)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
			ArgumentNullException.ThrowIfNull(parameters);
			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");

			// Re-entrancy contract (see GuardAgainstNestedPerform). The Reaction that legally
			// drives this surface holds no lock when it does — it runs after the commit, on its
			// own thread — so this refuses only an emit reached from inside another perform.
			GuardAgainstNestedPerform(PERFORM_EMIT, script);

			bool needsToSolveParameters = false;
			bool needsToSolveReferences = false;

			if (!cachedQueries.TryGetValue(script, out Program program))
			{
				// CACHE MISS: parse with isQuery:true (blocks global variable declaration).
				Parser parser = ParsersPool.Rent();

				parser.SetSource(script);
				program = parser.Parse(isQuery: true, isCheck: false);

				ParsersPool.Return(parser);

				program.SetContextInfo();

				if (parameters == EMPTY_PARAMETERS || parameters.HasAnyParameter())
				{
					program.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
					cachedQueries.TryAdd(script, program);
				}
				else
				{
					program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
				}
				// Cache miss: resolve the full structure (LValues, RValues, globals, parameters)
				needsToSolveReferences = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}
			else
			{
				// CACHE HIT: see documentation in PerformQry about needsToSolveReferences on cache hit.
				needsToSolveReferences = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
				needsToSolveParameters = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}

			// Now is a per-call SYSTEM parameter (V1 and V2), thread-safe under the read
			// lock (it lives in this call's Parameters, not in global state). Excluded
			// from the journal signature/args via Parameters.IsSystemNow.
			DateTime nowForEmit = DateTime.Now;
			// Lever 1: only if the emit references @Now. Lever 3: typed SetNow.
			if (parameters != EMPTY_PARAMETERS && program.ReferencesNow)
			{
				parameters.SetNow(nowForEmit);
			}

			// Push channel (Paper 9 / OutputTarget): when a sink is configured we
			// CAPTURE the projection that PerformEmit would otherwise discard, using
			// the push formatter (TOON by default) installed for this emit only — the
			// Reaction runs out-of-band, so no FormatterContext flows in here. The
			// captured document (the single ToString already produced by Perform) is
			// RETURNED to the caller (Reaction.ExecuteProgram), which owns the
			// triggering EntryId / OccurredAt / match bindings and assembles the
			// PushDocument for the sink. When no sink is configured the path is
			// byte-for-byte the pre-existing behavior (Perform's result is dropped)
			// and null is returned.
			string emittedDocument = null;

			EnterReadLockToServe();

			symbolTable.SetReadOnlyMode(true);

			try
			{
				if (sinkForThisEmit != null)
				{
					using (FormatterContext.Push(formatForThisEmit))
					{
						emittedDocument = BindAndPerform(program, parameters, needsToSolveReferences, needsToSolveParameters, capture: null);
					}
				}
				else
				{
					BindAndPerform(program, parameters, needsToSolveReferences, needsToSolveParameters, capture: null);
				}
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformEmit {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message} script:{script}");
				throw;
			}
			finally
			{
				symbolTable.SetReadOnlyMode(false);
				rwLock.ExitReadLock();
			}

			// Playbill final refactor: timeStamp is no longer read from parameters["Now"] (V2 may not
			// declare it).
			timeStamp = nowForEmit;

			// The immutable document (or null when no target). The actual push to the
			// sink happens in Reaction.ExecuteProgram, which has the two clocks +
			// match bindings the transport needs.
			return emittedDocument;
		}

		// PerformChk: executes a read-only check against the actor. Does not persist to the journal.
		// Returns null/empty if the check passes, or an error message if it fails.
		// Concurrency: READ LOCK — same semantics as PerformQry.
		// Parser: isCheck:true — produces a Program that executes via ExecuteCheck() instead of Perform().
		// Cache: cachedQueries — same cache as PerformQry and PerformEmit.
		//
		// Difference from PerformQry on cache hit:
		// PerformChk only assigns needsToSolveParameters (not needsToSolveReferences).
		// In production (Automatic) this is equivalent: both evaluate to false on cache hit
		// because IsCompiledMode=true. The difference is only observable with AlwaysInterpreted (tests),
		// where PerformQry re-resolves references on each invocation and PerformChk does not.
		// This is not a bug: PerformChk is typically invoked once per PerformCheckThenCommand,
		// and the Program structure is already resolved from the original cache miss.
		internal string PerformChk(string script, Parameters parameters)
		{
			return PerformChk(script, parameters, out _);
		}

		// Overload that also reports whether the check CONDITIONS the command, i.e.
		// whether it emitted a blocking EWI (Error/Warning). Callers that gate a
		// command / emit on the check (PerformCheckThenCmd, reaction `when:`) must
		// use `blocked` rather than "output non-empty", so an advisory Information
		// message does not skip the command.
		internal string PerformChk(string script, Parameters parameters, out bool blocked)
		{
			return PerformChk(script, parameters, isActionInterface: false, out blocked);
		}

		private string PerformChk(string script, Parameters parameters, bool isActionInterface, out bool blocked)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
			ArgumentNullException.ThrowIfNull(parameters);
			if (script.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");

			// Re-entrancy contract (see GuardAgainstNestedPerform). The two legal callers reach
			// this holding nothing: PerformCheckThenCmd runs it as phase 1, BEFORE taking the
			// write lock — the re-check under the lock does not come through here, it calls
			// ExecuteCheck directly — and a Reaction's `when:` runs after the commit.
			GuardAgainstNestedPerform(PERFORM_CHECK, script);

			bool needsToSolveParameters = false;
			bool needsToSolveReferences = false;
			string result = null;

			if (!cachedQueries.TryGetValue(script, out Program program))
			{
				// CACHE MISS: parse with isCheck:true (produces a Program for ExecuteCheck).
				program = ParseCheck(script);

				program.SetContextInfo();

				if (CachesByText(parameters, isActionInterface))
				{
					program.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
					cachedQueries.TryAdd(script, program);
				}
				else
				{
					program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
				}
				// Cache miss: resolve the full structure (LValues, RValues, globals, parameters)
				needsToSolveReferences = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}
			else
			{
				// CACHE HIT: only rebind parameters. See the method comment about the difference from PerformQry.
				needsToSolveParameters = !program.IsCompiledMode || this.CompiledModePolicy == CompilationModePolicy.AlwaysInterpreted;
			}

			// Now is a per-call SYSTEM parameter (V1 and V2), thread-safe under the read
			// lock (it lives in this call's Parameters, not in global state). Excluded
			// from the journal signature/args via Parameters.IsSystemNow.
			DateTime nowForChk = DateTime.Now;
			// Lever 1: only if the check references @Now. Lever 3: typed SetNow.
			if (parameters != EMPTY_PARAMETERS && program.ReferencesNow)
			{
				parameters.SetNow(nowForChk);
			}

			EnterReadLockToServe();

			symbolTable.SetReadOnlyMode(true);

			try
			{
				// The arguments are bound under the read lock: the write-lock re-check of
				// PerformCheckThenCmd binds the same cached Program, and binding outside the
				// lock could rebind it while that re-check ran. A Program that is not compiled
				// keeps its bound arguments on the instance, so concurrent readers of that same
				// Program take turns; a compiled one takes its arguments per call.
				if (program.IsCompiledMode)
				{
					result = BindAndExecuteCheck(program, parameters, needsToSolveReferences, needsToSolveParameters, out blocked);
				}
				else
				{
					lock (program)
					{
						result = BindAndExecuteCheck(program, parameters, needsToSolveReferences, needsToSolveParameters, out blocked);
					}
				}

				dateOfLastActivity = program.Now;

			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformChk {program.Now} errorType:{e.GetType()} errorDescri:{e.Message} script:{script}");
				throw;
			}
			finally
			{
				symbolTable.SetReadOnlyMode(false);
				rwLock.ExitReadLock();
			}

			// Playbill final refactor: timeStamp is no longer read from parameters["Now"] (V2 may not
			// declare it).
			timeStamp = nowForChk;

			return result;
		}

		// Parsing a check reads the symbol table: an assignment to a global of the subject is
		// refused at parse (Parser.RequireNoGlobalAssignment). The read lock keeps a command
		// from adding a global while that lookup runs; both callers reach here holding no lock.
		private Program ParseCheck(string script)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(script);

			Parser parser = ParsersPool.Rent();
			parser.SetSource(script);
			Program program;
			EnterReadLockToServe();
			try
			{
				program = parser.Parse(isQuery: false, isCheck: true);
			}
			finally
			{
				rwLock.ExitReadLock();
			}
			ParsersPool.Return(parser);
			return program;
		}

		private static string BindAndExecuteCheck(Program program, Parameters parameters, bool needsToSolveReferences, bool needsToSolveParameters, out bool blocked)
		{
			ArgumentNullException.ThrowIfNull(program);
			ArgumentNullException.ThrowIfNull(parameters);

			program.LoadArguments(parameters);
			program.ValidateDeclarationsAgainstPuppetMemory(parameters);
			if (needsToSolveReferences) program.SolveReferences(parameters, withStaticValidation: true);
			if (needsToSolveParameters) program.SolveParameters(parameters);
			return program.ExecuteCheck(parameters, out blocked);
		}

		// Queries and emits bind their arguments the way PerformChk does, under the read lock:
		// the Program is cached per text and shared by every concurrent reader of that text. A
		// Program that is not compiled binds the arguments on the instance and clears them when
		// it finishes, so its readers take turns; a compiled one takes its arguments per call.
		private string BindAndPerform(Program program, Parameters parameters, bool needsToSolveReferences, bool needsToSolveParameters, RentedOutput capture)
		{
			ArgumentNullException.ThrowIfNull(program);
			ArgumentNullException.ThrowIfNull(parameters);

			if (program.IsCompiledMode) return BindAndPerformOnce(program, parameters, needsToSolveReferences, needsToSolveParameters, capture);
			lock (program)
			{
				return BindAndPerformOnce(program, parameters, needsToSolveReferences, needsToSolveParameters, capture);
			}
		}

		private string BindAndPerformOnce(Program program, Parameters parameters, bool needsToSolveReferences, bool needsToSolveParameters, RentedOutput capture)
		{
			program.LoadArguments(parameters);
			program.ValidateDeclarationsAgainstPuppetMemory(parameters);
			if (needsToSolveReferences) program.SolveReferences(parameters, withStaticValidation: true);
			if (needsToSolveParameters) program.SolveParameters(parameters);
			return capture == null ? Perform(program, parameters) : PerformCapturing(program, parameters, capture);
		}

		// PerformCheckThenCmd: executes a check without blocking (via PerformChk with a read lock),
		// and if it passes, takes the write lock and re-executes the check + source atomically.
		//
		// Two-phase flow:
		// 1. PerformChk(scriptForChk) — read lock, no blocking. If it fails, returns immediately.
		// 2. Under the write lock: re-executes the check (ExecuteCheck) to verify it is still valid
		//    (another writer may have changed the state between phase 1 and phase 2).
		//    If the check passes, executes the source (ExecuteCommandWithWriteLock) which persists to the journal.
		//
		// Concurrency: WRITE LOCK for phase 2. The command is prepared and the check Program
		// resolved before it; only admission (AdmitCommand), the re-check and the command run under it.
		// Cache: scriptForCmd in actionCommands (via PrepareCommand), scriptForChk in cachedQueries.
		//
		// Note on the check cache hit (scriptForChk):
		// It only assigns needsToSolveParametersChk (not needsToSolveReferencesChk).
		// Same logic as PerformChk — see documentation in that method.
		internal string PerformCheckThenCmd(string scriptForChk, string scriptForCmd, Parameters parameters)
		{
			return PerformCheckThenCmd(scriptForChk, scriptForCmd, parameters, DateTime.Now);
		}

		// The Action interface (ActorV2): see PerformActionCmd.
		// journaledEntryId: the entry the command journaled, 0 when the check refused it (and
		// nothing was journaled).
		internal string PerformCheckThenActionCmd(string scriptForChk, string scriptForCmd, Parameters parameters, out long journaledEntryId)
		{
			return PerformCheckThenCmd(scriptForChk, scriptForCmd, parameters, DateTime.Now, isActionInterface: true, out journaledEntryId);
		}

		internal string PerformCheckThenCmd(string scriptForChk, string scriptForCmd, Parameters parameters, DateTime now)
		{
			return PerformCheckThenCmd(scriptForChk, scriptForCmd, parameters, now, isActionInterface: false, out _);
		}

		private string PerformCheckThenCmd(string scriptForChk, string scriptForCmd, Parameters parameters, DateTime now, bool isActionInterface, out long journaledEntryId)
		{
			journaledEntryId = 0;
			if (String.IsNullOrEmpty(scriptForChk)) throw new ArgumentNullException(nameof(scriptForChk));
			if (String.IsNullOrEmpty(scriptForCmd)) throw new ArgumentNullException(nameof(scriptForCmd));
			if (parameters == null) throw new ArgumentNullException(nameof(parameters));

			if (scriptForCmd.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Script exceeds the maximun length");
			if (scriptForChk.Length > Lexer.MAX_LEXEME_SIZE) throw new LanguageException("Check script exceeds the maximun length");

			// Nested-command contract (see GuardAgainstNestedPerform). Checked before the
			// ReadLock pre-check too: from inside a command this path would die on the
			// pre-check's EnterReadLock instead, with an even less legible BCL message.
			GuardAgainstNestedPerform(PERFORM_COMMAND, scriptForCmd);

			// Record the caller-supplied parameter values before the check runs. The check
			// script executes TWICE (ReadLock pre-check, WriteLock re-check) and the author is
			// unaware of that, so every parameter it dirties is restored to this original
			// before the WriteLock re-check — each guard evaluates from clean caller inputs.
			// The command is restored too (see the restore before ExecuteCommandWithWriteLock).
			parameters.SnapshotOriginals();

			// Prepared from the caller's values, outside any lock: those are exactly the values
			// the command receives, because the check never passes values to it.
			JournalArguments journalArguments = PrepareJournalArguments(parameters);

			// Phase 1: check without blocking (read lock). If it CONDITIONS the command
			// (emitted an Error/Warning), the write lock is not taken. An advisory
			// Information message does not condition the command.
			var chkResult = PerformChk(scriptForChk, parameters, isActionInterface, out bool chkBlocked);
			if (chkBlocked)
			{
				return chkResult;
			}

			// Phase 2: re-check + command under the write lock.
			string result = null;
			// Captured inside the exclusive section, dispatched outside it (see
			// TryCaptureMisfire / RaiseMisfire).
			Misfire capturedMisfire = null;
			Program programChk;
			bool needsToSolveParametersChk = false;
			bool needsToSolveReferencesChk = false;

			try
			{
				runningScript = scriptForCmd;

				// Phase 4.5 Playbill refactor: ip/user no longer travel as script parameters.
				string Ip = "";
				string User = "";

				// Prepared before the write lock, admitted under it (see PrepareCommand).
				CommandPrepared command = PrepareCommand(scriptForCmd, parameters, isActionInterface);

				if (!cachedQueries.TryGetValue(scriptForChk, out programChk))
				{
					// CACHE MISS of the check script: parse with isCheck:true.
					programChk = ParseCheck(scriptForChk);

					programChk.SetContextInfo();

					if (CachesByText(parameters, isActionInterface))
					{
						programChk.AdjustCompilationMode(useInterpretedMode: false, this.CompiledModePolicy);
						cachedQueries.TryAdd(scriptForChk, programChk);
					}
					else
					{
						programChk.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
					}
					// Cache miss: resolve the full structure
					needsToSolveReferencesChk = RunsInterpreted(programChk);
				}
				else
				{
					// CACHE HIT: only rebind parameters. See documentation in PerformChk.
					needsToSolveParametersChk = RunsInterpreted(programChk);
				}

				// Now is a SYSTEM parameter injected by the framework (V1 and V2),
				// excluded from the journal signature/args (Parameters.IsSystemNow). It is injected
				// AFTER PrepareCommand so as not to alter the IsScript/
				// IsNewAction decision (which must observe only the user parameters).
				// Lever 1: only if the command OR the check reference @Now (the injection was
				// moved here, after resolving programChk, to be able to consult both programs);
				// the same Parameters feeds the re-check (ExecuteCheck) and the command, so
				// a single set suffices. Lever 3: typed SetNow.
				if (parameters != EMPTY_PARAMETERS &&
					(command.Program.ReferencesNow || programChk.ReferencesNow))
				{
					parameters.SetNow(now);
				}

				long lockMark = StartWriteLockPhaseMark();
				EnterWriteLockToServe();
				MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Wait, ref lockMark);
				long holdMark = lockMark;

				try
				{
					command = AdmitCommand(command, parameters);
					MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Admit, ref lockMark);

					// Undo any parameter the ReadLock pre-check dirtied, so the WriteLock
					// re-check starts from the caller's original inputs. LoadArguments then
					// evaluates Eval params ONCE here (command-time, under the write lock);
					// the command reuses that value (ExecuteCommandWithWriteLock is called
					// with recomputeEvalParameters:false below).
					parameters.RestoreOriginals();
					programChk.LoadArguments(parameters);
					programChk.ValidateDeclarationsAgainstPuppetMemory(parameters);
					if (needsToSolveReferencesChk) programChk.SolveReferences(parameters, withStaticValidation: true);
					if (needsToSolveParametersChk) programChk.SolveParameters(parameters);

					symbolTable.SetReadOnlyMode(true);

					try
					{
						// Re-check under the write lock: verify the state has not changed since phase 1
						chkResult = programChk.ExecuteCheck(parameters, out bool blockedUnderWriteLock);
						if (blockedUnderWriteLock)
						{
							return chkResult;
						}
					}
					finally
					{
						symbolTable.SetReadOnlyMode(false);
					}
					MarkWriteLockPhase(LabInstrumentation.WriteLockPhase.Recheck, ref lockMark);

					// The check is a GUARD: it decides whether the command runs, it never hands
					// values to it. Only the command is journaled, so whatever the check wrote into
					// an In, InOut or Out parameter is a side effect the replay cannot reproduce: a
					// command that consumed it ran live with an input its journal row does not
					// hold, and its replay diverged. So every parameter is restored to the caller's
					// value before the command, and the command's inputs are exactly the journaled
					// ones.
					//
					// A value that is expensive to compute and needed by both the check and the
					// command belongs in an Eval parameter: it is evaluated once under this write
					// lock (the re-check above), RestoreOriginals leaves it untouched, the command
					// reuses it (recomputeEvalParameters:false) and the journal captures it, so
					// the replay neither diverges nor recomputes it.
					parameters.RestoreOriginals();
					long entryIdBeforeEnact = this.EntryId;
					try
					{
						result = ExecuteCommandWithWriteLock(command, parameters, journalArguments, now, Ip, User, out journaledEntryId, recomputeEvalParameters: false);
					}
					catch (Exception enactException)
					{
						TryCaptureMisfire(entryIdBeforeEnact, now, enactException, command.Program, out capturedMisfire);
						throw;
					}
				}
				finally
				{
					EndWriteLockHold(holdMark);
					rwLock.ExitWriteLock();
					// Post-commit fan-out outside the exclusive section (see PerformCmd).
					dairy?.DrainPendingRecordNotifications();
				}

				// The command half is a command, so it speaks and arms exactly as PerformCmd
				// does, past the same commit and outside the same lock. A check that refused
				// returned above, before the command ran, so a refusal says nothing.
				HandOverPendingTells();
				DrainPendingArmings();
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformCheckThenCmd {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message} scriptForChk:{scriptForChk} scriptForCmd:{scriptForCmd}");
				// Released by the inner finally above, so observers stay out of the
				// exclusive section. A check that BLOCKED never gets here, and a check
				// that THREW never reserved an entry, so neither produces a verdict.
				RaiseMisfire(capturedMisfire, e);
				throw;
			}

			// Playbill final refactor: timeStamp is no longer read from parameters["Now"] (V2 may not
			// declare it). The `now` arriving as an argument is the authoritative source.
			timeStamp = now;

			return result;
		}

		internal string Perform(Program program, Parameters parameters)
		{
			return PerformCapturing(program, parameters, capture: null);
		}

		private string PerformCapturing(Program program, Parameters parameters, RentedOutput capture)
		{
			ArgumentNullException.ThrowIfNull(program);

			// Attention mechanism: an activation carries its commitment and attempt number
			// in its arguments. One hook here covers every replay path (sequential,
			// pipelined, follower), all of which perform through this method, and the live
			// activation, which the wake handler gates; the entry id is already assigned on
			// both. It is noted before the body runs, so an activation that misfires is
			// still a member of its commitment.
			if ((symbolTable.RecoveringState || symbolTable.AttentionActivationInProgress)
				&& parameters != null
				&& parameters.ContainsParameter(AttentionParameters.ArmedEntryId)
				&& parameters.ContainsParameter(AttentionParameters.Attempt))
			{
				NoteActivation(program.EntryId, parameters);
			}

			string result;

			// Every act, live or replayed, runs here, so this is where a failed act takes
			// back what it said (see SymbolTable.RetractActUtterances).
			symbolTable.BeginActUtterances();
			try
			{
				switch (this.CompiledModePolicy)
				{
					case CompilationModePolicy.Automatic:
						result = program.IsCompiledMode ? ExecuteCompiled(program, parameters, capture) : ExecuteInterpreted(program, capture);
						break;
					case CompilationModePolicy.AlwaysCompiled:
						// A program carrying a construct with no compiled lowering
						// (`tell`/`remember`) is forced interpreted by AdjustCompilationMode
						// even under AlwaysCompiled; honor that here instead of routing it
						// through ExecuteExpression, which has no lowering for it.
						result = program.IsCompiledMode ? ExecuteCompiled(program, parameters, capture) : ExecuteInterpreted(program, capture);
						break;
					case CompilationModePolicy.AlwaysInterpreted:
						result = ExecuteInterpreted(program, capture);
						break;
					default:
						throw new LanguageException("Unknown compilation mode");
				}
			}
			catch
			{
				symbolTable.RetractActUtterances(program.EntryId);
				throw;
			}

			dateOfLastActivity = DateTime.Now;

			return result;
		}

		private static string ExecuteCompiled(Program program, Parameters parameters, RentedOutput capture)
		{
			if (capture == null) return program.ExecuteExpression(parameters);
			program.ExecuteExpressionInto(parameters, capture);
			return string.Empty;
		}

		private static string ExecuteInterpreted(Program program, RentedOutput capture)
		{
			if (capture == null) return program.Execute();
			program.ExecuteInto(capture);
			return string.Empty;
		}

		internal string ComandForDairy(String script, string ip, string user)
		{
			Parser parser = ParsersPool.Rent();
			try
			{
				parser.SetSource(script);
				Program program = parser.Parse(isQuery: false, isCheck: false);
				program.SolveReferences(program.Parameters, withStaticValidation: false);
				String forDairy = program.ConvertToString(this.DatabaseType);
				return forDairy;
			}
			finally
			{
				ParsersPool.Return(parser);
			}
		}

		internal string ComandForDairy(String script, Parameters parameters)
		{
			Parser parser = ParsersPool.Rent();
			try
			{
				parser.SetSource(script);
				Program program = parser.Parse(isQuery: false, isCheck: false);
				program.LoadArguments(parameters);
				program.SolveReferences(parameters, withStaticValidation: true);
				string forDairy = program.ConvertToString(this.DatabaseType);
				return forDairy;
			}
			finally
			{
				ParsersPool.Return(parser);
			}
		}

		internal void ChangePrimaryKey()
		{
			if (dairy == null) throw new Exception("Repository its no configured yet.");

			dairy.ChangePrimaryKey();
		}

		private enum ActorTransitions { Recovering, Recovered, Lock, Alive }

		private volatile bool RecoveringStatusIsRunning = false;
		private volatile bool isCatchingUp = false;
		private volatile bool fenced = false;
		private volatile bool catchUpFailed = false;

		// Why a replay stopped -- primary rehydration or red-black catch-up alike. A
		// latch: the first reason wins and is never cleared, because a replay that
		// contradicted the record is never resumed on the same version.
		private volatile ReplaySuspension replaySuspension;

		internal bool TryGetReplaySuspension(out ReplaySuspension suspension)
		{
			suspension = replaySuspension;
			return suspension != null;
		}

		private volatile ActorTransitions currentTransition;

		// A follower that joins for a red-black handover is REHYDRATED (transition
		// reaches Recovered) yet must NOT serve until the handover completes. Recovered
		// alone therefore cannot mean "ready": while fenced, the rehydration transition
		// stays Recovered for the whole catch-up window, so gating IsAlive only on the
		// transition would report a fenced replica as alive. This gate is the single
		// source of truth for readiness across every hosting layer (StageManagerHook,
		// Performance): set on Start(asFollower:true), cleared on the handover.
		internal bool Fenced
		{
			get => fenced;
			set
			{
				// Raising the fence opens the window the replay ledger speaks for: every
				// entry replayed from here on is one whose verdict may still arrive.
				if (value && !fenced) fencedFromEntryId = this.EntryId + 1;
				fenced = value;
			}
		}

		// Latched when a red-black catch-up cannot re-apply a journaled ActorV2 Action
		// (see ReplayPendingEventsForRedBlack). A suspended catch-up must never be
		// promoted: the replica is not replay-compatible with the committed state.
		// Surfaced so a host can distinguish "still catching up" (IsAlive false,
		// CatchUpFailed false) from "catch-up suspended" (both false, this true) for
		// APM/alerting; UnlockAndRunAlive refuses to promote while this is true.
		internal bool CatchUpFailed => catchUpFailed;

		internal bool IsAlive => !fenced
								&& (currentTransition == ActorTransitions.Alive
								|| currentTransition == ActorTransitions.Recovered);

		// Red-black is a TOPOLOGY: two nodes over one journal, and a handover between them.
		// Every piece of it needs a thread that is not the caller's -- the loop that replays
		// the tail while the primary keeps writing, and the producer that feeds that replay
		// while a consumer applies it. A runtime with no worker threads has none to give, and
		// without this refusal the failure is not an error but a STALL: the task is queued to
		// a scheduler that will never run it, while the caller blocks waiting for its result.
		//
		// It is refused rather than drained in sequence, which is what rehydration does in the
		// same situation. The difference is not technical, it is what the thing IS: rehydration
		// has to work everywhere, because an actor cannot start without it. A handover does
		// not -- a host that cannot be given a second thread is a single node, and a handover
		// between one node and itself is not something to make work slowly. It is something to
		// say does not apply.
		//
		// The capability is a parameter so the decision can be driven both ways from a test
		// without pretending the host is something it is not.
		internal static void RefuseRedBlackWithoutWorkerThreads(bool hasNoWorkerThreads, string act)
		{
			if (!hasNoWorkerThreads) return;

			throw new LanguageException(
				$"{act} is part of the red-black handover, and this runtime has no worker threads to run it with. " +
				"The handover replays the primary's tail on a thread of its own while the caller waits for it, so " +
				"here it would not fail -- it would stall, queued behind a thread that never arrives. A host with " +
				"one thread is a single node: rehydrate it as the primary instead of standing it up as a follower " +
				"to be promoted.");
		}

		// Take control and run the last commands if there are any
		internal string LockWhileNotSyncronized()
		{
			RefuseRedBlackWithoutWorkerThreads(HasNoWorkerThreads, "Taking control of a fenced replica");

			if (RecoveringStatusIsRunning) return $"The follower it's already in {currentTransition} status";
			if (currentTransition == ActorTransitions.Recovering) return $"Invalid transition from {currentTransition} to {ActorTransitions.Recovering}";
			if (currentTransition == ActorTransitions.Lock) return $"Invalid transition from {currentTransition} to {ActorTransitions.Recovering}";

			// The catch-up replays an already-journaled tail exactly like the initial
			// rehydration, so it WRITES the actor's in-memory state and must serialize under
			// the write lock (thread-affine ReaderWriterLockSlim: acquired and released on the
			// same thread — the loop below stays on one background thread). The lock is taken
			// PER BATCH, not once for the whole window: an earlier version held a single write
			// lock from here until UnlockAndRunAlive let the loop exit (possibly indefinitely),
			// which starved every read — a fenced replica keeps reporting readiness through a
			// lock-free flag, yet any PerformQry (read lock) blocked for the entire catch-up,
			// including the idle wait after the head was reached. A fenced follower is the SOLE
			// writer of its own state (1-writer: the primary owns the shared journal), so the
			// lock only has to serialize each replayed batch; releasing it between batches lets
			// reads interleave and complete in bounded time while the follower catches up. This
			// mirrors the Cast's per-entry apply.
			//
			// The caller is unblocked as soon as the write lock is first engaged (so the method
			// returns promptly, before the first replay), via a blocking wait on this signal (no
			// busy-spin, proper memory barrier); a failure to acquire propagates to the caller
			// instead of hanging.
			var enteredLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			RecoveringStatusIsRunning = true;
			_ = Task.Run(() =>
			{
				bool signaledEntered = false;
				try
				{
					long lastIdAfterRecoveredState = 0;
					long previousLastIdAfterRecoveredState = 0;

					bool shouldExit = false;
					int retries = 0;
					//while (itsFollowerRunning) && lastIdAfterRecoveredState == the previous lastIdAfterRecoveredState
					while (!shouldExit)
					{
						previousLastIdAfterRecoveredState = lastIdAfterRecoveredState;

						// Brief per-batch write lock: held only while applying the replayed
						// tail, released before the inter-batch sleep so reads flow in the gap.
						try { EnterWriteLockToServe(); }
						catch (Exception ex)
						{
							if (!signaledEntered) { enteredLock.SetException(ex); signaledEntered = true; }
							return;
						}
						// Signal on the FIRST acquisition (before the replay): the caller observes
						// a catch-up that is genuinely running, and LockWhileNotSyncronized returns
						// promptly even when the first batch replays a large tail.
						if (!signaledEntered) { enteredLock.SetResult(); signaledEntered = true; }
						try
						{
							lastIdAfterRecoveredState = ReplayPendingEventsForRedBlack();
						}
						finally
						{
							rwLock.ExitWriteLock();
						}

						Debug.WriteLine("New Actor Version is trying to reach last Entry Id: " + lastIdAfterRecoveredState);
						Thread.Sleep(TimeSpan.FromSeconds(0.5));

						if (lastIdAfterRecoveredState != previousLastIdAfterRecoveredState)
							retries = 0;
						else
							retries++;

						bool wereReached = retries >= 3;

						shouldExit = RecoveringStatusIsRunning == false && wereReached;
					}
					Debug.WriteLine("New Actor Version reached last Entry Id: " + lastIdAfterRecoveredState);

					currentTransition = ActorTransitions.Alive;
				}
				catch (Exception catchUpEx)
				{
					// Catch-up could not complete: an ActorV2 Action could not be re-applied
					// (already latched + logged in ReplayPendingEventsForRedBlack), or a journal
					// record could not be parsed/resolved by the joining version. Do NOT transition
					// to Alive; the replica stays fenced and UnlockAndRunAlive refuses to promote
					// it. Observing the exception here also prevents an unobserved background-task
					// fault.
					if (!catchUpFailed)
					{
						catchUpFailed = true;
						LatchReplaySuspension(RecordNotReapplied(catchUpEx), catchUpEx);
					}
				}
				finally
				{
					// Never leave the caller blocked: if the loop threw before the first batch
					// engaged the lock and signaled, release the handoff signal here.
					if (!signaledEntered) enteredLock.SetResult();
				}
			});

			enteredLock.Task.Wait();

			return "Recovering status is running";
		}

		// The envelope crosses the actor's edge here and stops being the puppet's
		// business. Two things follow, and both are the transport's contract, not a
		// convenience: the handover does not wait for delivery, and a delivery failure
		// never fails the command. The sentence that says the actor spoke is already
		// durable and is factual on its own — whether it arrived is a later fact, and
		// ITransport owns it (retry, timeout, dead letter, backoff, and
		// RegisterFailureHandler, through which the transport reports what it could not
		// deliver). Turning a transport fault into a failed command would also be a lie
		// about an entry that is already committed.
		//
		// Not waiting is also what makes a tell work where there are no worker threads.
		// Blocking the only thread on a delivery that yields to the host loop is a
		// deadlock by construction — the thread that would complete it is the one being
		// parked. Handing over and returning lets the continuation run when control
		// reaches the loop, on that same single thread. The fault is observed either way
		// so a faulted Task is never left unobserved.
		private void HandOverPendingTells()
		{
			if (symbolTable.PendingTellCount == 0) return;

			ITransport transportSnapshot = Transport;
			while (symbolTable.TryDequeuePendingTell(out TellEnvelope envelope))
			{
				if (transportSnapshot != null)
				{
					HandOverToTransport(transportSnapshot, envelope);
				}
			}
		}

		private void HandOverToTransport(ITransport transport, TellEnvelope envelope)
		{
			try
			{
				Task delivery = transport.SendAsync(envelope);
				if (delivery == null) return;
				if (delivery.IsCompleted)
				{
					if (delivery.IsFaulted) ReportUndeliveredTell(transport, envelope, delivery.Exception);
					return;
				}
				delivery.ContinueWith(
					faulted => ReportUndeliveredTell(transport, envelope, faulted.Exception),
					CancellationToken.None,
					TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default);
			}
			catch (Exception e)
			{
				// A transport that throws before returning its Task. Same verdict: the
				// command stands, the delivery did not.
				ReportUndeliveredTell(transport, envelope, e);
			}
		}

		// Puppeteer's own trace of a handover that did not cross. The authoritative
		// channel is the transport's failure handler and, through it, the journal's
		// non-delivery verdict ("unacknowledged by <Addressee>"); this only makes sure a
		// fault is never silent and never unobserved.
		private void ReportUndeliveredTell(ITransport transport, TellEnvelope envelope, Exception failure)
		{
			Exception reported = (failure as AggregateException)?.GetBaseException() ?? failure;
			Debug.WriteLine($"Tell handover failed. actor:{Name} envelope:{envelope.Id} message:{envelope.MessageName} addressee:{envelope.Addressee} transport:{transport?.WitnessName} errorType:{reported?.GetType()} errorDescri:{reported?.Message}");
		}

		private long ReplayPendingEventsForRedBlack()
		{
			// Red-black catch-up is a REPLAY of already-journaled events — exactly like the
			// initial rehydration (EventSourcingStorage), which runs under RecoveringState.
			// The catch-up primitive must run under the SAME flag; running it as live
			// execution is the asymmetry that broke `tell` re-application during the
			// cutover window: a tell re-applied with RecoveringState=false falls into
			// TellStatement's LIVE branch, which re-dispatches a ghost message, instead
			// of the replay branch that captures it for takeover re-delivery
			// (RegisterReissueEnvelope). It also keeps
			// writeNewEntry=false, so catch-up never re-persists an already-journaled entry.
			// Save/restore so looped/nested calls compose. The domain-facing replay
			// signal (ItIsThePresent global) derives from this flag
			// at its setter — see SymbolTable.RecoveringState.
			bool priorRecoveringState = symbolTable.RecoveringState;
			symbolTable.RecoveringState = true;

			eventsQueue = new BlockingCollection<EventData>(MAX_NORMAL_LOAD_POOL_SIZE);

			// Producer (RehydrateFromEvent -> IActorEventJournalClient.ReplayEvent ->
			// eventsQueue.Add) and consumer (the drain loop below) MUST overlap. eventsQueue is
			// BOUNDED to MAX_NORMAL_LOAD_POOL_SIZE, so Add BLOCKS once the queue is full. If the
			// producer ran to completion before the consumer started (the earlier shape), any
			// backlog larger than the queue capacity would block Add forever — no drainer runs on
			// the same thread — a self-deadlock that also strands the actor write lock held by the
			// catch-up loop, so every later read (EnterReadLock) hangs behind it. The normal
			// rehydration path (EventSourcingStorage) already avoids this by overlapping the two;
			// mirror it. The CONSUMER stays on THIS thread because Perform mutates actor state under
			// the write lock and ReaderWriterLockSlim is thread-affine — so the PRODUCER is the side
			// that moves to a Task (it only reads the journal and enqueues; no state, no lock).
			// fromEntryId is captured here so the producer replays from the EntryId as of method
			// entry, unaffected by the consumer advancing this.EntryId as it drains.
			long fromEntryId = this.EntryId;
			BlockingCollection<EventData> localQueue = eventsQueue;
			Parser parser = ParsersPool.Rent();
			HashSet<long> heldVerdictIds = CollectHeldVerdictIds();
			StartDeferringGlobalSignatures();
			bool deferringGlobalSignatures = true;
			Task<long> producerTask = Task.Run(() =>
			{
				try
				{
					return dairy.RehydrateFromEvent(fromEntryId);
				}
				finally
				{
					localQueue.CompleteAdding();
				}
			});

			Exception consumerException = null;
			try
			{
				try
				{
				foreach (EventData eventData in eventsQueue.GetConsumingEnumerable())
				{
					Program program;
					switch (eventData)
					{
						case ScriptEventData scriptEvent:
							if (String.IsNullOrEmpty(scriptEvent.Script)) throw new LanguageException("Script cannot be null or empty");
							parser.SetSource(scriptEvent.Script);
							program = parser.Rehydrate();
							// Honor the actor's real execution policy (see GenerateAndRentProgram):
							// an AlwaysCompiled actor must run the replayed script compiled.
							program.AdjustCompilationMode(useInterpretedMode: true, this.CompiledModePolicy);
							program.Parameters = ParametersPool.Rent();
							program.SolveParameters(program.Parameters);
							break;

						case ActionEventData actionEvent:
							if (actionEvent.ActionId < 0) throw new LanguageException("ActionId cannot be negative");
							// Phase 5: legacy "does not exist" throw dropped — see
							// matching comment in the other replay dispatch paths.
							if (!actionCommands.TryGetValue(actionEvent.ActionId, out CommandCacheEntry cacheEntry))
							{
								continue;
							}
							program = cacheEntry.Program;
							program.Parameters.LoadArguments(actionEvent.Arguments);
							break;

						default:
							throw new LanguageException($"Unsupported event data type: {eventData.GetType().Name}");
					}

					// Now is a SYSTEM parameter excluded from the journal; it is re-injected from
					// the journaled OccurredAt for Script (V1) and Action (V2), before
					// SolveReferences/Perform (synchronous loop of the red-black replay).
					program.Parameters["Now", typeof(DateTime)] = eventData.OccurredAt;

					if (!actionCommands.ContainsAction(program.Script))
						// Replay, not admission — see the EventSourcingStorage resolver stage.
						using (ReplayResolutionScope.Enter())
							program.SolveReferences(program.Parameters, withStaticValidation: true);
					else if (!program.IsCompiledMode)
						// Interpreted cached Action: rebind the @parameter Ids to this
						// invocation's arguments before the interpreted Perform. See the
						// matching comment in the EventSourcingStorage resolver stage.
						program.SolveParameters(program.Parameters);

					Exception replayFailure = null;
					try
					{
						using (ReplayResolutionScope.Enter())
							Perform(program, program.Parameters);
						// B.1c: free the resolved AST of compiled cached Actions
						// during red-black replay (ActionEventData only; mirror of
						// the primary rehydration path).
						if (eventData is ActionEventData)
							program.ReleaseStatements(this.DatabaseType);
					}
					catch (Exception replayEx)
					{
						replayFailure = replayEx;
					}

					if (eventData is ActionEventData)
					{
						// V2 red-black policy. An ActorV2 Action is journaled ONCE, its text is
						// immutable and it carries no per-invocation outcome, so the outcome of
						// re-applying it is read against the record (ContradictsTheRecord): a
						// misfire the primary's plane holds reproduces and is skipped, so the
						// replayed state matches the primary's; a failure the record does not
						// account for, a failure other than the recorded one, or a success where
						// the primary misfired is a change of the domain version between the two
						// nodes -- exactly what a join is the place to catch. Red-black
						// rehydration is ordered and single-threaded, so the transient causes of
						// a live failure do not reproduce and cannot be what is seen here.
						// Without a plane a failure cannot be classified, and a join with no
						// oracle suspends rather than promote a state it cannot vouch for.
						// Suspend = latch the reason, record it loudly, abort so the replica stays
						// fenced; EntryId is NOT advanced past the offending Action.
						string faultingLine = replayFailure == null ? string.Empty : program.GetCommandErrorLine();
						ReplayJudgement judgement = JudgeAgainstTheRecord(eventData.EntryId, eventData.OccurredAt, replayFailure, faultingLine,
							strictWithoutOracle: true, heldVerdictIds, out ReplaySuspension suspension, out _);
						if (judgement == ReplayJudgement.Contradiction)
						{
							catchUpFailed = true;
							throw LatchReplaySuspension(suspension, replayFailure ?? new LanguageException(suspension.Message));
						}

						if (replayFailure != null)
						{
							// Skipped as the primary skipped it. Nothing is written: a replay states
							// nothing about a verdict it did not author. The primary's reaches this
							// plane through the shared store or the replication channel, and an
							// awaited one is judged when it arrives or at the handover
							// (ReconcileReplayOutcomes).
							string account = judgement == ReplayJudgement.AwaitingVerdict
								? $"Red-black replay observed a failure at EntryId {eventData.EntryId} that the plane does not yet account for; the entry is skipped and the verdict is awaited until the handover."
								: $"Red-black replay reproduced the recorded misfire at EntryId {eventData.EntryId}; the entry is skipped as the primary skipped it.";
							Logger.Error(account, replayFailure);
						}
					}
					else
					{
						if (fenced) NoteLegacyEntryWhileFenced(eventData.EntryId);

						if (replayFailure != null)
						{
							// Legacy ScriptEventData: the script row is a self-contained, faithful record
							// of an ATTEMPTED command; replay must fail the SAME permissive way (logged
							// and skipped) so the replayed state matches the primary's. Nothing is
							// written: see the bulk rehydration path.
							Logger.Error($"Red-black replay skipped a failed script at EntryId {eventData.EntryId} (legacy permissive path).", replayFailure);
							Console.WriteLine("Error during red-black replay at EntryId: " + eventData.EntryId);
						}
					}

					if (eventData is ScriptEventData)
						ParametersPool.Return(program.Parameters);

					this.EntryId = Int64.Max(eventData.EntryId, this.EntryId);

					LabInstrumentation.IncrementReplayEventsCounted();
					LabInstrumentation.OnReplayEventCounted?.Invoke(eventData.EntryId);
				}
				}
				catch (Exception consumerEx)
				{
					// The consumer failed mid-drain. Unblock a producer that may be parked on a
					// full-queue Add (CompleteAdding makes the pending/next Add throw) so its Task
					// can finish instead of leaking a blocked thread, then rethrow the root cause.
					consumerException = consumerEx;
					eventsQueue.CompleteAdding();
				}

				long lastEntryId;
				try
				{
					lastEntryId = producerTask.GetAwaiter().GetResult();
				}
				catch
				{
					// If the consumer already failed, its exception is the root cause; surface it
					// over the producer's secondary InvalidOperationException raised by the
					// CompleteAdding unblock above.
					if (consumerException != null) throw consumerException;
					throw;
				}

				if (consumerException != null) throw consumerException;

				deferringGlobalSignatures = false;
				FinishDeferringGlobalSignatures(freeze: true);

				this.EntryId = Int64.Max(lastEntryId, this.EntryId);
				return this.EntryId;
			}
			finally
			{
				if (deferringGlobalSignatures) FinishDeferringGlobalSignatures(freeze: false);
				ParsersPool.Return(parser);
				eventsQueue = null;
				symbolTable.RecoveringState = priorRecoveringState;
			}
		}

		internal void UnlockAndRunAlive()
		{
			if (catchUpFailed)
			{
				string reason = replaySuspension == null
					? "the joining version could not re-apply a journaled Action"
					: replaySuspension.Message;
				throw new LanguageException($"Cannot run alive: red-black was suspended ({reason}). The replica is not replay-compatible with the committed state and stays fenced.");
			}

			// The handover is where an awaited verdict becomes final: the primary's plane
			// has had the whole catch-up to deliver it, so a failure still unaccounted for
			// did not happen live, and a verdict held for an act this replica applied
			// whole says the same the other way round.
			ReplaySuspension unresolved = ReconcileReplayOutcomes(closing: true);
			if (unresolved != null)
			{
				catchUpFailed = true;
				throw LatchReplaySuspension(unresolved, new LanguageException(unresolved.Message));
			}
			if (!RecoveringStatusIsRunning) throw new Exception("The follower it's already stopped.");
			if (currentTransition == ActorTransitions.Recovering) throw new Exception($"Invalid transition from {currentTransition} to {ActorTransitions.Recovering}");
			if (currentTransition == ActorTransitions.Alive) throw new Exception($"Invalid transition from {currentTransition} to {ActorTransitions.Alive}");

			RecoveringStatusIsRunning = false;
			// Handover done: lift the fence so readiness reflects the served state. Kept
			// in the core so IsAlive stays honest even when a host drives the hook directly.
			fenced = false;

			// Red-black takeover: now primary, re-issue any tell the outgoing node
			// journaled but never delivered (its transport send buffer died at power-off).
			// Runs after the fence is lifted, so it is primary-only by construction — a
			// fenced follower never reaches here (1-writer / no external effect while
			// fenced). Synchronous, so a host that flips readiness right after this call
			// observes the re-delivered tell.
			ReissuePendingTells();
		}

		// Red-black takeover re-delivery. A tell journaled-as-issued by the outgoing node
		// but whose delivery it never completed (its transport send buffer died with the
		// power-off) is still durable in the shared journal. On becoming primary the
		// successor re-issues it through its own transport. Safe against double delivery:
		// the tell carries a `once` id, so the addressee dedups by envelope id whether or
		// not the first attempt ever reached the wire. Delivery outside any lock, mirroring
		// the live post-commit drain (delivery is the transport's problem).
		internal void ReissuePendingTells()
		{
			ITransport transport = _transport;
			if (transport == null) return;

			IReadOnlyList<TellEnvelope> pending = symbolTable.CollectPendingReissueEnvelopes();
			if (pending.Count == 0) return;

			// TEMPORARY INSTRUMENTATION (remove once the feature is stable): a field run
			// can be analyzed from the log — how many tells the takeover re-issued and
			// which envelope id / addressee each carried.
			Logger.Debug($"[Tell.Reissue] takeover of actor '{Name}' re-issuing {pending.Count} pending tell(s) from the journal.");

			foreach (TellEnvelope envelope in pending)
			{
				try
				{
					Logger.Debug($"[Tell.Reissue] re-issuing tell '{envelope.Id}' message='{envelope.MessageName}' to '{envelope.Addressee}'('{envelope.AddresseeInstanceId}').");
					transport.SendAsync(envelope).GetAwaiter().GetResult();
				}
				catch (Exception e)
				{
					// Delivery is the transport's problem; a failed re-issue leaves the tell
					// pending (its fate stays recoverable). Surface it for analysis.
					Logger.Error($"[Tell.Reissue] failed to re-issue tell '{envelope.Id}' to '{envelope.Addressee}' on takeover of actor '{Name}'.", e);
				}
			}
		}

		internal void CatchUpFromJournal(long targetEntryId)
		{
			// The second act of the same topology, and reached by its own callers (the
			// ensemble's promotion, a host's explicit catch-up). It replays through a
			// producer task the caller then blocks on, so it
			// stalls in exactly the way described above.
			RefuseRedBlackWithoutWorkerThreads(HasNoWorkerThreads, "Catching up a replica from the journal");

			if (targetEntryId < 0) throw new ArgumentException("targetEntryId must be non-negative", nameof(targetEntryId));
			if (isCatchingUp) throw new InvalidOperationException("CatchUp already in progress for this actor");
			if (currentTransition != ActorTransitions.Recovered && currentTransition != ActorTransitions.Alive)
				throw new InvalidOperationException($"CatchUp requires Recovered or Alive state, current: {currentTransition}");
			if (this.EntryId >= targetEntryId) return;

			long fromEntryId = this.EntryId;
			Stopwatch stopwatch = Stopwatch.StartNew();

			isCatchingUp = true;
			try
			{
				EnterWriteLockToServe();
				try
				{
					while (this.EntryId < targetEntryId)
					{
						try
						{
							ReplayPendingEventsForRedBlack();
						}
						catch (Exception catchUpEx) when (!catchUpFailed)
						{
							// Not an execution failure (those latch their own reason inside the
							// drain): a record the joining version could not read, parse or
							// resolve before executing it. An admitted act was well-formed when it
							// was admitted, so this is a divergence by construction and the plane
							// is not consulted.
							catchUpFailed = true;
							throw LatchReplaySuspension(RecordNotReapplied(catchUpEx), catchUpEx);
						}
						if (this.EntryId < targetEntryId)
							Thread.Sleep(TimeSpan.FromSeconds(0.5));
					}

					// A verdict may have landed since its entry was replayed. What is still
					// missing keeps being awaited: this is not the handover.
					ReplaySuspension contradiction = ReconcileReplayOutcomes(closing: false);
					if (contradiction != null)
					{
						catchUpFailed = true;
						throw LatchReplaySuspension(contradiction, new LanguageException(contradiction.Message));
					}
				}
				finally
				{
					rwLock.ExitWriteLock();
				}
			}
			finally
			{
				isCatchingUp = false;
				stopwatch.Stop();
				LabInstrumentation.OnMaterializeCatchUp?.Invoke(fromEntryId, this.EntryId, stopwatch.ElapsedTicks);
			}
		}

		internal string PerformTrim(DateTime trimmed)
		{
			try
			{
				EnterWriteLockToServe();
				try
				{
					dairy.Trim(trimmed);
				}
				finally
				{
					rwLock.ExitWriteLock();
				}
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformTrim {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message}");
				throw;
			}

			string result = $"Trimmed = {trimmed};";

			return result;
		}

		// Stage 4: Single-flight fail-fast. Policy "1 and only 1 Distill at a time";
		// the second concurrent caller gets a LanguageException, it is neither queued nor coalesced.
		//
		// Reason: coalescing only made sense if reactions could trigger Distill
		// automatically (the planned metadata.Distill, discarded in Stage 4 — a
		// developer could put it on a frequent pattern without understanding the cost). Without
		// an auto-trigger, the only source of Distill is operational/human (cron, admin,
		// manual command). In that context, fail-fast is honest: two operators
		// invoking it simultaneously immediately understand one is in progress, not that
		// "it takes a long time silently".
		private readonly SemaphoreSlim distillRunSem = new SemaphoreSlim(1, 1);

		// Counter exposed for tests: increments on each real execution of
		// dairy.Distill. Useful to verify that calls throwing LanguageException
		// do not increment.
		internal long DistillRunCount;

		// Test seam: hook that runs inside the runner, after taking rwLock but
		// before calling dairy.Distill. Tests use it to stall the runner and exercise
		// the concurrent behaviour. Production never sets it.
		internal Action TestHookBeforeRunDistill;

		// True when a Distill would find nothing to remove: no elision marker was recorded
		// since the last Distill of this handler completed, and the journal has not grown
		// past an elided last entry that Distill had to keep. Unknown counts as dirty: a
		// handler that has not distilled yet, or one whose journal is buffered toward a
		// remote store, always runs.
		internal bool NothingToDistill
		{
			get
			{
				if (dairy == null || dairy.HasLocalBuffer) return false;
				EventElisionStorage elisions = dairy.Storage?.EventElisionStorage;
				if (elisions == null) return false;
				return elisions.NothingToDistill(EntryId);
			}
		}

		internal void Distill()
		{
			if (dairy == null) throw new LanguageException("Diary is not initialized. Call EventSourcingStorage first.");

			if (!distillRunSem.Wait(0))
			{
				throw new LanguageException("Distill already in progress. Only one Distill at a time is allowed.");
			}

			try
			{
				EnterWriteLockToServe();
				try
				{
					Interlocked.Increment(ref DistillRunCount);
					EventElisionStorage elisions = dairy.Storage?.EventElisionStorage;
					long generationAtStart = elisions?.ElisionGeneration ?? 0;
					long headAtStart = EntryId;
					TestHookBeforeRunDistill?.Invoke();
					dairy.Distill();
					if (elisions != null)
					{
						long pendingTail = headAtStart > 0 && elisions.IsEventElided(headAtStart) ? headAtStart : 0;
						elisions.RecordDistilled(generationAtStart, pendingTail);
					}
				}
				finally
				{
					rwLock.ExitWriteLock();
				}
			}
			catch (Exception e)
			{
				Debug.WriteLine($"Distill {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message}");
				throw;
			}
			finally
			{
				distillRunSem.Release();
			}
		}

		internal MemoryStream PerformArchive(DateTime startDate, DateTime endDate)
		{
			MemoryStream compressedInserts;
			try
			{
				try
				{
					compressedInserts = dairy.Archive(startDate, endDate);
				}
				finally
				{

				}
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformArchived {DateTime.Now} errorType:{e.GetType()} errorDescription:{e.Message}");
				throw;
			}

			return compressedInserts;
		}

		internal static IEnumerable<string> PerformListActorsToLoad(string dbType, string connectionString, double minimumContributionPercent)
		{
			if (minimumContributionPercent < 0 && minimumContributionPercent > 100) throw new ArgumentException(nameof(minimumContributionPercent));

			IEnumerable<string> result;
			try
			{
				result = Diary.ListActorsToLoad(dbType, connectionString, minimumContributionPercent);
			}
			catch (Exception e)
			{
				Debug.WriteLine($"PerformListActorsToLoad {DateTime.Now} errorType:{e.GetType()} errorDescri:{e.Message}");
				throw;
			}

			return result;
		}

		// The dialect the journal writes argument values in, for whoever renders them
		// outside the journal (PerformError).
		internal DatabaseType JournalDatabaseType => DatabaseType;

		private DatabaseType DatabaseType
		{
			get
			{
				return dairy == null ? DatabaseType.IN_MEMORY : dairy.DatabaseType;
			}
		}

		private readonly CommandCache actionCommands = new CommandCache();

		// Reflection anchors for cross-class access (see Reaction.IsActionKnown).
		// Using nameof here ensures these break at compile time if the underlying members are renamed.
		internal const string ActionCommandsFieldName = nameof(actionCommands);
		internal const string ContainsActionMethodName = nameof(CommandCache.ContainsAction);

		internal readonly ConcurrentDictionary<string, Program> cachedQueries = new ConcurrentDictionary<string, Program>();

		// B.2 ext: sliding window of the most recently executed script entries.
		// Captured at the tail of ExecuteCommandWithWriteLock / PerformCmdAsync
		// after the journal write succeeds, so a Reaction whose EntryId is in
		// the window can reuse the already-parsed-and-resolved Program instead
		// of re-parsing. Scope: V1 JournalEntry.IsScript (no parameters) — these
		// are the entries whose Programs are NOT in actionCommands; ActionEvents
		// already benefit from actionCommands.cmdCacheById in O(1).
		//
		// Window size > 1 is required because multiple Reactions consume the
		// same EntryId at slightly different rates: a single-slot cache would
		// be overwritten by the next live write before the slower follower had
		// a chance to read it. The window is sized as a power of two so the
		// cursor → slot mapping is a bitwise AND. T=32 is a default trade-off
		// (small fixed memory, generous enough for typical concurrent fan-out).
		//
		// Concurrency: a monotonically-increasing cursor (Interlocked.Increment)
		// picks the slot for each publish; slots are written/read with Volatile
		// to ensure the Program reference and EntryId are seen consistently by
		// followers. Stale slots are tolerated: TryGetLastExecutedScript scans
		// the whole window and only returns on an EntryId match. Lookups are
		// O(WindowSize); for T=32 that is well under a single parse cost.
		internal sealed class LastExecutedScriptEntry
		{
			internal readonly long EntryId;
			internal readonly Program Program;
			internal LastExecutedScriptEntry(long entryId, Program program)
			{
				ArgumentNullException.ThrowIfNull(program);
				EntryId = entryId;
				Program = program;
			}
		}

		private const int LastExecutedScriptWindowSize = 32;
		private const int LastExecutedScriptWindowMask = LastExecutedScriptWindowSize - 1;
		private readonly LastExecutedScriptEntry[] lastExecutedScriptWindow = new LastExecutedScriptEntry[LastExecutedScriptWindowSize];
		private int lastExecutedScriptCursor = -1;
		private long lastExecutedScriptHits;
		private long lastExecutedScriptMisses;

		private void PublishLastExecutedScript(long entryId, Program program)
		{
			ArgumentNullException.ThrowIfNull(program);

			int next = Interlocked.Increment(ref lastExecutedScriptCursor);
			int slot = next & LastExecutedScriptWindowMask;
			Volatile.Write(ref lastExecutedScriptWindow[slot], new LastExecutedScriptEntry(entryId, program));
		}

		internal Program TryGetLastExecutedScript(long entryId)
		{
			for (int i = 0; i < LastExecutedScriptWindowSize; i++)
			{
				LastExecutedScriptEntry snap = Volatile.Read(ref lastExecutedScriptWindow[i]);
				if (snap != null && snap.EntryId == entryId)
				{
					Interlocked.Increment(ref lastExecutedScriptHits);
					return snap.Program;
				}
			}
			Interlocked.Increment(ref lastExecutedScriptMisses);
			return null;
		}

		internal long LastExecutedScriptHits => Interlocked.Read(ref lastExecutedScriptHits);
		internal long LastExecutedScriptMisses => Interlocked.Read(ref lastExecutedScriptMisses);
		internal int LastExecutedScriptWindowCapacity => LastExecutedScriptWindowSize;

		// Read without a lock: commands prepare against it before taking the write lock, and
		// Reactions look Actions up from their own threads. Every mutation happens under the
		// write lock, so writers never race each other.
		// An Action's identity is its body AND its parameter shape (see ParameterShape): one body
		// text may key several entries, one per parameter list it was performed with. The by-script
		// index therefore holds an array per text, replaced (never mutated) on every write so a
		// lock-free reader always sees a complete one. Writers hold the write lock, or run on the
		// single-threaded replay of Define entries.
		private class CommandCache
		{
			private readonly ConcurrentDictionary<string, CommandCacheEntry[]> cmdCacheByScript = new ConcurrentDictionary<string, CommandCacheEntry[]>();
			private readonly ConcurrentDictionary<int, CommandCacheEntry> cmdCacheById = new ConcurrentDictionary<int, CommandCacheEntry>();
			internal CommandCacheEntry Add(int id, string script, Program program, Parameters shapeParameters, string parameterDeclarations, IReadOnlyDictionary<string, Type> globalSignature = null)
			{
				if (id < 0) throw new ArgumentNullException(nameof(id));
				ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
				ArgumentNullException.ThrowIfNull(program);
				ArgumentNullException.ThrowIfNull(shapeParameters);
				ArgumentNullException.ThrowIfNull(parameterDeclarations);

				CommandCacheEntry commandCacheEntry = new CommandCacheEntry(id, script, program, new ParameterShape(shapeParameters), parameterDeclarations, globalSignature);

				IndexByScript(script, commandCacheEntry);
				cmdCacheById.TryAdd(id, commandCacheEntry);

				return commandCacheEntry;
			}

			// Register an additional script-text key pointing at an existing entry.
			// Used by the command dispatch two-tier lookup: the canonical body text is
			// the identity key (matches the rehydration path), and the raw endpoint text
			// is aliased to the same entry so repeated identical calls fast-hit without
			// re-rendering the canonical form. Same id/Program — never a new Action.
			internal void AddScriptAlias(string script, CommandCacheEntry entry)
			{
				ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
				ArgumentNullException.ThrowIfNull(entry);

				IndexByScript(script, entry);
			}

			// A text keeps the first entry registered for each shape, as the single-valued index
			// it replaces kept the first entry registered for each text.
			private void IndexByScript(string script, CommandCacheEntry entry)
			{
				cmdCacheByScript.AddOrUpdate(
					script,
					static (_, added) => new[] { added },
					static (_, existing, added) =>
					{
						foreach (CommandCacheEntry known in existing)
						{
							if (ReferenceEquals(known, added) || known.Shape.SameAs(added.Shape)) return existing;
						}
						var grown = new CommandCacheEntry[existing.Length + 1];
						Array.Copy(existing, grown, existing.Length);
						grown[existing.Length] = added;
						return grown;
					},
					entry);
			}

			// The entry of this text whose parameter shape is the one the call bound.
			internal bool TryGetValue(string script, Parameters parameters, out CommandCacheEntry statements)
			{
				ArgumentNullException.ThrowIfNull(script);
				ArgumentNullException.ThrowIfNull(parameters);

				if (cmdCacheByScript.TryGetValue(script, out CommandCacheEntry[] entries))
				{
					foreach (CommandCacheEntry entry in entries)
					{
						if (parameters.HasUserShape(entry.Shape))
						{
							statements = entry;
							return true;
						}
					}
				}
				statements = null;
				return false;
			}

			internal IReadOnlyList<CommandCacheEntry> Entries()
			{
				return cmdCacheById.Values.OrderBy(entry => entry.Id).ToList();
			}

			internal bool TryGetValue(int id, out CommandCacheEntry CommandCache)
			{
				return cmdCacheById.TryGetValue(id, out CommandCache);
			}

			internal bool ContainsAction(int actionId)
			{
				return cmdCacheById.ContainsKey(actionId);
			}
			internal bool ContainsAction(string script)
			{
				return cmdCacheByScript.ContainsKey(script);
			}

			// Attention mechanism: evict a body whose every commitment has closed. Every
			// entry of the body (one per parameter shape) leaves under all its keys:
			// canonical render, raw-text aliases, id. A later identical body is minted
			// afresh from the Define the journal keeps. Callers hold the write lock, as
			// every other mutation of this cache.
			internal bool RemoveByScript(string script)
			{
				ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
				if (!cmdCacheByScript.TryGetValue(script, out CommandCacheEntry[] evicted)) return false;

				var rewritten = new List<KeyValuePair<string, CommandCacheEntry[]>>();
				foreach (KeyValuePair<string, CommandCacheEntry[]> pair in cmdCacheByScript)
				{
					var kept = new List<CommandCacheEntry>(pair.Value.Length);
					foreach (CommandCacheEntry entry in pair.Value)
					{
						if (Array.IndexOf(evicted, entry) < 0) kept.Add(entry);
					}
					if (kept.Count != pair.Value.Length) rewritten.Add(new KeyValuePair<string, CommandCacheEntry[]>(pair.Key, kept.ToArray()));
				}
				foreach (KeyValuePair<string, CommandCacheEntry[]> pair in rewritten)
				{
					if (pair.Value.Length == 0) cmdCacheByScript.TryRemove(pair.Key, out _);
					else cmdCacheByScript[pair.Key] = pair.Value;
				}
				foreach (CommandCacheEntry entry in evicted)
				{
					cmdCacheById.TryRemove(entry.Id, out _);
					entry.MarkEvicted();
				}
				return true;
			}
		}

		internal class CommandCacheEntry
		{
			// Shared empty signature so entries built on paths that do not freeze a
			// signature (V1 AddKnownAction) never expose a null map.
			private static readonly IReadOnlyDictionary<string, Type> EmptyGlobalSignature =
				new Dictionary<string, Type>(0);

			private readonly int id;
			private readonly string script;
			private readonly Program program;
			private volatile IReadOnlyDictionary<string, Type> globalSignature;
			private readonly string parameterDeclarations;
			private readonly ParameterShape shape;
			internal CommandCacheEntry(int id, string script, Program program, ParameterShape shape, string parameterDeclarations, IReadOnlyDictionary<string, Type> globalSignature = null)
			{
				ArgumentNullException.ThrowIfNullOrWhiteSpace(script);
				ArgumentNullException.ThrowIfNull(program);
				ArgumentNullException.ThrowIfNull(shape);
				ArgumentNullException.ThrowIfNull(parameterDeclarations);

				this.id = id;
				this.script = script;
				this.program = program;
				this.shape = shape;
				this.parameterDeclarations = parameterDeclarations;
				this.globalSignature = globalSignature ?? EmptyGlobalSignature;
			}

			internal int Id { get { return id; } }

			// The parameter list the Action's Define declared, frozen with the entry: the half of
			// the Action's identity its body text does not carry (see ParameterShape).
			internal ParameterShape Shape { get { return shape; } }

			internal string Script { get { return script; } }

			// A command that found this entry before the lock may reach admission after the
			// entry left the cache; admission reads this to prepare it anew.
			private volatile bool evicted;

			internal bool IsEvicted { get { return evicted; } }

			internal void MarkEvicted()
			{
				evicted = true;
			}

			internal Program Program { get { return program; } }

			// A2 (reactions ref-resolution): the immutable { globalName -> ForcedType }
			// signature resolved once, under the write lock, with the actor's globals in
			// scope. A Reaction observing this Action reuses these exact per-Action global
			// types to seed its own (separate) symbol table before resolving the body, so
			// reference resolution no longer depends on which events the Reaction happened
			// to replay. An Action materialized during a replay drain is frozen when the
			// drain ends and reads as empty until then; the map itself is never mutated, so
			// it is safe to share across the Reaction threads.
			internal IReadOnlyDictionary<string, Type> GlobalSignature { get { return globalSignature; } }

			internal void FreezeDeferredGlobalSignature(IReadOnlyDictionary<string, Type> signature)
			{
				globalSignature = signature ?? EmptyGlobalSignature;
			}

			// The Action's parameter declarations, rendered once when the Action enters the
			// cache and never mutated, so a Reaction can read the Action's shape off the write
			// lock. Program.Parameters is not that: it is bound to the Parameters instance of
			// whichever invocation last loaded its arguments (or, compiled, of the first one),
			// an instance the caller owns and the pool recycles, so its contents can change
			// under a reader on another thread at any moment.
			internal string ParameterDeclarations { get { return parameterDeclarations; } }

		}

		internal static void RegisterShutdownHandlers(Action shutdownCallback)
		{
			ArgumentNullException.ThrowIfNull(shutdownCallback);

			// Register handlers for SIGTERM and SIGINT (Ctrl+C) for graceful shutdown.
			// Kubernetes sends SIGTERM to the pod before forcing a kill.
			Console.CancelKeyPress += (sender, e) =>
			{
				e.Cancel = true; // Prevent immediate termination.
				System.Diagnostics.Debug.WriteLine("[ActorHandler] SIGINT (Ctrl+C) received. Initiating graceful shutdown...");
				shutdownCallback();
			};

			AppDomain.CurrentDomain.ProcessExit += (sender, e) =>
			{
				System.Diagnostics.Debug.WriteLine("[ActorHandler] SIGTERM/ProcessExit received. Initiating graceful shutdown...");
				shutdownCallback();
			};

			System.Diagnostics.Debug.WriteLine("[ActorHandler] Shutdown handlers registered (SIGTERM, SIGINT).");
		}

		// ================================================================
		// IActorIntrospection — read-only inspection surface (CLI / AI / MCP).
		// Separated from the domain DSL by construction: ANY actor has these
		// verbs by virtue of being Puppeteer, not by virtue of its domain.
		// Today a single verb: ShowEntry. Range / Find / Describe arrive in
		// later steps of the AI-native CLI (handoff 2026-05-31).
		// ================================================================

		public string ShowEntry(long entryId)
		{
			if (entryId <= 0)
				throw new LanguageException($"EntryId {entryId} must be greater than zero.");
			if (dairy == null)
				throw new LanguageException($"Actor '{Name}' has no EventSourcingStorage configured; nothing to introspect.");

			// afterEntryId is exclusive in ReadRecordsAfter — we request from
			// entryId-1 to include entryId. For large journals, the next step
			// (Range / Find) requires a direct ReadRecord(entryId) in DiaryStorage;
			// today the existing path suffices because the hello-world case works on
			// small journals.
			var records = new List<MaterializationRecord>();
			dairy.Storage.ReadRecordsAfter(entryId - 1, records);

			foreach (var record in records)
			{
				if (record.EntryId == entryId)
					return FormatEntryAsToon(record);
				if (record.EntryId > entryId)
					break; // records come sorted ascending
			}

			throw new LanguageException($"Entry {entryId} not found in actor '{Name}'.");
		}

		public string ShowAction(int actionId)
		{
			if (actionId <= 0)
				throw new LanguageException($"ActionId {actionId} must be greater than zero.");
			if (dairy == null)
				throw new LanguageException($"Actor '{Name}' has no EventSourcingStorage configured; nothing to introspect.");

			// Full scan: we filter Define entries with an ActionId match. In case
			// of redefinitions, the highest EntryId wins (signed policy). This
			// is O(n) over the journal — acceptable for the hello-world case. A
			// later layer can index Define-by-actionId in DiaryStorage if
			// performance warrants it.
			var records = new List<MaterializationRecord>();
			dairy.Storage.ReadRecordsAfter(0, records);

			MaterializationRecord? latest = null;
			foreach (var record in records)
			{
				if (record.Kind != MaterializationRecordKind.Define) continue;
				if (record.ActionId != actionId) continue;
				if (!latest.HasValue || record.EntryId > latest.Value.EntryId)
					latest = record;
			}

			if (!latest.HasValue)
				throw new LanguageException($"Action {actionId} has no Define entry in actor '{Name}'.");

			return FormatActionAsToon(latest.Value);
		}

		public string ShowSymbols()
		{
			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.BeginCollection();
			foreach (var symbol in symbolTable.EnumerateGlobalSymbols())
			{
				formatter.BeginCollectionItem();
				formatter.Field("name", symbol.name);
				formatter.Field("staticType", FormatTypeName(symbol.type));
				formatter.Field("runtimeType", FormatTypeName(symbol.value?.GetType() ?? symbol.type));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("symbols");

			formatter.EndDocument();
			return sb.ToString();
		}

		public string ShowParameterPools()
		{
			var shapes = ParametersPool.SnapshotShapes();
			shapes.Sort((a, b) => b.HighWater.CompareTo(a.HighWater)); // busiest first

			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.BeginCollection();
			foreach (var shape in shapes)
			{
				formatter.BeginCollectionItem();
				formatter.Field("shape", shape.Shape);
				formatter.Field("live", shape.Live);
				formatter.Field("idle", shape.Idle);
				formatter.Field("highWater", shape.HighWater);
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("parameterPools");

			formatter.EndDocument();
			return sb.ToString();
		}

		public string ShowSymbol(string name)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);

			Interpreter.VariableSymbol found = null;
			foreach (var symbol in symbolTable.EnumerateGlobalSymbols())
			{
				if (string.Equals(symbol.name, name, StringComparison.OrdinalIgnoreCase))
				{
					found = symbol;
					break;
				}
			}

			if (found == null)
				throw new LanguageException($"Symbol '{name}' not found in actor '{Name}'.");

			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("name", found.name);
			formatter.Field("staticType", FormatTypeName(found.type));
			Type runtimeType = found.value?.GetType() ?? found.type;
			formatter.Field("runtimeType", FormatTypeName(runtimeType));

			if (found.value != null && HasCustomToString(runtimeType))
				formatter.Field("value", found.value.ToString());

			formatter.EndDocument();
			return sb.ToString();
		}

		public string ShowClass(string className)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(className);

			Type found = null;
			foreach (var asm in LibraryAssemblies)
			{
				foreach (var t in asm.GetTypes())
				{
					if (!t.IsPublic) continue;
					if (string.Equals(t.Name, className, StringComparison.OrdinalIgnoreCase))
					{
						found = t;
						break;
					}
				}
				if (found != null) break;
			}

			if (found == null)
				throw new LanguageException($"Class '{className}' is not in any loaded library. Use --libraries at attach time to load the domain assemblies.");

			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("class", FormatTypeName(found));

			formatter.BeginCollection();
			foreach (var ctor in found.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
			{
				if (!IsCallableFromDsl(ctor)) continue;
				formatter.BeginCollectionItem();
				formatter.Field("signature", FormatConstructorSignature(found, ctor));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("constructors");

			// Implemented interfaces (includes transitive ones inherited from the base
			// chain). The DSL observes them via casting + assignability checks; the AI
			// uses them to know which abstractions the class satisfies.
			formatter.BeginCollection();
			foreach (var iface in found.GetInterfaces())
			{
				formatter.BeginCollectionItem();
				formatter.Field("name", FormatTypeName(iface));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("interfaces");

			// Fields: same visibility rule (public + internal + protected-internal).
			// Excludes compiler-generated backing fields of auto-properties.
			formatter.BeginCollection();
			foreach (var field in found.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
			{
				if (!IsCallableFromDsl(field)) continue;
				if (IsCompilerGenerated(field)) continue;
				formatter.BeginCollectionItem();
				formatter.Field("signature", FormatFieldSignature(field));
				formatter.Field("declaredOn", FormatTypeName(field.DeclaringType));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("fields");

			// Properties: include if AT LEAST ONE accessor (get or set) is callable
			// from the DSL. The signature emits only the callable accessors —
			// 'Name : String { get; }' for one with a private setter.
			formatter.BeginCollection();
			foreach (var prop in found.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
			{
				MethodInfo getter = prop.GetGetMethod(nonPublic: true);
				MethodInfo setter = prop.GetSetMethod(nonPublic: true);
				bool getterCallable = getter != null && IsCallableFromDsl(getter);
				bool setterCallable = setter != null && IsCallableFromDsl(setter);
				if (!getterCallable && !setterCallable) continue;
				formatter.BeginCollectionItem();
				formatter.Field("signature", FormatPropertySignature(prop, getterCallable, setterCallable));
				formatter.Field("declaredOn", FormatTypeName(prop.DeclaringType));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("properties");

			// Methods: includes PUBLIC and INTERNAL (Assembly) + protected-internal,
			// aligned with the interpreter's ParserValidation.cs. Excludes private and
			// protected (the DSL is not a subclass of the domain, it does not access those).
			// Inherited ones come in via reflection without DeclaredOnly. The declaredOn field
			// makes explicit where each method comes from — the AI distinguishes inheritance.
			formatter.BeginCollection();
			foreach (var method in found.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
			{
				if (method.IsSpecialName) continue;                       // Drop get_/set_ + operator overloads
				if (method.DeclaringType == typeof(object)) continue;     // Drop ToString/Equals/GetHashCode/GetType from object
				if (!IsCallableFromDsl(method)) continue;
				formatter.BeginCollectionItem();
				formatter.Field("signature", FormatMethodSignature(method));
				formatter.Field("declaredOn", FormatTypeName(method.DeclaringType));
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("methods");

			formatter.EndDocument();
			return sb.ToString();
		}

		// Accessibility aligned with the DSL: public and internal are always callable;
		// protected-internal too (a mix; in practice it behaves as internal
		// because the DSL is hosted in the same assembly as the class). private and pure
		// protected are not — the DSL is neither a subclass nor code inside the class.
		private static bool IsCallableFromDsl(MethodBase m)
		{
			if (m.IsPublic) return true;
			if (m.IsAssembly) return true;             // internal
			if (m.IsFamilyOrAssembly) return true;     // protected internal
			return false;                               // private, protected (Family), private protected
		}

		// Same rule for fields. FieldInfo does not inherit from MethodBase, so it needs
		// its own check, but the flags mean the same thing.
		private static bool IsCallableFromDsl(System.Reflection.FieldInfo f)
		{
			if (f.IsPublic) return true;
			if (f.IsAssembly) return true;
			if (f.IsFamilyOrAssembly) return true;
			return false;
		}

		// Get-only auto-properties generate backing fields with names like
		// '<PropertyName>k__BackingField' marked with [CompilerGenerated]. Filter them
		// out of the 'fields' list — the user's shape only declares properties; the
		// backing fields are a compiler detail.
		private static bool IsCompilerGenerated(System.Reflection.MemberInfo m)
		{
			return m.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false);
		}

		private static string FormatFieldSignature(System.Reflection.FieldInfo f)
		{
			string prefix = f.IsInitOnly ? "readonly " : "";
			return $"{prefix}{f.Name} : {FormatTypeName(f.FieldType)}";
		}

		private static string FormatPropertySignature(System.Reflection.PropertyInfo p, bool getterCallable, bool setterCallable)
		{
			var sb = new StringBuilder();
			sb.Append(p.Name);
			sb.Append(" : ");
			sb.Append(FormatTypeName(p.PropertyType));
			sb.Append(" { ");
			if (getterCallable) sb.Append("get; ");
			if (setterCallable) sb.Append("set; ");
			sb.Append('}');
			return sb.ToString();
		}

		// Human-readable type format. Handles generics: List`1[T] -> "List<T>".
		// Nested ones resolve recursively: Dictionary`2[K, IEnumerable`1[V]] ->
		// "Dictionary<K, IEnumerable<V>>". The CLR "`N" suffix stays invisible.
		private static string FormatTypeName(Type type)
		{
			if (type == null) return "<null>";
			if (!type.IsGenericType) return type.Name;

			string baseName = type.Name;
			int tickIdx = baseName.IndexOf('`');
			if (tickIdx >= 0) baseName = baseName.Substring(0, tickIdx);

			var args = type.GetGenericArguments();
			string[] argNames = new string[args.Length];
			for (int i = 0; i < args.Length; i++) argNames[i] = FormatTypeName(args[i]);
			return $"{baseName}<{string.Join(", ", argNames)}>";
		}

		private static bool HasCustomToString(Type type)
		{
			var m = type.GetMethod("ToString", Type.EmptyTypes);
			return m != null && m.DeclaringType != typeof(object);
		}

		private static string FormatConstructorSignature(Type type, System.Reflection.ConstructorInfo ctor)
		{
			var pars = ctor.GetParameters();
			string[] parStrs = new string[pars.Length];
			for (int i = 0; i < pars.Length; i++) parStrs[i] = FormatTypeName(pars[i].ParameterType);
			return $"{type.Name}({string.Join(", ", parStrs)})";
		}

		private static string FormatMethodSignature(System.Reflection.MethodInfo m)
		{
			var pars = m.GetParameters();
			string[] parStrs = new string[pars.Length];
			for (int i = 0; i < pars.Length; i++) parStrs[i] = FormatTypeName(pars[i].ParameterType);
			return $"{m.Name}({string.Join(", ", parStrs)}) -> {FormatTypeName(m.ReturnType)}";
		}

		private static string FormatEntryAsToon(MaterializationRecord record)
		{
			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("id", record.EntryId);
			formatter.Field("kind", record.Kind.ToString().ToLowerInvariant());
			formatter.Field("at", record.OccurredAt);

			switch (record.Kind)
			{
				case MaterializationRecordKind.Script:
					formatter.Field("script", record.Script);
					break;
				case MaterializationRecordKind.Invocation:
					formatter.Field("actionId", record.ActionId);
					formatter.Field("arguments", record.Arguments);
					break;
				case MaterializationRecordKind.Define:
					formatter.Field("actionId", record.ActionId);
					formatter.Field("define", record.DefineStatementText);
					break;
			}

			formatter.EndDocument();
			return sb.ToString();
		}

		private static string FormatActionAsToon(MaterializationRecord defineRecord)
		{
			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("actionId", defineRecord.ActionId);
			formatter.Field("defineEntryId", defineRecord.EntryId);
			formatter.Field("at", defineRecord.OccurredAt);
			formatter.Field("define", defineRecord.DefineStatementText);

			formatter.EndDocument();
			return sb.ToString();
		}

		// ================================================================
		// IActorIntrospection — Reactions surface (handoff 2026-06-01).
		// Read-only view over the Follower/Reactions machinery: listing,
		// detail, dry-match. Built on the existing accessors:
		// Phase A counters (MatchCount, SeekEntered, SeekMatched), checkpoint
		// vector (DiaryStorage.GetReactionCheckpoint), MatchSnapshot ring.
		// ================================================================

		public string ShowReactions()
		{
			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.BeginCollection();
			foreach (var reaction in reactions)
			{
				formatter.BeginCollectionItem();
				formatter.Field("name", reaction.Name);
				formatter.Field("matchCount", reaction.MatchCount);
				WriteSeeksCollection(formatter, reaction);
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("reactions");

			formatter.EndDocument();
			return sb.ToString();
		}

		public string ShowReaction(string name)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);

			Follower.Reaction found = null;
			foreach (var reaction in reactions)
			{
				if (string.Equals(reaction.Name, name, StringComparison.OrdinalIgnoreCase))
				{
					found = reaction;
					break;
				}
			}

			if (found == null)
				throw new LanguageException($"Reaction '{name}' is not defined in actor '{Name}'.");

			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("name", found.Name);
			formatter.Field("hydration", FormatHydration(found));
			formatter.Field("action", FormatActionTerminator(found));
			formatter.Field("matchCount", found.MatchCount);

			// Seeks with literal onMatch per level — ShowReactions already spits out the
			// counters; here we add the OnMatch text that defines the correlation.
			formatter.BeginCollection();
			int seekLevel = 0;
			foreach (var engine in found.ReactionEnginesOrEmpty)
			{
				formatter.BeginCollectionItem();
				formatter.Field("name", engine.PatternDescription);
				formatter.Field("isFinal", engine.IsFinalSeek);

				// OnMatch patterns — one or more per Seek. Literal pattern text
				// as the developer wrote it, so the AI can copy/paste
				// to iterate on the pattern without re-deducing it.
				formatter.BeginCollection();
				for (int i = 0; i < engine.Patterns.Count; i++)
				{
					formatter.BeginCollectionItem();
					formatter.Field("text", engine.Patterns[i].PatternText);
					formatter.EndCollectionItem();
				}
				formatter.EndCollection("onMatch");

				formatter.Field("entered", engine.SeekEntered);
				formatter.Field("matched", engine.SeekMatched);

				var (detected, confirmed) = GetCheckpointSafe(found.ReactionId, seekLevel);
				formatter.Field("detected", detected);
				formatter.Field("confirmed", confirmed);

				formatter.EndCollectionItem();
				seekLevel++;
			}
			formatter.EndCollection("seeks");

			// LastMatches ring (up to 32). Empty if the reaction never matched or
			// if ResetCounters was called. Bindings are filtered by construction
			// (RecordCompleteMatch excludes Now/User/Ip).
			formatter.BeginCollection();
			foreach (var snapshot in found.LastMatches)
			{
				formatter.BeginCollectionItem();
				formatter.Field("entryId", snapshot.TriggeringEntryId);
				formatter.Field("occurredAt", snapshot.OccurredAt);
				formatter.BeginCollection();
				foreach (var kvp in snapshot.Bindings)
				{
					formatter.BeginCollectionItem();
					formatter.Field("name", kvp.Key);
					formatter.Field("value", kvp.Value);
					formatter.EndCollectionItem();
				}
				formatter.EndCollection("bindings");
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("lastMatches");

			formatter.EndDocument();
			return sb.ToString();
		}

		// The Actions this actor has journaled, as the matcher sees them: the canonical body
		// and the parameter declarations of each. An Action exists here once its verb was
		// first performed, so a verb never performed yet is absent. An upgrade is left out:
		// it builds the actor's memory, it is not a verb anyone performs again.
		internal IReadOnlyList<CommandCacheEntry> JournaledActions()
		{
			return actionCommands.Entries().Where(entry => !entry.Script.TrimStart().StartsWith("upgrade", StringComparison.Ordinal)).ToList();
		}

		// Decides whether the Seek recognises a verb body, and which parameter each of its
		// $-captures reads (see Follower.VerbRecognition). The body is resolved against the
		// types of the actor's memory, so a verb that touches a slot the actor does not hold
		// cannot be recognised. Diagnostic only: it does not run the body and does not touch
		// the Reaction the Seek belongs to.
		internal Follower.VerbRecognition RecognizeVerb(Follower.ReactionEngine seek, string body, string parameterDeclarations)
		{
			ArgumentNullException.ThrowIfNull(seek);
			ArgumentException.ThrowIfNullOrWhiteSpace(body);
			ArgumentNullException.ThrowIfNull(parameterDeclarations);

			Parameters probe = parameterDeclarations.Length == 0 ? new Parameters() : new Parameters(parameterDeclarations);
			Dictionary<object, string> probeNames = Follower.VerbRecognition.FillProbe(probe);

			try
			{
				Program program = ResolveDetached(body, probe, out SymbolTable table);

				HashSet<string> declared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
				foreach (Parameter parameter in probe) declared.Add(parameter.Name);
				table.CurrentActionParameterNames = declared;
				table.CurrentActionArguments = probe;

				Parameters captured = new Parameters();
				for (int i = 0; i < seek.Patterns.Count; i++)
				{
					if (!seek.Patterns[i].Match(body, DateTime.Now, captured, table, cachedProgram: program)) return Follower.VerbRecognition.NotAdmitted;
				}

				List<Follower.CaptureBinding> bindings = new List<Follower.CaptureBinding>();
				foreach (Parameter capture in captured)
				{
					if (Parameters.IsSystemNow(capture)) continue;
					object value = capture.GetValue();
					string parameter = value != null && probeNames.TryGetValue(value, out string name) ? name : null;
					bindings.Add(new Follower.CaptureBinding("$" + capture.Name, parameter, parameter == null ? value : null));
				}
				return new Follower.VerbRecognition(true, bindings, null);
			}
			catch (LanguageException e)
			{
				return Follower.VerbRecognition.Refused(e.Message);
			}
		}

		// The text the journal would hold for a verb body, so a declared verb can be told
		// apart from, or paired with, an Action already journaled. Null when the body does
		// not resolve against the actor's memory.
		internal string CanonicalBody(string body, string parameterDeclarations)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(body);
			ArgumentNullException.ThrowIfNull(parameterDeclarations);

			Parameters shape = parameterDeclarations.Length == 0 ? new Parameters() : new Parameters(parameterDeclarations);
			try
			{
				return ResolveDetached(body, shape, out _).ConvertToString(this.DatabaseType);
			}
			catch (LanguageException)
			{
				return null;
			}
		}

		// Parses and resolves a body in a symbol table of its own, seeded with the types of
		// the slots of the actor's memory the body references, so the actor's own table is
		// never written.
		private Program ResolveDetached(string body, Parameters parameters, out SymbolTable table)
		{
			IReadOnlyDictionary<string, Type> memoryTypes;
			rwLock.EnterWriteLock();
			try
			{
				memoryTypes = FreezeGlobalSignature(body, parameters);
			}
			finally
			{
				rwLock.ExitWriteLock();
			}

			table = new SymbolTable();
			// No signature at all when the body references no typed slot of the memory (a
			// slot the actor has not created yet included): the body resolves on its own.
			if (memoryTypes != null)
			{
				foreach (KeyValuePair<string, Type> slot in memoryTypes)
				{
					if (slot.Value != null) table.SetVariable(slot.Key, null, slot.Value);
				}
			}

			ConcurrentParsersPool parsers = new ConcurrentParsersPool(Libraries, table, 1);
			Parser parser = parsers.Rent();
			Program program;
			try
			{
				parser.SetSource(body);
				program = parser.Parse(isQuery: false, isCheck: false);
			}
			finally
			{
				parsers.Return(parser);
			}
			program.LoadArguments(parameters);
			program.SolveReferences(parameters, withStaticValidation: true);
			return program;
		}

		public string FindPattern(string patternDsl)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(patternDsl);
			if (dairy == null)
				throw new LanguageException($"Actor '{Name}' has no EventSourcingStorage configured; nothing to match against.");
			// reactions.DiaryStorage is a property that throws if not set —
			// we wire it just in case (the normal EventSourcingStorage path already
			// does, but ConfigureStorageForIntrospection does not). Idempotent: if it was
			// already set, SetDairyStorage overwrites it with the same storage
			// (the same Diary.Storage the normal path builds).
			reactions.SetDairyStorage(dairy.Storage);

			// Temporary Reaction: it is NOT added to the Reactions registry (it is built
			// directly via the internal constructor) and it runs as a dry match, so it
			// leaves nothing in the DiaryStorage either: no ReactionRegistry row and no
			// checkpoint. FindPattern is a query, not a persistent reaction; a query
			// that persisted a checkpoint would resume AFTER its last match on the next
			// invocation and break "same pattern + same journal -> same result".
			// Persistent backends also reject a checkpoint reset (positive entryId,
			// monotonic cursor), so not persisting is the only backend-agnostic way to
			// keep that property. Deterministic internal name (hash of the pattern) so
			// two concurrent queries of the same pattern are recognizably the same.
			string ephemeralName = "__find_pattern_" + StableHash(patternDsl);
			var ephemeral = new Follower.Reaction(reactions, ephemeralName, Follower.ReactionMode.Job, Follower.ReactionActivation.Company).AsDryMatch();
			ephemeral.WithSharedHydration().Seek("FindMatch").OnMatch(patternDsl);
			// No Action plane — ExecuteAction treats ReactionActionType.None as a
			// no-op (explicit case in the switch), but MatchTree still calls
			// RecordCompleteMatch before invoking the action, so the
			// LastMatches ring fills as-is.
			ephemeral.Execute();

			var sb = new StringBuilder();
			var formatter = new ToonFormatter();
			formatter.BeginDocument(sb);

			formatter.Field("pattern", patternDsl);
			formatter.Field("matchesFound", (long)ephemeral.LastMatches.Count);

			formatter.BeginCollection();
			foreach (var snapshot in ephemeral.LastMatches)
			{
				formatter.BeginCollectionItem();
				formatter.Field("entryId", snapshot.TriggeringEntryId);
				formatter.Field("occurredAt", snapshot.OccurredAt);
				formatter.BeginCollection();
				foreach (var kvp in snapshot.Bindings)
				{
					formatter.BeginCollectionItem();
					formatter.Field("name", kvp.Key);
					formatter.Field("value", kvp.Value);
					formatter.EndCollectionItem();
				}
				formatter.EndCollection("bindings");
				formatter.EndCollectionItem();
			}
			formatter.EndCollection("matches");

			formatter.EndDocument();
			return sb.ToString();
		}

		// Helper shared between ShowReactions and ShowReaction: emits the seeks
		// collection with name + entered + matched + detected + confirmed per level.
		// ShowReaction overrides this with a more detailed version (includes
		// onMatch and isFinal); ShowReactions uses this compact shape.
		private void WriteSeeksCollection(ToonFormatter formatter, Follower.Reaction reaction)
		{
			formatter.BeginCollection();
			int level = 0;
			foreach (var engine in reaction.ReactionEnginesOrEmpty)
			{
				formatter.BeginCollectionItem();
				formatter.Field("name", engine.PatternDescription);
				formatter.Field("entered", engine.SeekEntered);
				formatter.Field("matched", engine.SeekMatched);
				var (detected, confirmed) = GetCheckpointSafe(reaction.ReactionId, level);
				formatter.Field("detected", detected);
				formatter.Field("confirmed", confirmed);
				formatter.EndCollectionItem();
				level++;
			}
			formatter.EndCollection("seeks");
		}

		// Reaction never executed -> reactionId == long.MinValue -> there is no checkpoint
		// row. GetReactionCheckpoint rejects ids <= 0, so we short-circuit here
		// and return (0, 0) — semantics equivalent to the "empty checkpoint" the
		// storage would return if it knew about the id.
		//
		// Storage choice: the Reaction uses the storage configured in
		// reactions.SetDairyStorage(...) — which may diverge from actor.Handler.dairy
		// in tests that inject an independent storage. We prefer to query
		// reactions.DiaryStorage if wired; fallback to dairy.Storage when
		// only the EventSourcingStorage(...) path ran (which ties both to the same
		// Diary). If neither is available we return zeros.
		private (long detected, long confirmed) GetCheckpointSafe(long reactionId, int seekLevel)
		{
			if (reactionId <= 0) return (0L, 0L);
			DB.DiaryStorage storage = null;
			try { storage = reactions.DiaryStorage; }
			catch (LanguageException) { storage = null; } // DiaryStorage getter throws if unset
			if (storage == null && dairy != null) storage = dairy.Storage;
			if (storage == null) return (0L, 0L);
			return storage.GetReactionCheckpoint(reactionId, seekLevel);
		}

		// hydration: compact single-line format — the mode + optionally
		// the untilSeek in parentheses. Without untilSeek it is just "Shared" /
		// "Independent"; it helps the AI recognize the BFS/DFS strategy at a
		// glance without having to decode two separate fields.
		private static string FormatHydration(Follower.Reaction reaction)
		{
			string mode = reaction.HydrationMode == Follower.HydrationMode.Shared ? "Shared" : "Independent";
			if (string.IsNullOrWhiteSpace(reaction.HydrationUntilSeek)) return mode;
			return $"{mode}(untilSeek: '{reaction.HydrationUntilSeek}')";
		}

		// action terminator: plane + verb. Metadata.Materialize adds the destination
		// in quotes so the AI sees the target without requesting another show. None is
		// legal at runtime (explicit case in ExecuteAction) — we
		// report it as-is for half-built or observation-only
		// reactions.
		private static string FormatActionTerminator(Follower.Reaction reaction)
		{
			switch (reaction.ActionType)
			{
				case Follower.ReactionActionType.Program:
					return "Program.Emit";
				case Follower.ReactionActionType.Causation:
					return "Causation.Continue";
				case Follower.ReactionActionType.Metadata:
					if (reaction.MetadataKind == Follower.MetadataKind.Elide) return "Metadata.Elide";
					if (reaction.MetadataKind == Follower.MetadataKind.Materialize)
					{
						return string.IsNullOrWhiteSpace(reaction.MaterializeDestination)
							? "Metadata.Materialize"
							: $"Metadata.Materialize '{reaction.MaterializeDestination}'";
					}
					return "Metadata";
				case Follower.ReactionActionType.Outbox:
					return string.IsNullOrWhiteSpace(reaction.OutboxDestination)
						? "Outbox.Emit"
						: $"Outbox.Emit '{reaction.OutboxDestination}'";
				default:
					return "None";
			}
		}

		// Stable hash of the DSL pattern to name FindPattern's ephemeral reaction.
		// The purpose is NOT security but determinism: the SAME pattern must collapse
		// to the SAME reactionId in the DiaryStorage registry, so re-invocations do not
		// inflate the registry. SHA-256 truncated to 8 hex bytes (16 chars) — collisions
		// are astronomically improbable for the range of patterns an actor sees.
		private static string StableHash(string text)
		{
			using var sha = System.Security.Cryptography.SHA256.Create();
			byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
			var sb = new StringBuilder(16);
			for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
			return sb.ToString();
		}

		internal class ConcurrentParametersPool
		{
			private readonly ConcurrentStack<Parameters> _objects = new ConcurrentStack<Parameters>();
			private readonly int _maxPoolSize;
			private int _count = 0;

			// Pooling BY SHAPE (shape-keyed). Each shape key (the script of the
			// cached V2 operation) has its own stack. The parameter shape is
			// invariant per Query/Command (same script => same type/order/count),
			// so the rented instance keeps its slots (Parameter + VariableSymbol)
			// and the caller's configure only overwrites values via SetParameter, without
			// re-assigning. Unlike the keyless pool, it is NOT purged on Rent.
			//
			// Sizing policy (signed): FREE growth up to the signature's
			// concurrency peak (no cap). The high-water = the real peak of
			// simultaneous concurrency of that signature. Capping blindly would turn the
			// single warm-up into recurring churn under peak, right on the hot path (the
			// reads scale N*K without a writeLock).
			private readonly ConcurrentDictionary<string, ShapePool> _byShape
				= new ConcurrentDictionary<string, ShapePool>(StringComparer.Ordinal);

			// Per-shape state. Idle = reusable idle instances. Live = how many
			// are rented (out) now. PeakLiveSinceTrim = peak of Live in the current
			// decay window (reset on each Trim). HighWaterEver = historical peak of Live
			// (observability: concurrency peak the signature experienced).
			private sealed class ShapePool
			{
				internal readonly ConcurrentStack<Parameters> Idle = new ConcurrentStack<Parameters>();
				internal int Live;
				internal int PeakLiveSinceTrim;
				internal int HighWaterEver;
			}

			private static void UpdateMax(ref int location, int value)
			{
				int current;
				while (value > (current = Volatile.Read(ref location)))
				{
					if (Interlocked.CompareExchange(ref location, value, current) == current) break;
				}
			}

			internal ConcurrentParametersPool(int maxPoolSize = 200)
			{
				if (maxPoolSize <= 0) throw new LanguageException($"{nameof(ConcurrentParametersPool)} maxPoolSize {maxPoolSize} must be greater than 0.");
				_maxPoolSize = maxPoolSize;
				// Decay (policy #2) self-driven by memory pressure: each Gen2 GC
				// invokes Trim(). Weak reference => it does not prevent the pool from being collected
				// together with its ActorHandler.
				Gen2GcCallback.Register(static state => { ((ConcurrentParametersPool)state).Trim(); return true; }, this);
			}

			// Single-ownership tracking: the instances currently handed out (by reference). Guards
			// the pool against double-hand-out (Rent) and double-return (Return) — see below.
			private readonly ConcurrentDictionary<Parameters, byte> _checkedOut =
				new ConcurrentDictionary<Parameters, byte>(ReferenceEqualityComparer.Instance);

			internal Parameters Rent()
			{
				// Single-ownership invariant: NEVER hand out an instance that is already checked out.
				// A double-return can place a duplicate on the free stack; without this guard a later
				// Rent would give the same bag to two owners at once, and one owner's
				// PurgeUserParameters/Return would wipe the other's live captures. Skip any
				// already-checked-out duplicate and take the next.
				while (_objects.TryPop(out var item))
				{
					Interlocked.Decrement(ref _count);
					if (_checkedOut.TryAdd(item, 1))
					{
						item.PurgeUserParameters();
						return item;
					}
					// Already checked out: a duplicate reached the free stack via a double-return. Do
					// not hand it to a second owner — drop it and take the next.
				}
				// Playbill final refactor: the pool no longer pre-seeds Now.
				// V1 (PerformCmd(string,string,string), PerformCmdAsync(string,string,string))
				// injects Now via the indexer in its entry path before descending to the
				// internal machinery. V2 fluent (.WithParameters(...)) declares Now explicitly.
				var fresh = new Parameters();
				_checkedOut.TryAdd(fresh, 1);
				return fresh;
			}

			internal void Return(Parameters item)
			{
				ArgumentNullException.ThrowIfNull(item);
				// Single-ownership invariant: only push an instance the pool actually handed out and
				// that has not already been returned. A Return of a not-currently-checked-out instance
				// is a double-return (same bag returned twice) or a foreign return; pushing it would
				// plant a duplicate on the free stack. Drop it without pushing.
				if (!_checkedOut.TryRemove(item, out _))
				{
					return;
				}
				item.Clear();
				if (Volatile.Read(ref _count) < _maxPoolSize)
				{
					_objects.Push(item);
					Interlocked.Increment(ref _count);
				}
			}

			internal Parameters Rent(string shapeKey)
			{
				ArgumentNullException.ThrowIfNull(shapeKey);
				var sp = _byShape.GetOrAdd(shapeKey, static _ => new ShapePool());
				int live = Interlocked.Increment(ref sp.Live);
				UpdateMax(ref sp.PeakLiveSinceTrim, live);
				UpdateMax(ref sp.HighWaterEver, live);
				if (sp.Idle.TryPop(out var item))
				{
					// Slot reuse: NOT purged. The caller's configure overwrites
					// the values on the already-formed Parameter/VariableSymbol.
					// The key is the operation text, not the parameter list: callers
					// of one text may bind different lists. Every slot starts the
					// rent unbound, and the renter's EndBinding drops the slots its
					// caller did not bind (see Parameters.BeginBinding).
					item.BeginBinding();
					return item;
				}
				// First Rent of this shape (or empty stack due to concurrency): a new
				// empty instance; configure shapes it and Return files it under the key.
				return new Parameters();
			}

			internal void Return(string shapeKey, Parameters item)
			{
				ArgumentNullException.ThrowIfNull(shapeKey);
				ArgumentNullException.ThrowIfNull(item);
				item.Clear();
				var sp = _byShape.GetOrAdd(shapeKey, static _ => new ShapePool());
				Interlocked.Decrement(ref sp.Live);
				sp.Idle.Push(item); // free growth: no cap per shape (policy #1)
			}

			// Decay (policy #2): one trim step over all shapes. Keeps
			// idle up to covering the concurrency peak of the previous window
			// (keep = previousPeak - live); discards the surplus of a past burst. After
			// ~2 windows without load, idle decays to 0 and the shape is removed from the pool (eviction
			// gate: pool->0 => out of the dictionary). The real TRIGGER of the
			// OPERATION eviction (recency of the Query/Command cache, longer
			// horizon) is a separate piece living in that cache; here only the pool removes its
			// own entry when it reaches 0. No wall clock: it is invoked from a
			// maintenance tick (e.g. Gen2 GC callback) or explicitly.
			internal void Trim()
			{
				foreach (var kv in _byShape)
				{
					var sp = kv.Value;
					int live = Volatile.Read(ref sp.Live);
					int peak = Interlocked.Exchange(ref sp.PeakLiveSinceTrim, live);
					int keep = peak - live;
					if (keep < 0) keep = 0;
					while (sp.Idle.Count > keep && sp.Idle.TryPop(out _)) { }
					// Gate: fully cold shape (none out, no idle) => leaves the pool.
					if (Volatile.Read(ref sp.Live) == 0 && sp.Idle.IsEmpty)
					{
						_byShape.TryRemove(new KeyValuePair<string, ShapePool>(kv.Key, sp));
					}
				}
			}

			// Observability (signed design): instances currently idle for a
			// shape. It also lets tests verify per-shape reuse.
			internal int IdleCount(string shapeKey)
			{
				ArgumentNullException.ThrowIfNull(shapeKey);
				return _byShape.TryGetValue(shapeKey, out var sp) ? sp.Idle.Count : 0;
			}

			// Observability: historical concurrency peak of the signature. It is NOT a memory
			// bound; it is the signal that points to tuning the business logic when
			// an endpoint accumulates unbounded concurrency.
			internal int HighWaterMark(string shapeKey)
			{
				ArgumentNullException.ThrowIfNull(shapeKey);
				return _byShape.TryGetValue(shapeKey, out var sp) ? Volatile.Read(ref sp.HighWaterEver) : 0;
			}

			// Observability: number of distinct shapes with a live pool right now.
			internal int ShapeCount => _byShape.Count;

			// Snapshot of all live shapes with their counters, for the introspection
			// surface. HighWater (historical concurrency peak) is the diagnostic
			// signal that points to tuning the business logic.
			internal List<(string Shape, int Live, int Idle, int HighWater)> SnapshotShapes()
			{
				var list = new List<(string, int, int, int)>(_byShape.Count);
				foreach (var kv in _byShape)
				{
					var sp = kv.Value;
					list.Add((kv.Key, Volatile.Read(ref sp.Live), sp.Idle.Count, Volatile.Read(ref sp.HighWaterEver)));
				}
				return list;
			}
		}

		internal class ConcurrentParsersPool
		{
			private readonly ConcurrentStack<Parser> _objects = new ConcurrentStack<Parser>();
			private readonly int _maxPoolSize;
			private int _count = 0;
			private readonly DomainLibraries _libraries;
		private readonly SymbolTable _symbolTable;

		internal ConcurrentParsersPool(DomainLibraries libraries, SymbolTable symbolTable, int maxPoolSize = 200)
			{
				if (maxPoolSize <= 0) throw new LanguageException($"{nameof(ConcurrentParsersPool)} maxPoolSize {maxPoolSize} must be greater than 0.");
				_libraries = libraries ?? throw new ArgumentNullException(nameof(libraries));
				_symbolTable = symbolTable ?? throw new ArgumentNullException(nameof(symbolTable));
				_maxPoolSize = maxPoolSize;
			}

			internal Parser Rent()
			{
				if (_objects.TryPop(out var item))
				{
					Interlocked.Decrement(ref _count);
					return item;
				}
				return new Parser(_libraries, _symbolTable);
			}

			internal void Return(Parser item)
			{
				ArgumentNullException.ThrowIfNull(item);
				if (Volatile.Read(ref _count) < _maxPoolSize)
				{
					_objects.Push(item);
					Interlocked.Increment(ref _count);
				}
			}
		}

	}
}
