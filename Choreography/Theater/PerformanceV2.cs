using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Choreography.Dispatch;
using Choreography.Saga;
using Choreography.Told;
using Choreography.Transport.Brokered;
using Puppeteer;
using Puppeteer.EventSourcing.Follower;
using Puppeteer.EventSourcing.Interpreter.Formatters;
using Puppeteer.EventSourcing.Playbill;

namespace Choreography.Theater
{
    public partial class PerformanceV2 : Performance
    {
        private readonly ActorV2 actorV2;
        private IOutputFormatter formatterPrototype;  // null = default JsonFormatter

        // Authoring front-end (input-side mirror of formatterPrototype): the
        // transpiler that lowers a domain notation into a Puppeteer DSL command
        // body for PerformCheckThenEnact. Defaults to Identity so every
        // Performance always carries one; an N-projection wrapper can override it
        // via .Transpiler(...) to expose a different authoring notation over the
        // same shared actor/journal.
        private INotationTranspiler transpilerPrototype = IdentityTranspiler.Instance;

        // True when this instance came from the N-projection ctor, i.e. it is a second
        // FACE over an actor someone else owns. It decides what OutputTarget means here:
        // the owner sets the actor's default sink, a wrapper only sets the destination of
        // the projections declared through IT (see OutputTarget / Reactions below).
        private readonly bool isProjectionWrapper;

        // Push destination of THIS face. Handed to every Reaction declared through this
        // instance's Reactions facade. Null = this face declares nothing of its own and
        // its reactions fall back to the actor's default sink.
        private IOutputSink outputSink;
        private IOutputFormatter outputSinkFormat;

        // Playbill state — lazily constructed when .Playbill(name, builder) is
        // called for the first time. Auto-provision: backend creates its tables/
        // files at construction. Null = audit-off (legitimate per design memo).
        private Playbill playbill;
        private string currentPlaybillSchemaName;

        // Convenience: if the caller does not provide libraries, the assembly from
        // which the ctor was invoked is assumed. Useful when domain and interface live in
        // the same project. The idiomatic path is to pass the domain DLLs explicitly
        // (see the ctor with params Assembly[]).
        [MethodImpl(MethodImplOptions.NoInlining)]
        public PerformanceV2(string actorName)
            : this(actorName, new[] { Assembly.GetCallingAssembly() })
        {
        }

        public PerformanceV2(string actorName, params Assembly[] libraryAssemblies)
            : base(actorName, libraryAssemblies)
        {
            actorV2 = (ActorV2)ActorInstance;
            ForbidCastOnlyReactions();
        }

        public PerformanceV2(PerformanceV1 source) : base(source)
        {
            actorV2 = new ActorV2(source.GetActorV1());
            hook = new StageManagerHook(actorV2);
            ActorInstance = actorV2;
            ForbidCastOnlyReactions();
        }

        /// <summary>
        /// N-projection ctor (Paper 9 substrate): construct a wrapper that
        /// SHARES the underlying actor, journal hook, and storage config
        /// with the <paramref name="source"/>, but maintains its own
        /// formatter. A single command executed via the source writes once
        /// to the journal; queries executed via this wrapper read the
        /// resulting state and render in this wrapper's format.
        ///
        /// <para>
        /// The shared references are the actorV2 handle, the StageManagerHook
        /// (which owns the Diary, lock, and reactions), and the storage
        /// configuration. This wrapper does NOT own those — disposing it
        /// must NOT dispose the source.
        /// </para>
        /// </summary>
        public PerformanceV2(PerformanceV2 source) : base(source)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            // Share the actor and hook references — no new actor, no new
            // hook, no new journal write path.
            actorV2 = source.actorV2;
            hook = source.hook;
            ActorInstance = source.ActorInstance;
            isProjectionWrapper = true;
            // formatterPrototype starts null; caller can override with .Formatter()
        }

        // A Theater PerformanceV2 is a director-role host: its steady-state live
        // role is director (the provider is () => !isFollower, director once the
        // handover completes). A CastOnly reaction never fires on a director, so
        // declaring one here is an anti-pattern. Raise the handler flag so the
        // Reactions builder rejects `.CastOnly()` LOUDLY at declaration time rather
        // than letting it be a silent no-op. Idempotent; the N-projection ctor
        // shares an already-flagged handler. V2-only — PerformanceV1 is untouched.
        private void ForbidCastOnlyReactions()
        {
            actorV2.Handler.ForbidsCastOnlyActivation = true;
        }

