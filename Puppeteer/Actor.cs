using Puppeteer.EventSourcing;
using Puppeteer.EventSourcing.Follower;
using System;
using System.Reflection;

namespace Puppeteer
{
	public enum CompilationModePolicy
	{
		Automatic,
		AlwaysCompiled,
		AlwaysInterpreted
	}

	public abstract class Actor
	{
		internal readonly ActorHandler Handler;

		// Delegates to the handler, which owns the policy: Actor faces that share a handler
		// (the V1->V2 bridge) share the engine, so reading or writing through either face
		// reaches the same value. Readable by hosts that want to report the mode; writable
		// only inside the framework and its friend test assemblies, because choosing the
		// engine by hand is a test affordance — production runs Automatic and lets the
		// invocation path decide (V1 scripts interpreted, V2 parametric commands compiled).
		public CompilationModePolicy CompiledModePolicy
		{
			get => Handler.CompiledModePolicy;
			internal set => Handler.CompiledModePolicy = value;
		}

		// How many turns of a 'foreach' one act may run. An act holds the subject
		// while it runs -- a command under the write lock, and every query queued
		// behind it -- so its extent is bounded by the engine rather than promised
		// by the repertoire. The default is derived from the measured cost of a
		// turn; an actor whose repertoire legitimately walks longer sequences
		// raises it here, which is why this half of the dial IS part of the
		// published surface: the bound is the host's to widen, deliberately.
		public long MaxForEachTurnsPerAct
		{
			get => Handler.MaxForEachTurnsPerAct;
			set => Handler.MaxForEachTurnsPerAct = value;
		}

		protected internal Actor(string name)
			: this(name, Array.Empty<Assembly>())
		{
		}

		protected internal Actor(string name, params Assembly[] libraryAssemblies)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(name);
			ArgumentNullException.ThrowIfNull(libraryAssemblies);

			Handler = new ActorHandler(this, name, libraryAssemblies);
		}

		protected internal Actor(Actor actor)
		{
			ArgumentNullException.ThrowIfNull(actor);
			if (actor.Handler == null) throw new LanguageException($"Actor {actor.Name} handler cannot be null.");

			Handler = actor.Handler;
		}

		public string Name => Handler.Name;

		public Reactions Reactions => Handler.Reactions;

		// Per-actor logger. Default is a ConsoleLogger useful in development
		// (Error -> stderr, Debug -> stdout). The host injects its impl via
		// UseLogger(...); the sink lives in ActorHandler, not in a process-wide
		// singleton. Two actors in the same process can have different loggers
		// without contaminating each other. Choreography passes this sink to the
		// transport it builds in ConfigureTransport.
		public IPuppeteerLogger Logger => Handler.Logger;
		public void UseLogger(IPuppeteerLogger logger) => Handler.UseLogger(logger);

		// Paper 5 / Materialize v2 — Phase 0. Manages destinations for state
		// transfer (Register / Deregister / List). The monotonic per-destination
		// watermark (ConfirmoUntil) arrives in Phase 1.
		public Materialization Materialization => Handler.Materialization;

		// Journal-outbox emit — delivery side. Drives at-least-once delivery of
		// messages recorded by `.Outbox.Emit(...)` Reactions to an IOutboxSink.
		// See notes/reactions-outbox-emit.md.
		public OutboxRelay Outbox => Handler.OutboxRelay;

		// Attention mechanism (`remember`) — the clock port. The host hands the actor
		// the clock its substrate keeps time with; the actor registers itself as the
		// wake handler. No DateTime crosses this port: the actor asks for durations and
		// receives contentless knocks, then reads its own Now. Configure it before the
		// repertoire arms its first commitment; arming without a clock fails loudly at
		// the `remember` statement. Single-assignment, like the tell transport.
		public void UseAttentionClock(Puppeteer.Attention.IAttentionClock clock)
		{
			if (clock == null) throw new ArgumentNullException(nameof(clock));
			Handler.AttentionClock = clock;
		}

