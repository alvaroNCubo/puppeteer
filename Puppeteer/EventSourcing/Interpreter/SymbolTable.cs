using Puppeteer.Tell;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Puppeteer.EventSourcing.Interpreter
{
	internal class SymbolTable
	{
		private readonly IDictionary<string, VariableSymbol> variablesByName = new Dictionary<string, VariableSymbol>(StringComparer.OrdinalIgnoreCase);

		// Map name -> signature (canonical source) of upgrades applied to the actor.
		// Sibling of the symbols dict, NOT merged: symbols are domain state,
		// appliedUpgrades is metadata of the actor's lifecycle.
		private readonly Dictionary<string, string> appliedUpgrades = new Dictionary<string, string>(StringComparer.Ordinal);

		// Two-table dedup for tells, optimised for the high-frequency case (tells run
		// far more often than upgrade('label'), so discrimination has to be fast and
		// alloc-free where possible).
		//
		//   - When the developer supplies `id 'X'` explicitly, the X string is kept
		//     verbatim — no fabricated label, no extra allocation, hash via Ordinal.
		//   - When the developer omits the id, Plan 5 computes a deterministic long
		//     (FNV-1a 64-bit over target | targetIdValue | commandName | argValues)
		//     and indexes by that long. No string is allocated on the lookup path.
		//
		// upgrade('label') is left untouched — labels are few per actor and
		// signature validation is part of its contract, so the existing
		// HashSet<string>-shaped appliedUpgrades dict still fits there.
		private readonly HashSet<long> appliedImplicitTellHashes = new HashSet<long>();
		private readonly HashSet<string> appliedExplicitTellIds = new HashSet<string>(StringComparer.Ordinal);

		// The utterances the act in progress has made, so an act that fails can take them
		// back (RetractActUtterances). A failed act stays in the journal and its partial
		// mutations stay in memory, but it says nothing: a tell asserts a fact the speaker
		// lived, and the speaker records this act as failed. Live and replay go through
		// the same ActorHandler.Perform, so both retract the same utterances.
		private readonly List<(string EnvelopeId, bool IsImplicit, long Hash)> actUtterances = new List<(string, bool, long)>();

		// Transient (per observed event): the declared parameter NAMES of the ActorV2
		// Action a Reaction is currently matching, taken from the cached Action's
		// AUTHORITATIVE signature. Set by the Reaction before matching an ActionEvent and
		// read by DotAccess.GetArgumentValues to classify a $-capture placeholder: a name in
		// this set is a DECLARED PARAMETER (a legitimate capturable position whose value is
		// merely transiently unresolved → graceful no-match), whereas a name NOT in it is a
		// genuine global/local VARIABLE (an authoring error → hard PatternCaptureException).
		// The re-parsed matching program's own Parameters is NOT authoritative in the
		// resolution-failure path (it re-parses signature-less), which is why the name set
		// must come from the cache via this channel. A Reaction processes events
		// sequentially, so a plain field (not thread-local) is safe.
		internal HashSet<string> CurrentActionParameterNames { get; set; }

		// Transient (per observed event): the invocation's argument VALUES for the ActorV2
		// Action a Reaction is currently matching. Set by the Reaction before matching an
		// ActionEvent and read by DotAccess.GetArgumentValues so an observed @parameter's
		// value comes from the INVOCATION (the journaled Arguments) rather than from
		// executing a bound Id on the program. Decoupling the value read from the program's
		// per-instance parameter binding is what lets the resolved Action program be shared
		// read-only (no clone, no re-parse) — see notes/reactions-resolution-reuse.md. Null
		// for non-Action events (then value reads fall back to the interpreted path).
		internal Parameters CurrentActionArguments { get; set; }

		// Map from envelope.Id (the string the transport delivers in tell + ack) to
		// the journal entry id where the originating tell sentence was persisted.
		// Plan 6 of the Tell primitive roadmap uses it to find the tell entry when
		// the matching ack arrives, so the framework can MarkAsSkip the tell+ack
		// pair (when both entries are single-tell / single-ack respectively).
		// Survives across actor restarts via journal replay reconstructing the map.
		private readonly Dictionary<string, long> tellEnvelopeIdToEntryId = new Dictionary<string, long>(StringComparer.Ordinal);

		// Subset of tell entry ids that the framework has determined are
		// "single-tell entries" — the script that produced them contains exactly
		// one TellStatement (and nothing else). Only these are eligible for
		// pair-elision at ack time, because MarkEventsAsElided operates at entry
		// granularity. Multi-statement entries (e.g. an upgrade plus a tell on
		// the same PerformCmd) are NOT eligible — eliding them would discard the
		// non-tell siblings as collateral damage.
		private readonly HashSet<long> singleTellEntryIds = new HashSet<long>();

		// Set of envelope ids that have already received an ack from the receiver.
		// Plan 6 of the Tell primitive roadmap uses it to reject duplicate acks
		// (the same envelope.Id arriving a second time is a transport bug or a
		// retry that should not produce a second journal entry). Strings are kept
		// verbatim — the envelope.Id either is the developer's explicit `id 'X'`
		// or is the 16-char hex of the implicit hash; both are reused as-is.
		// During replay DeliveredStatement.Execute repopulates this set.
		private readonly HashSet<string> ackedTellEnvelopeIds = new HashSet<string>(StringComparer.Ordinal);

		// Plan 10 of the Tell primitive roadmap: terminal NON-delivery verdicts —
		// the failure-side mirror of ackedTellEnvelopeIds. An envelope id lands
		// here when the transport testifies a Failed fate (by declaration or by
		// citation) or when a `tell ... unacknowledged by` sentence replays from the
		// journal. Acked and unacknowledged are both TERMINAL fates: a tell in
		// neither set is still PENDING, and the pending set is exactly what the
		// post-rehydration recovery pass cites the transport about. During replay
		// UndeliveredStatement.Execute repopulates this set.
		private readonly HashSet<string> undeliveredTellEnvelopeIds = new HashSet<string>(StringComparer.Ordinal);

		// Plan 10 of the Tell primitive roadmap: minimal facts about each issued
		// tell, captured during journal replay so the post-rehydration recovery
		// pass can resolve a pending tell's fate with the transport even though the
		// original in-memory TellEnvelope was lost to the crash window (committed
		// to the journal, never dispatched). Populated by TellStatement.Execute on
		// the RecoveringState branch only — the live path still holds the envelope
		// in pendingTells, so it needs no recovery record. Keyed by envelope id.
		private readonly Dictionary<string, TellRecoveryInfo> tellRecoveryByEnvelopeId = new Dictionary<string, TellRecoveryInfo>(StringComparer.Ordinal);

		// Red-black takeover re-delivery: the FULL envelope of a tell reconstructed on
		// the replay branch, retained so the node that takes over the shared journal can
		// re-issue a still-pending tell at UnlockAndRunAlive (the outgoing node may have
		// powered off before its transport flushed the send buffer). Distinct from
		// tellRecoveryByEnvelopeId, which keeps only the logical verdict facts: re-issuing
		// needs the whole envelope (message, ordered values, addressee, check). Populated
		// on the RecoveringState branch only; snapshotted by ActorHandler.ReissuePendingTells
		// at takeover. The lock guards the dictionary against the background catch-up loop
		// (which may still be replaying) racing the takeover collect on the host thread.
		private readonly Dictionary<string, TellEnvelope> reissueEnvelopeByEnvelopeId = new Dictionary<string, TellEnvelope>(StringComparer.Ordinal);
		private readonly object tellReissueLock = new object();

		// Buffer of TellEnvelope produced during program.Execute(). The handler drains
		// it post-journal-write, outside the actor's write lock, so transport latency
		// does not block subsequent commands. Plan 5 introduces the buffer; Plan 6
		// will drain ack envelopes through the transport's RegisterAckHandler.
		private readonly ConcurrentQueue<TellEnvelope> pendingTells = new ConcurrentQueue<TellEnvelope>();

		// Attention mechanism (`remember`) — the arming side. Buffer of Appointments
		// produced during program.Execute() on the LIVE path; the handler drains it
		// post-journal-write, outside the write lock, enters each row in the attention
		// agenda and hands the clock its first wake. Mirrors pendingTells exactly:
		// the sentence is durable before the clock is asked anything.
		private readonly ConcurrentQueue<Puppeteer.Attention.Appointment> pendingArmings = new ConcurrentQueue<Puppeteer.Attention.Appointment>();

		// Attention mechanism — the replay side. Populated only while RecoveringState:
		// an arming act being re-applied registers its Appointment here (never a real
		// wake); each replayed activation notes its attempt number; a replayed
		// `remember settled` marks its commitment closed. After replay the handler
		// reconciles the three (ActorHandler.RearmPendingAppointments) and re-arms the
		// clock for whatever is still owed — the pending set rebuilt from the journal
		// alone, which is why the in-memory agenda needs no persistence.
		private readonly Dictionary<long, Puppeteer.Attention.Appointment> recoveredArmings = new Dictionary<long, Puppeteer.Attention.Appointment>();
		private readonly Dictionary<long, int> replayedAttemptByAppointment = new Dictionary<long, int>();
		private readonly HashSet<long> settledAppointmentIds = new HashSet<long>();

		// Transient gate the handler raises around the PerformCmd that journals the
		// framework's `remember settled` sentence, so RememberSettledStatement.Execute
		// can tell the mechanism's own emission from a script that tries to forge it.
		internal bool AttentionSettlingInProgress => attentionSettlingOwner == this;

		internal SymbolTable EnterAttentionSettling()
		{
			SymbolTable previous = attentionSettlingOwner;
			attentionSettlingOwner = this;
			return previous;
		}

		internal static void ExitAttentionSettling(SymbolTable previous)
		{
			attentionSettlingOwner = previous;
		}

		// Raised by the wake handler around the PerformCmd of an activation, so the
		// handler can note the entry the activation was journaled at as a member of its
		// commitment. Replay needs no gate: RecoveringState already says it.
		internal bool AttentionActivationInProgress => attentionActivationOwner == this;

		internal SymbolTable EnterAttentionActivation()
		{
			SymbolTable previous = attentionActivationOwner;
			attentionActivationOwner = this;
			return previous;
		}

		internal static void ExitAttentionActivation(SymbolTable previous)
		{
			attentionActivationOwner = previous;
		}

		// The gates for the framework's own sentences (`remember settled`, `delivered`,
		// `undelivered`) belong to the THREAD that raised them, not to the actor. The
		// handlers that raise them run outside the write lock and are reached from any
		// thread a transport or a clock calls back on, so two of them overlap: with an
		// actor-wide flag, the one that finished first lowered the gate while the other was
		// still waiting for the write lock, and the engine then refused its own sentence as
		// a forgery. Overlap is the normal case as soon as acks arrive through more than one
		// delivery path at once. A thread-scoped owner also keeps a script that another
		// thread runs meanwhile from passing under a gate it did not raise. Each Enter
		// returns the owner it displaced and Exit restores it, so a gate raised inside
		// another on the same thread -- for this actor or another one -- unwinds in order.
		[ThreadStatic] private static SymbolTable attentionSettlingOwner;
		[ThreadStatic] private static SymbolTable attentionActivationOwner;
		[ThreadStatic] private static SymbolTable deliveredIngestionOwner;
		[ThreadStatic] private static SymbolTable undeliveredIngestionOwner;

		internal bool InEvalMode = false;

		// Raised for the duration of a query, an emit or a check. While it is up, a write to
		// an existing global that goes through SetVariable/SetVariableCached is refused, in
		// every build. It is a backstop, not the boundary: an assignment to a global already
		// resolved by reference resolution writes that global's VariableSymbol directly (in
		// both execution modes) and never reaches this guard, so the boundary is drawn
		// before execution — by Parser.Parse for a check, by reference resolution for a
		// query and, for a global that appears between the two, for a check as well.
		private bool _readOnlyMode = false;

		internal void SetReadOnlyMode(bool readOnly)
		{
			_readOnlyMode = readOnly;
		}

		internal SymbolTable()
		{
		}

		private bool recoveringState = false;

		// The engine's replay signal — true while already-journaled entries are being
		// re-applied (rehydration, catch-up, replicated entries). The DOMAIN reads the
		// same fact through the ItIsThePresent global the DSL exposes, derived HERE,
		// from the flag's single write point, so no replay path can ever raise the
		// engine's signal without the domain's: with the flags split, a re-applied
		// entry ran its present-gated side effects as a live act.
		internal bool RecoveringState
		{
			get { return recoveringState; }
			set
			{
				recoveringState = value;
				SignalReplayWindowToDomain(value);
			}
		}

		private void SignalReplayWindowToDomain(bool replaying)
		{
			// A Reaction-owned table has no ActorHandler; the flag exists on the
			// ActorV1 plane only (ActorV2 does not expose the global).
			if (ActorHandler == null) return;
			if (!(ActorHandler.Actor is ActorV1)) return;

			SetVariable("ItIsThePresent", !replaying, typeof(bool));
		}

		// Transient check that TellStatement.Execute bakes into the TellEnvelope.Check
		// of the tells emitted during the body of a Causation.Continue(check:, ...).
		// ActorHandler.CausationTellCheck sets/clears it around that PerformCmd.
		// It is not evaluated here; it travels to the receiver to run as CheckThenCommand.
		internal string CurrentCausationCheck { get; set; }

		// Transient causal provenance of the Reaction whose Causation body is running:
		// the identifier of the journal entry that triggered the Reaction, and the
		// Reaction's name. TellStatement.Execute stamps them onto the TellEnvelope so a
		// tell carries an EXPLICIT back-reference to the act that caused it (the causal
		// edge that today is only inferable from journal order + which Reaction fired).
		// This is the durable causal identity of the utterance — the anchor of
		// tell-native observability. ActorHandler.CausationTell* set/clear these around
		// the body's PerformCmd, mirroring CurrentCausationCheck.
		internal string CurrentCausationCausalEventId { get; set; }
		internal string CurrentCausationReactionName { get; set; }

		internal IEnumerable<string> Symbols
		{
			get
			{
				return variablesByName.Keys;
			}
		}

		// Enumerator of the actor's real globals — used by IActorIntrospection
		// to emit 'show symbols' / 'show symbol <name>'. Does NOT include cacheVariables
		// (transient to the in-progress execution) nor block locals (which never
		// reach the table by construction of the parser/interpreter).
		internal IEnumerable<VariableSymbol> EnumerateGlobalSymbols()
		{
			return variablesByName.Values;
		}

		internal object Value(string variableName)
		{
			return ValueGetter(variableName)();
		}

		// Rehydration resolves an entry in the resolver stage AHEAD of the execution stage, and
		// resolving an interpreted Script declares its top-level globals in this table. A binding
		// made while the execution stage applies an EARLIER entry (the lazy build of a compiled
		// Action, an Eval) must not see them: when that entry ran live, they did not exist yet, so
		// a name the body declared as a local would turn into an untyped global. A symbol declared
		// ahead remembers the entry whose resolution declared it, and stays hidden from bindings
		// made at an earlier replay horizon. Outside rehydration neither scope is set and every
		// symbol is visible, as before.
		private static readonly AsyncLocal<long> declaringEntryAhead = new AsyncLocal<long>();
		private static readonly AsyncLocal<long> replayHorizon = new AsyncLocal<long>();

		internal static IDisposable DeclaringAheadOfExecution(long entryId)
		{
			if (entryId <= 0) throw new ArgumentOutOfRangeException(nameof(entryId));
			return new AmbientEntry(declaringEntryAhead, entryId);
		}

		internal static IDisposable AtReplayHorizon(long entryId)
		{
			if (entryId <= 0) throw new ArgumentOutOfRangeException(nameof(entryId));
			return new AmbientEntry(replayHorizon, entryId);
		}

		private static bool IsAheadOfTheHorizon(VariableSymbol symbol)
		{
			long horizon = replayHorizon.Value;
			return horizon > 0 && symbol.declaredAheadAtEntry > horizon;
		}

		private sealed class AmbientEntry : IDisposable
		{
			private readonly AsyncLocal<long> ambient;
			private readonly long previous;
			private bool disposed;

			internal AmbientEntry(AsyncLocal<long> ambient, long entryId)
			{
				this.ambient = ambient;
				previous = ambient.Value;
				ambient.Value = entryId;
			}

			public void Dispose()
			{
				if (disposed) return;
				ambient.Value = previous;
				disposed = true;
			}
		}

		internal void SetVariable(string instanceName, object dato, Type type)
		{
			VariableSymbol storedSymbol = null;
			bool variableExists = variablesByName.TryGetValue(instanceName, out storedSymbol);

			// The entry at the horizon writes a name that a later entry declared ahead: live, this
			// entry declared it first, so from here on it is visible to everyone.
			if (variableExists && IsAheadOfTheHorizon(storedSymbol)) storedSymbol.declaredAheadAtEntry = 0;

			if (_readOnlyMode && variableExists)
			{
				throw new LanguageException($"A read-only context (a query or a check) attempted to modify the global variable '{instanceName}'.");
			}

			if (variableExists)
			{
				if (dato != null)
				{
					Type previousType = storedSymbol.value?.GetType();
					Type newType = dato.GetType();
					bool areSameType = previousType == null || newType == previousType ||
											newType.IsSubclassOf(previousType.BaseType);
					if (!areSameType)
					{
						throw new LanguageException($"Instance '{instanceName}' can only be assigned values of type '{storedSymbol.value.GetType().Name}', but a value of type '{dato.GetType().Name}' is being assigned.");
					}
					storedSymbol.value = dato;
					if (type != null)
					{
						storedSymbol.type = type;
					}
					else
					{
						storedSymbol.type = newType;
					}
				}
				else
				{
				}
			}
			else
			{
				VariableSymbol s = new VariableSymbol(instanceName, dato, type);
				s.declaredAheadAtEntry = declaringEntryAhead.Value;
				variablesByName[instanceName] = s;
			}
		}

		internal void SetVariable(string instanceName, VariableSymbol symbol)
		{
			ArgumentNullException.ThrowIfNull(symbol);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(instanceName);

			variablesByName[instanceName] = symbol;
		}

		private readonly Dictionary<string, VariableSymbol> cacheVariables = new Dictionary<string, VariableSymbol>();
		internal void SetVariableCached(string instanceName, object dato, Type type)
		{
			bool existeVariableGlobal = variablesByName.ContainsKey(instanceName);

			if (_readOnlyMode && existeVariableGlobal)
			{
				throw new LanguageException($"A read-only context (a query or a check) attempted to modify the global variable '{instanceName}'.");
			}

			VariableSymbol storedSymbol;
			if (cacheVariables.TryGetValue(instanceName, out storedSymbol))
			{
				storedSymbol.value = dato;
				if (type != null)
				{
					storedSymbol.type = type;
				}
				else if (dato != null)
				{
					storedSymbol.type = dato.GetType();
				}
			}
			else
			{
				SetVariable(instanceName, dato, type);
				storedSymbol = variablesByName[instanceName];
				cacheVariables.Add(instanceName, storedSymbol);
			}
		}

		internal static VariableSymbol IsolatedStorage(string name)
		{
			return IsolatedStorage(name, null, typeof(object));
		}

		internal static VariableSymbol IsolatedStorage(string name, object value, Type type)
		{
			VariableSymbol s = new VariableSymbol(name, value, type);
			return s;
		}

		internal bool HasVariable(string instanceName)
		{
			return LookupVariable(instanceName) != null;
		}

		private VariableSymbol LookupVariable(string instanceName)
		{
			VariableSymbol result = null;
			if (variablesByName.TryGetValue(instanceName, out result) && !IsAheadOfTheHorizon(result))
			{
				return result;
			}
			return null;
		}

		internal Func<object> ValueGetter(string instanceName)
		{
			VariableSymbol variable = LookupVariable(instanceName);
			if (variable == null)
				return null;
			else
				return () => { return variable.value; };
		}

		internal VariableSymbol Entry(string instanceName)
		{
			VariableSymbol variable = LookupVariable(instanceName);
			if (variable == null)
				return null;
			else
				return variable;
		}

		internal bool IsUpgradeApplied(string name)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);
			return appliedUpgrades.ContainsKey(name);
		}

		internal void ValidateUpgradeSignature(string name, string signature)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);
			ArgumentNullException.ThrowIfNull(signature);
			if (appliedUpgrades.TryGetValue(name, out var existing) && existing != signature)
			{
				throw new LanguageException(
					$"Upgrade '{name}' differs from the one previously applied to this actor. " +
					$"To change the logic of an already-applied upgrade, give it a new name (e.g. '{name}_v2').\n\n" +
					$"Applied:\n{existing}\n\nAttempting to apply:\n{signature}");
			}
		}

		internal void MarkUpgradeApplied(string name, string signature)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);
			ArgumentNullException.ThrowIfNull(signature);
			appliedUpgrades[name] = signature;
		}

		// Reference back to the ActorHandler that owns this SymbolTable. The
		// ActorHandler ctor sets it after constructing the SymbolTable. Statements
		// (notably TellStatement.Execute) read it to reach the configured Transport.
		// Stays nullable defensively — code that depends on it must check.
		internal ActorHandler ActorHandler { get; set; }

		// How many turns of a 'foreach' one act may run before the engine refuses
		// it. The dial belongs to the actor, because the act it bounds belongs to
		// the actor; a table with no handler (a Reaction owns one of its own)
		// falls back to the engine default.
		internal long MaxForEachTurnsPerAct =>
			ActorHandler != null ? ActorHandler.MaxForEachTurnsPerAct : Libraries.ForEachRuntime.DEFAULT_MAX_TURNS_PER_ACT;

		// Implicit tells: developer omitted `id 'X'`. Plan 5 indexes by a deterministic
		// long produced via FNV-1a 64-bit over the tell's components. Lookup is a
		// HashSet<long> contains — no string allocation on the hot path, including
		// during journal replay.
		internal bool IsImplicitTellApplied(long hash)
		{
			return appliedImplicitTellHashes.Contains(hash);
		}

		internal void MarkImplicitTellApplied(long hash)
		{
			appliedImplicitTellHashes.Add(hash);
		}

		// Explicit tells: developer wrote `id 'X'`. The string `X` is captured by the
		// parser; we keep the same reference verbatim — no fabricated label, no
		// re-allocation. StringComparer.Ordinal hashes/compares without culture work.
		internal bool IsExplicitTellApplied(string id)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(id);
			return appliedExplicitTellIds.Contains(id);
		}

		internal void MarkExplicitTellApplied(string id)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(id);
			appliedExplicitTellIds.Add(id);
		}

		// Records the (envelope.Id -> tell entry id) association at the moment
		// the tell statement runs, so HandleAckEnvelope can look up the
		// originating entry when the ack arrives. Idempotent: rewriting the
		// mapping with the same envelope id is a no-op when the entryId matches.
		internal void RegisterTellEnvelopeEntry(string envelopeId, long entryId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			tellEnvelopeIdToEntryId[envelopeId] = entryId;
		}

		internal bool TryLookupTellEntryId(string envelopeId, out long entryId)
		{
			return tellEnvelopeIdToEntryId.TryGetValue(envelopeId, out entryId);
		}

		// Marks an entry id as a single-tell entry — its script contains exactly
		// one TellStatement and nothing else. The framework's ack-side elision
		// only fires when this is true: eliding a multi-statement entry would
		// discard non-tell siblings on the same line.
		internal void MarkSingleTellEntry(long entryId)
		{
			singleTellEntryIds.Add(entryId);
		}

		internal bool IsSingleTellEntry(long entryId)
		{
			return singleTellEntryIds.Contains(entryId);
		}

		// True iff `envelopeId` was sent as an outbound tell at any point (live or
		// replayed from journal). Tries the cheap explicit lookup first; falls back
		// to parsing the 16-char lowercase hex into the implicit hash. Returns
		// false on every other shape — that is exactly the orphan-ack signal.
		internal bool IsTellEnvelopeIdKnown(string envelopeId)
		{
			if (string.IsNullOrEmpty(envelopeId)) return false;
			if (appliedExplicitTellIds.Contains(envelopeId)) return true;
			if (envelopeId.Length == 16 && long.TryParse(envelopeId, System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out long hash))
			{
				return appliedImplicitTellHashes.Contains(hash);
			}
			return false;
		}

		internal bool IsTellEnvelopeIdAcked(string envelopeId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			return ackedTellEnvelopeIds.Contains(envelopeId);
		}

		internal void MarkTellEnvelopeIdAcked(string envelopeId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			ackedTellEnvelopeIds.Add(envelopeId);
		}

		// Plan 10 helpers — terminal non-delivery verdicts (failure-side mirror of
		// the acked set) and the recovery-info capture used by the post-rehydration
		// recovery pass.

		internal bool IsTellEnvelopeIdUndelivered(string envelopeId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			return undeliveredTellEnvelopeIds.Contains(envelopeId);
		}

		internal void MarkTellEnvelopeIdUndelivered(string envelopeId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			undeliveredTellEnvelopeIds.Add(envelopeId);
		}

		// Captures the facts a pending tell needs for recovery. Called only on the
		// replay branch of TellStatement.Execute — the live path keeps the full
		// envelope in pendingTells, so it never needs a recovery record. Idempotent:
		// re-registering the same envelope id overwrites with identical facts.
		internal void RegisterTellRecoveryInfo(string envelopeId, TellRecoveryInfo info)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			tellRecoveryByEnvelopeId[envelopeId] = info;
		}

		// Collects the still-PENDING tells reconstructed from the journal: those
		// captured during replay whose envelope id is neither acked nor
		// not-delivered. This is the set the recovery pass cites the transport
		// about. Returns a materialised list so the caller can journal verdicts
		// (which mutate the dedup sets) without invalidating an enumerator.
		internal IReadOnlyList<(string EnvelopeId, TellRecoveryInfo Info)> CollectPendingTellRecoveries()
		{
			List<(string, TellRecoveryInfo)> pending = new List<(string, TellRecoveryInfo)>();
			foreach (KeyValuePair<string, TellRecoveryInfo> entry in tellRecoveryByEnvelopeId)
			{
				if (ackedTellEnvelopeIds.Contains(entry.Key)) continue;
				if (undeliveredTellEnvelopeIds.Contains(entry.Key)) continue;
				pending.Add((entry.Key, entry.Value));
			}
			return pending;
		}

		// Retain the full envelope of a replayed tell so a red-black takeover can
		// re-issue it. Called on the RecoveringState branch only. Idempotent:
		// re-registering the same id overwrites with an identical envelope.
		internal void RegisterReissueEnvelope(string envelopeId, TellEnvelope envelope)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			lock (tellReissueLock)
			{
				reissueEnvelopeByEnvelopeId[envelopeId] = envelope;
			}
		}

		// The still-PENDING tells reconstructed from the journal, as full envelopes:
		// those captured during replay whose id is neither acked nor not-delivered. This
		// is the set a takeover (UnlockAndRunAlive) re-issues through the transport;
		// idempotent at the addressee via the tell's `once` id. Snapshots the dictionary
		// under the lock (the background catch-up loop may still register more) and then
		// filters, so the caller never enumerates a dictionary being mutated.
		internal IReadOnlyList<TellEnvelope> CollectPendingReissueEnvelopes()
		{
			List<KeyValuePair<string, TellEnvelope>> snapshot;
			lock (tellReissueLock)
			{
				snapshot = new List<KeyValuePair<string, TellEnvelope>>(reissueEnvelopeByEnvelopeId);
			}
			List<TellEnvelope> pending = new List<TellEnvelope>();
			foreach (KeyValuePair<string, TellEnvelope> entry in snapshot)
			{
				if (ackedTellEnvelopeIds.Contains(entry.Key)) continue;
				if (undeliveredTellEnvelopeIds.Contains(entry.Key)) continue;
				pending.Add(entry.Value);
			}
			return pending;
		}

		internal void EnqueuePendingTell(TellEnvelope envelope)
		{
			pendingTells.Enqueue(envelope);
		}

		internal bool TryDequeuePendingTell(out TellEnvelope envelope)
		{
			return pendingTells.TryDequeue(out envelope);
		}

		internal int PendingTellCount => pendingTells.Count;

		internal void BeginActUtterances()
		{
			actUtterances.Clear();
		}

		internal void NoteImplicitActUtterance(string envelopeId, long hash)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			actUtterances.Add((envelopeId, true, hash));
		}

		internal void NoteExplicitActUtterance(string envelopeId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			actUtterances.Add((envelopeId, false, 0));
		}

		// Undoes everything the failed act's utterances registered: the dedup identity (so
		// a later act that says the same thing is heard), the envelope waiting for the
		// post-commit drain, and the elision, recovery and re-issue records keyed by the
		// envelope id. Every utterance noted here was new to the actor when the act made
		// it, so removing its keys cannot touch an earlier act's registration.
		internal void RetractActUtterances(long entryId)
		{
			if (actUtterances.Count == 0) return;

			HashSet<string> retracted = new HashSet<string>(StringComparer.Ordinal);
			foreach ((string envelopeId, bool isImplicit, long hash) in actUtterances)
			{
				if (isImplicit) appliedImplicitTellHashes.Remove(hash);
				else appliedExplicitTellIds.Remove(envelopeId);
				tellEnvelopeIdToEntryId.Remove(envelopeId);
				tellRecoveryByEnvelopeId.Remove(envelopeId);
				lock (tellReissueLock)
				{
					reissueEnvelopeByEnvelopeId.Remove(envelopeId);
				}
				retracted.Add(envelopeId);
			}
			singleTellEntryIds.Remove(entryId);
			actUtterances.Clear();

			int pending = pendingTells.Count;
			for (int i = 0; i < pending && pendingTells.TryDequeue(out TellEnvelope envelope); i++)
			{
				if (!retracted.Contains(envelope.Id)) pendingTells.Enqueue(envelope);
			}
		}

		// The act that queued these never committed (its journal write failed), so none of
		// them may be handed over: the actor stops serving and its next drain never comes.
		internal void DiscardPendingTells()
		{
			pendingTells.Clear();
		}

		// Raised while ActorHandler.HandleAckEnvelope journals an ack of its own, so
		// DeliveredStatement accepts the framework's emission and still refuses a script
		// that tries to forge one. Mirrors AttentionSettlingInProgress exactly.
		internal bool DeliveredIngestionInProgress => deliveredIngestionOwner == this;

		internal SymbolTable EnterDeliveredIngestion()
		{
			SymbolTable previous = deliveredIngestionOwner;
			deliveredIngestionOwner = this;
			return previous;
		}

		internal static void ExitDeliveredIngestion(SymbolTable previous)
		{
			deliveredIngestionOwner = previous;
		}

		// Raised while ActorHandler.HandleTellFailure journals a non-delivery verdict of
		// its own, so UndeliveredStatement accepts the framework's emission and
		// still refuses a script that tries to forge one.
		internal bool UndeliveredIngestionInProgress => undeliveredIngestionOwner == this;

		internal SymbolTable EnterUndeliveredIngestion()
		{
			SymbolTable previous = undeliveredIngestionOwner;
			undeliveredIngestionOwner = this;
			return previous;
		}

		internal static void ExitUndeliveredIngestion(SymbolTable previous)
		{
			undeliveredIngestionOwner = previous;
		}

		// The addressees this actor has DECLARED it speaks to, through `tells to <Name>;`.
		// It is a statement about the actor's own conduct, never a census of the world:
		// declaring an addressee does not assert that it exists, only that this actor
		// addresses it. Two things follow. A declared name in a name position IS that
		// name, whatever else may be in scope -- which is what stops a variable from
		// silently shadowing a role. And an utterance to a name this actor never declared
		// is the actor contradicting itself, which is worth refusing.
		//
		// The set is rebuilt by replay, because the declaration is an act in the journal.
		private readonly HashSet<string> declaredAddressees = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// `tells to ...;` STATES the cast rather than adding to it, so each utterance of
		// the sentence replaces what the previous one said. The reader of a journal then
		// sees the complete cast at every declaration instead of reconstructing it by
		// summing deltas -- and there is no reachable state that no single sentence
		// describes. The price is that the cast has to be stated in ONE place: a second
		// declaration naming only some of the roles drops the rest.
		internal void StateDeclaredAddressees(IReadOnlyList<string> names)
		{
			ArgumentNullException.ThrowIfNull(names);
			declaredAddressees.Clear();
			for (int i = 0; i < names.Count; i++)
			{
				ArgumentException.ThrowIfNullOrWhiteSpace(names[i]);
				declaredAddressees.Add(names[i]);
			}
		}

		internal bool IsDeclaredAddressee(string name)
		{
			return name != null && declaredAddressees.Contains(name);
		}

		// Whether this actor declared a cast at all. An actor that declared none is not
		// constrained: the refusal exists to keep an actor consistent with what it said,
		// so it has nothing to say about an actor that said nothing.
		internal bool HasDeclaredAddressees => declaredAddressees.Count > 0;

		// ---- Attention mechanism (`remember`) ----

		internal void EnqueuePendingArming(Puppeteer.Attention.Appointment appointment)
		{
			ArgumentNullException.ThrowIfNull(appointment);
			pendingArmings.Enqueue(appointment);
		}

		internal bool TryDequeuePendingArming(out Puppeteer.Attention.Appointment appointment)
		{
			return pendingArmings.TryDequeue(out appointment);
		}

		internal int PendingArmingCount => pendingArmings.Count;

		// Same as DiscardPendingTells, for the commitments the uncommitted act armed.
		internal void DiscardPendingArmings()
		{
			pendingArmings.Clear();
		}

		// Replay side: an arming act re-applied. Keyed by the arming entry id, so a
		// re-replay of the same entry (catch-up after a partial pass) is idempotent.
		internal void RegisterRecoveredArming(Puppeteer.Attention.Appointment appointment)
		{
			ArgumentNullException.ThrowIfNull(appointment);
			lock (recoveredArmings)
			{
				recoveredArmings[appointment.AppointmentId] = appointment;
			}
		}

		// Replay side: an activation of a commitment re-applied. The highest attempt
		// seen is how far the schedule had advanced when the journal ends.
		internal void NoteReplayedAttempt(long appointmentId, int attempt)
		{
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			if (attempt <= 0) throw new LanguageException($"attempt must be greater than zero, but was {attempt}.");
			lock (recoveredArmings)
			{
				if (!replayedAttemptByAppointment.TryGetValue(appointmentId, out int current) || attempt > current)
				{
					replayedAttemptByAppointment[appointmentId] = attempt;
				}
			}
		}

		internal void MarkAppointmentSettled(long appointmentId)
		{
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			lock (recoveredArmings)
			{
				settledAppointmentIds.Add(appointmentId);
			}
		}

		internal bool IsAppointmentSettled(long appointmentId)
		{
			lock (recoveredArmings)
			{
				return settledAppointmentIds.Contains(appointmentId);
			}
		}

		// The pending set as the journal tells it: every recovered arming with its
		// replayed attempts and settled flag applied. Arming order (by entry id).
		internal IReadOnlyList<Puppeteer.Attention.Appointment> CollectRecoveredAppointments()
		{
			lock (recoveredArmings)
			{
				var result = new List<Puppeteer.Attention.Appointment>(recoveredArmings.Count);
				foreach (long id in recoveredArmings.Keys.OrderBy(k => k))
				{
					Puppeteer.Attention.Appointment appointment = recoveredArmings[id];
					if (replayedAttemptByAppointment.TryGetValue(id, out int attempts) && attempts > appointment.AttemptsDone)
					{
						appointment.AttemptsDone = attempts;
					}
					if (settledAppointmentIds.Contains(id))
					{
						appointment.Settled = true;
					}
					result.Add(appointment);
				}
				return result;
			}
		}

		// Called once the reconciliation has consumed the recovered set. The settled
		// ids are kept: a live activation must still refuse a commitment that the
		// journal already closed.
		internal void ClearRecoveredArmings()
		{
			lock (recoveredArmings)
			{
				recoveredArmings.Clear();
				replayedAttemptByAppointment.Clear();
			}
		}
	}

	internal class VariableSymbol
	{
		internal string name;
		internal object value;
		internal Type type;
		// The journal entry whose resolution declared this symbol ahead of the execution stage
		// during rehydration; 0 when it was declared in order (see SymbolTable.AtReplayHorizon).
		internal long declaredAheadAtEntry;

		internal VariableSymbol(string name, object value, Type type)
		{
			this.name = name;
			this.value = value;
			this.type = type;
		}
	}

}