        protected override Actor CreateActor(string actorName)
        {
            return LibraryAssemblies != null && LibraryAssemblies.Length > 0
                ? new ActorV2(actorName, LibraryAssemblies)
                : new ActorV2(actorName);
        }

        public ActorV2 Actor => actorV2;

        // ── Formatter API (V2-only, fluent) ────────────────────────────────

        /// <summary>
        /// Install the formatter prototype for this Performance. Each
        /// subsequent PerformCmd/PerformQry call on this instance renders
        /// its output through a per-Output instance of this prototype
        /// (via the framework-controlled CreateNew + Reset lifecycle).
        /// </summary>
        /// <param name="prototype">A formatter prototype (e.g.
        /// <c>new JsonFormatter()</c>, <c>new ToonFormatter()</c>,
        /// <c>new XmlFormatter()</c>). Pass <c>null</c> to revert to the
        /// default (JsonFormatter).</param>
        /// <returns>this, for fluent chaining.</returns>
        public PerformanceV2 Formatter(IOutputFormatter prototype)
        {
            this.formatterPrototype = prototype;
            return this;
        }

        // Install the authoring transpiler for this Performance (input-side
        // mirror of Formatter). The transpiler lowers a domain notation into a
        // Puppeteer DSL command body at author-time; only the transpiled body is
        // journaled, never the transpiler. Pair with the N-projection ctor to
        // expose several authoring notations over one shared actor/journal:
        // new PerformanceV2(basePerformance).Transpiler(bracketTranspiler).
        public PerformanceV2 Transpiler(INotationTranspiler prototype)
        {
            this.transpilerPrototype = prototype ?? throw new ArgumentNullException(nameof(prototype));
            return this;
        }

        // Shadow of the base Logger to preserve PerformanceV2 in the fluent chain
        // (so it can be chained with the V2-typed Formatter/ConfigureStorage/Start).
        public new PerformanceV2 Logger(IPuppeteerLogger logger)
        {
            base.Logger(logger);
            return this;
        }

        // ── Fluent shadowing of base ConfigureStorage / Start ─────────────
        // Base methods stay void; V2 hides them with `new` returning
        // PerformanceV2 so the fluent chain preserves V2 type info for
        // chaining .Formatter() at the end.

        public new PerformanceV2 ConfigureStorage(DatabaseType dbType, string connectionString)
        {
            base.ConfigureStorage(dbType, connectionString);
            return this;
        }

        public new PerformanceV2 Start(bool asFollower = false)
        {
            base.Start(asFollower);
            return this;
        }

        // ── Script execution (V2 surface) ──────────────────────────────────

        public string PerformCmd(string script, string ip, string user)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            if (ip == null) throw new ArgumentNullException(nameof(ip));
            if (user == null) throw new ArgumentNullException(nameof(user));