		// Read-only inspection surface for CLI / AI / MCP / test-harness use.
		// Separated from the domain DSL by construction: the verbs live in an
		// interface that EVERY actor exposes by virtue of being Puppeteer, not by
		// virtue of being a specific domain type. Read-only by contract — writing
		// goes through Perform / Tell, never here: an AI that has only Introspection
		// cannot mutate the journal even if it wants to. Stage 1 (signed 2026-05-31):
		// only ShowEntry.
		public Puppeteer.EventSourcing.IActorIntrospection Introspection => Handler;

		// The actor journal's current head (EntryId of the last written record).
		// Exposed publicly so external hosts (puppeteer-cli, follower harness) know
		// how far to sync / mirror without needing InternalsVisibleTo.
		public long CurrentEntryId => Handler.CurrentEntryId;

		public Assembly[] LibraryAssemblies => Handler.LibraryAssemblies;

		internal ActorHandler GetHandler() => Handler;

		// PlainText-backend operations exposed publicly for the CLI's `elide` verb.
		// The sacred-file invariant says the .txt is edited only through these
		// surfaces; the framework's `DiaryStorageTxt` is internal, so the bridge
		// here is the authoritative public path. Throws LanguageException if the
		// actor is not configured with a PlainText backend.
		public void PlainTextElide(System.Collections.Generic.IEnumerable<long> entryIds, bool keepBackup)
		{
			ArgumentNullException.ThrowIfNull(entryIds);
			var storage = Handler.TryGetDiaryStorage();
			if (!(storage is Puppeteer.EventSourcing.DB.DiaryStorageTxt txt))
				throw new LanguageException("PlainTextElide is only valid for PlainText backends.");
			txt.PhysicallyElideEntries(entryIds, keepBackup);
		}

		public System.Collections.Generic.IReadOnlySet<long> PlainTextElidedIds()
		{
			var storage = Handler.TryGetDiaryStorage();
			if (!(storage is Puppeteer.EventSourcing.DB.DiaryStorageTxt txt))
				throw new LanguageException("PlainTextElidedIds is only valid for PlainText backends.");
			return txt.ElidedIds;
		}

		// Lab-only public path to the otherwise-internal storage configuration.
		// Mirrors what `StageManagerHook.InitializeStorage` does for the Choreography host;
		// this overload exposes the same capability to lab tests without the
		// InternalsVisibleTo/signing plumbing of `Handler.EventSourcingStorage`.
		public void ConfigureStorage(DatabaseType dbType, string connectionString)
		{
			Handler.EventSourcingStorage(dbType, connectionString);
		}

		// Configure storage WITHOUT rehydration. Read-only path for introspection
		// tools (puppeteer-cli, AI-attach, MCP) that need to open an arbitrary
		// journal from disk without loading the domain. Only the IActorIntrospection
		// verbs (ShowEntry and following) are safe after this call — Perform / Tell /
		// Reactions will fail because the actor was not rehydrated.
		public void ConfigureStorageForIntrospection(DatabaseType dbType, string connectionString)
		{
			Handler.ConfigureStorageForIntrospection(dbType, connectionString);
		}

		public void GracefulExit()
		{
			Handler.GracefulExit();
		}

		// True once a journal write failed while the process lived: the actor refuses every
		// command and query (ActorStoppedException) until it is rebuilt from its journal.
		// A supervisor rebuilds it by exiting this instance and opening a new actor on the
		// same storage.
		public bool IsStopped => Handler.IsStopped;

		// Distill: physically materializes the journal's elisions. Replaces the old
		// PerformTrim of Actor V1. Trim(DateTime) still exists separately for date-based
		// preservation; Distill operates on the logical elision accumulated by reactions
		// with MarkAsSkip.
		//
		// Materialize v2 / Phase 1 (decision D1 #9): fluent API with the DistillCommand
		// builder. The mandatory terminator is .Now(). Valid patterns:
		//   actor.Distill().Now();                  — without invariant (legacy).
		//   actor.Distill().Until(N).Now();         — Materialize-then-Distill invariant.
		//   actor.Distill().Forced().Now();         — escape hatch (D1 #7).
		// Without destinations registered via actor.Materialization.Register, .Now() runs
		// as before; with destinations, it requires .Until(N) (all confirmed >= N) or
		// .Forced(). See DistillCommand.cs for the complete semantics.
		public DistillCommand Distill()
		{
			return new DistillCommand(Handler);
		}
	}
}