            LastActivity = DateTime.Now;
            using (FormatterContext.Push(formatterPrototype))
            {
                try
                {
                    return hook.PerformCmd(script, DateTime.Now, ip, user);
                }
                catch (Exception failure)
                {
                    actorV2.ReportFailure(failure, string.Empty, script, isQuery: false, parameters: null, playbillValues: null);
                    throw;
                }
            }
        }

        public string PerformCmd(string script)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));

            LastActivity = DateTime.Now;
            using (FormatterContext.Push(formatterPrototype))
            {
                try
                {
                    return hook.PerformCmd(script);
                }
                catch (Exception failure)
                {
                    actorV2.ReportFailure(failure, string.Empty, script, isQuery: false, parameters: null, playbillValues: null);
                    throw;
                }
            }
        }

        public string PerformQry(string script)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));

            LastActivity = DateTime.Now;
            // Phase 4.5 Playbill refactor: ip/user are no longer injected as script parameters.
            // Now is set by the handler in PerformQry/PerformChk/PerformEmit.
            var p = new Parameters();
            using (FormatterContext.Push(formatterPrototype))
            {
                try
                {
                    return hook.PerformQry(script, p);
                }
                catch (Exception failure)
                {
                    actorV2.ReportFailure(failure, string.Empty, script, isQuery: true, parameters: null, playbillValues: null);
                    throw;
                }
            }
        }

        // ── Enact (V2 surface): capture a computed command body as the Action ──

        // Enact: lower a domain authoring notation into a Puppeteer DSL command
        // body via this Performance's transpiler (Identity by default), then
        // perform it as a command. The transpiler runs ONLY here, at author-time;
        // only the transpiled body is journaled as the Action, so replay
        // reconstructs the structure WITHOUT the transpiler. With the Identity
        // transpiler the notation is already Puppeteer DSL and is enacted
        // verbatim — which shows the essence is "capture a computed command",
        // not "transpile". The journaled fact is the body, never transform(input).
        public string PerformEnact(string notation)
        {
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            string body = transpilerPrototype.Transpile(notation);
            return PerformCmd(body);
        }

        // CheckThenEnact: felicity-guarded Enact. The check is re-evaluated under
        // the write lock by PerformCheckThenCommand, protecting against the source
        // changing between the author-time transpile and the commit (e.g. a guard
        // comparing current actor state to the notation that was read). The
        // transpile still happens once, here, outside any lock; only the
        // transpiled body is journaled.
        public string PerformCheckThenEnact(string check, string notation)
        {
            if (check == null) throw new ArgumentNullException(nameof(check));
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            string body = transpilerPrototype.Transpile(notation);
            return new ActorV2Invocation(actorV2, check, body, playbill, currentPlaybillSchemaName)
                .PerformCheckThenCommand();
        }

        // CheckThenEnact overload accepting parameters for the check (e.g. the
        // captured notation to compare against, supplied as an In parameter).
        public string PerformCheckThenEnact(string check, string notation, Action<Parameters> configure)
        {
            if (check == null) throw new ArgumentNullException(nameof(check));
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            if (configure == null) throw new ArgumentNullException(nameof(configure));
            string body = transpilerPrototype.Transpile(notation);
            return new ActorV2Invocation(actorV2, check, body, playbill, currentPlaybillSchemaName)
                .WithParameters(configure)
                .PerformCheckThenCommand();
        }

        // Enact bound to a set of carried values: the transpiler lowers the
        // notation (author-side, once) into a parametric command body, and the
        // ordered values are bound through the SAME pooled path the Command
        // surface uses (WithParameters). Only the transpiled body is journaled,
        // as a self-contained parametric Action — replay re-issues it with the
        // resolved arguments and never re-runs the transpiler. This is the
        // receiver-side dual a Told(...).Enact(...) mapping applies when the tell
        // carries a payload to bind into the body.
        public string PerformEnact(string notation, Parameters values)
        {
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            if (values == null) throw new ArgumentNullException(nameof(values));
            string body = transpilerPrototype.Transpile(notation);
            return new ActorV2Invocation(actorV2, body, playbill, currentPlaybillSchemaName)
                .WithParameters(values)
                .PerformCommand();
        }

        // CheckThenEnact bound to carried values. The check and the transpiled
        // body share the bound values (PerformCheckThenCommand re-evaluates the
        // check under the write lock), so the sender's carried check can guard
        // against the payload it carried. Transpile still happens once, author-
        // side; only the parametric body is journaled.
        public string PerformCheckThenEnact(string check, string notation, Parameters values)
        {
            if (check == null) throw new ArgumentNullException(nameof(check));
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            if (values == null) throw new ArgumentNullException(nameof(values));
            string body = transpilerPrototype.Transpile(notation);
            return new ActorV2Invocation(actorV2, check, body, playbill, currentPlaybillSchemaName)
                .WithParameters(values)
                .PerformCheckThenCommand();
        }

        // ── Playbill API (V2-only, fluent) ────────────────────────────────

        // Declares a Playbill schema on this Performance. Registers the schema
        // in the PlaybillStore (auto-provisioning the storage if it does not exist)
        // and leaves it as the "current" schema for subsequent invocations
        // via Using(...).
        //
        // Called more than once with DIFFERENT names: each DefinePlaybill
        // registers its schema; the last one remains as the currentSchemaName.
        // Called twice with the SAME name + same signature: idempotent.
        // Same name + different signature: LanguageException (drift requires
        // explicit migration).
        public PerformanceV2 Playbill(string schemaName, Action<PlaybillSchemaBuilder> build)
        {
            if (schemaName == null) throw new ArgumentNullException(nameof(schemaName));
            if (build == null) throw new ArgumentNullException(nameof(build));
            if (!storageConfigured) throw new InvalidOperationException("Storage not configured. Call ConfigureStorage before Playbill.");

            if (playbill == null)
            {
                playbill = new Playbill(dbType, connectionString, Name, actorV2.Handler.Logger);
            }

            var builder = new PlaybillSchemaBuilder();
            build(builder);
            string declarations = builder.BuildDeclarations();
            playbill.RegisterSchema(schemaName, declarations);
            currentPlaybillSchemaName = schemaName;
            return this;
        }

        // ── Fluent invocation entry (V2 + Playbill-aware) ─────────────────

        // Playbill-aware variant of the V2 fluent entry. Equivalent to perf.Actor.Using(...)
        // BUT additionally passes the Playbill context to the ActorV2Invocation,
        // enabling .WithPlaybill(...) and the automatic second-write on persist.
        //
        // If the Performance has no Playbill configured, the context is null —
        // the invocation is functionally identical to perf.Actor.Using(script).
        public ActorV2Invocation Using(string script)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            return new ActorV2Invocation(actorV2, script, playbill, currentPlaybillSchemaName);
        }

        public ActorV2Invocation Using(string scriptForChk, string scriptForCmd)
        {
            if (scriptForChk == null) throw new ArgumentNullException(nameof(scriptForChk));
            if (scriptForCmd == null) throw new ArgumentNullException(nameof(scriptForCmd));
            return new ActorV2Invocation(actorV2, scriptForChk, scriptForCmd, playbill, currentPlaybillSchemaName);
        }

        // ── Tell transport (V2 surface) ────────────────────────────────────

        // Plug the transport that carries this actor's tells across a boundary
        // (e.g. a KafkaTellTransport). The transport is what a Reaction's
        // `.Causation.Continue("tell ... through '...';")` body is delivered
        // through; the domain never names the wire. Single-assignment: the
        // ActorHandler rejects swapping a live transport (it would orphan
        // in-flight tells), so call this once, before the first tell is issued.
        public PerformanceV2 UseTellTransport(Puppeteer.Tell.ITransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            actorV2.Handler.Transport = transport;
            return this;
        }

        // ── Told (receiver-side uptake, the dual of `tell`) ────────────────

        // Listen for tells addressed to a logical role and declare, in this
        // Performance's own vocabulary, which command each message runs. The topic
        // is resolved from the SAME TellBindingTable the sender routes by — the role
        // is the legible name; the wire is config, never a magic string in code.
        // Returns a ToldListener; register mappings with .Told(msg)...Command(cmd)
        // and call .Start() to begin consuming. Dispose the listener to stop.
        //
        // This is the tell-aware receiver: it acks the origin only AFTER the hearer's
        // command commits (uptake), is idempotent on redelivery, and honors a check
        // carried by the tell. Cross-actor causation reads symmetrically on both
        // ends: `tell <Message> to <Role>` out, `Told(<Message>).Command(...)` in.
        public ToldListener ListenAs(string role, TellBindingTable bindings, IMessageBroker broker)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(role);
            if (bindings == null) throw new ArgumentNullException(nameof(bindings));
            if (broker == null) throw new ArgumentNullException(nameof(broker));

            // Resolve the role's topic (message-agnostic: one listener drains the
            // role's topic and routes by message name to the mapped command).
            string topic = bindings.Resolve(role, null);
            return new ToldListener(this, broker, topic, role, actorV2.Handler.Logger);
        }

        // Listen as ONE instance of a role: `tell M to Role('x')` is taken by the
        // listener of instance 'x' alone. The role's topic is shared by all its
        // instances, so a tell addressed to another instance, or to none, is neither
        // applied nor acknowledged here.
        public ToldListener ListenAs(string role, string instance, TellBindingTable bindings, IMessageBroker broker)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(role);
            ArgumentException.ThrowIfNullOrWhiteSpace(instance);
            if (bindings == null) throw new ArgumentNullException(nameof(bindings));
            if (broker == null) throw new ArgumentNullException(nameof(broker));

            string topic = bindings.Resolve(role, null);
            return new ToldListener(this, broker, topic, role, instance, actorV2.Handler.Logger);
        }

        // ── Output target (push channel, Paper 9) ──────────────────────────

        // Configure the transport sink a Reaction's Program.Emit projection is
        // pushed to. PerformCmd/PerformQry stay pull (the caller reads the
        // result); a Reaction's Program.Emit becomes push when a sink is set —
        // same script, the destination decides the transport. The push renders
        // TOON by default; pass a formatter to override. Pass a null sink to
        // revert to pull-only. Ephemeral channel; durable delivery is the
        // Outbox Reaction plane. The sink receives the immutable document
        // string, never the engine's pooled buffer.
        // A projection wrapper (the N-projection ctor) SHARES the actor's handler, so it
        // cannot hold a second default sink: assigning one would silently replace the
        // owner's. What it can own is the destination of the projections declared through
        // its own Reactions facade, which is what the readable form actually means:
        //
        //     PerformanceV2 cashier          = new PerformanceV2(...);
        //     PerformanceV2 cashierFragments = new PerformanceV2(cashier);
        //     cashier.OutputTarget(X);            // the actor's default
        //     cashierFragments.OutputTarget(Y);   // only ITS projections
        //     cashier.Reactions.DefineReaction("MovementProjection")...     // pushes to X
        //     cashierFragments.Reactions.DefineReaction("AuthFragments")... // pushes to Y
        //
        // So: the owner keeps setting the actor's default (unchanged behavior for every
        // existing caller), a wrapper records only its own. Reactions declared directly on
        // actor.Reactions always use the default.
        public PerformanceV2 OutputTarget(IOutputSink transport, IOutputFormatter format = null)
        {
            outputSink = transport;
            outputSinkFormat = transport == null ? null : (format ?? new ToonFormatter());

            if (!isProjectionWrapper) hook.SetOutputTarget(transport, format);

            // Late assignment: projections this face already declared adopt the new sink,
            // so OutputTarget and DefineReaction can be written in either order.
            foreach (Reaction declared in DeclaredReactions())
            {
                declared.SetOutputTarget(outputSink, outputSinkFormat);
            }
            return this;
        }

        // ── Reactions with the scope of this face (Paper 9 substrate) ──────

        // Declare projections that belong to THIS face. Same actor, same journal, same
        // reaction collection as actor.Reactions — the only thing the facade adds is
        // WHERE the projection is pushed: the sink of this Performance, not the actor's
        // single default. A projection IS a reaction (its name is already the
        // discriminator on every PushDocument), so the reaction is the right thing to
        // route, and this face is who says where.
        public ScopedReactions Reactions => new ScopedReactions(this);

        // Names declared through this face. Only the NAME is recorded, because the
        // Reaction itself is not created until the leaf activation verb runs, several
        // links down the fluent chain — and a chain the caller never finished must not
        // leave a half-registered reaction behind. Resolved against the actor's single
        // reaction collection on demand.
        private readonly List<string> scopedReactionNames = new List<string>();

        private IEnumerable<Reaction> DeclaredReactions()
        {
            foreach (string declaredName in scopedReactionNames)
            {
                foreach (Reaction candidate in actorV2.Reactions)
                {
                    if (string.Equals(candidate.Name, declaredName, StringComparison.OrdinalIgnoreCase))
                    {
                        yield return candidate;
                        break;
                    }
                }
            }
        }

        public sealed class ScopedReactions
        {
            private readonly PerformanceV2 face;

            internal ScopedReactions(PerformanceV2 face)
            {
                this.face = face;
            }

            public ReactionModeBuilder DefineReaction(string name)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                ReactionModeBuilder builder = face.actorV2.Reactions.DefineReaction(name, face.outputSink, face.outputSinkFormat);
                face.scopedReactionNames.Add(name);
                return builder;
            }

            // The projections this face owns, so the caller can inspect them (and so a
            // later OutputTarget knows which ones to re-bind).
            public IEnumerable<Reaction> Declared => face.DeclaredReactions();
        }

        // ── Dispatch / Saga (existing) ─────────────────────────────────────

        public Dispatch.Dispatch CreateDispatch(Action<DispatchOptions> configure = null)
        {
            return CreateDispatchInternal(actorV2, configure);
        }

        public SagaDefinition DefineSaga(string name)
        {
            return DefineSagaInternal(name);
        }
    }
}
