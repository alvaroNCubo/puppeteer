using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Theater;
using Choreography.Transport;
using Puppeteer;
using Puppeteer.EventSourcing.Interpreter.Formatters;

namespace Choreography.StageManager
{
    public partial class StageManagerV2 : StageManager
    {
        private IOutputFormatter formatterPrototype;  // null = default JsonFormatter
        // Authoring transpiler (input-side mirror of formatterPrototype).
        // Default = Identity so every Stage always carries one. Runs locally at
        // author-time BEFORE the Director/Cast branch, so only the transpiled
        // body crosses the wire and enters the journal — never the notation.
        private INotationTranspiler transpilerPrototype = IdentityTranspiler.Instance;

        public StageManagerV2(PerformerId id, string actorName)
            : base(id, actorName)
        {
            actor = LessorOf(RegisteredActor);
        }

        public StageManagerV2(PerformerId id, string actorName, params Assembly[] libraryAssemblies)
            : base(id, actorName, libraryAssemblies)
        {
            actor = LessorOf(RegisteredActor);
        }

        // The member's own actor: a lease of parameters is rented from its pool, on the
        // Director and on a Cast alike, since a Cast's caller reads the Out values the
        // Director sent back in a set that lives on the Cast. Taken from the actor the base
        // registered, never from a field CreateActor fills: a subclass that overrides
        // CreateActor without calling this one still leases from the actor it hosts.
        private readonly ActorV2 actor;

        private static ActorV2 LessorOf(Actor registered)
        {
            ArgumentNullException.ThrowIfNull(registered);

            if (registered is ActorV2 v2) return v2;
            if (registered is ActorV1 v1) return new ActorV2(v1);
            throw new LanguageException($"A StageManagerV2 cannot lease parameters from an actor of type {registered.GetType().Name}.");
        }

        protected override Actor CreateActor(string actorName)
        {
            return LibraryAssemblies != null && LibraryAssemblies.Length > 0
                ? new ActorV2(actorName, LibraryAssemblies)
                : new ActorV2(actorName);
        }

        // The same lease an ActorV2 hands out: the caller binds its values into it, performs,
        // and reads every Out/InOut back by name (lease["name"].GetValue<T>()) before
        // disposing it, whichever member of the Stage the command was performed on.
        public RentedParameter RentedParameters()
        {
            return actor.RentedParameters();
        }

        public StageV2Invocation Using(string script)
        {
            ArgumentNullException.ThrowIfNullOrWhiteSpace(script);

            return new StageV2Invocation(this, script);
        }

        public StageV2Invocation Using(string scriptForChk, string scriptForCmd)
        {
            ArgumentNullException.ThrowIfNullOrWhiteSpace(scriptForChk);
            ArgumentNullException.ThrowIfNullOrWhiteSpace(scriptForCmd);

            return new StageV2Invocation(this, scriptForChk, scriptForCmd);
        }

        internal bool Leases(RentedParameter rentedParameter)
        {
            ArgumentNullException.ThrowIfNull(rentedParameter);

            return rentedParameter.Actor == actor;
        }

        // A set bound by a configure callback alone lives only for this call: it is rented
        // from the member's pool, performed, and returned once the Director's reply (and its
        // Out values) has been written into it, which the caller had no way to read anyway.
        internal async Task<string> PerformWithTransientParameters(string scriptForChk, string scriptForCmd,
            Action<Parameters> configure, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(scriptForChk);
            ArgumentNullException.ThrowIfNull(scriptForCmd);
            ArgumentNullException.ThrowIfNull(configure);

            using (var lease = actor.RentedParameters())
            {
                configure(lease.Parameters);
                return scriptForChk.Length == 0
                    ? await PerformCmd(scriptForCmd, lease.Parameters, DateTime.Now, DefaultIp, DefaultUser, ct)
                    : await PerformCheckThenCommand(scriptForChk, scriptForCmd, lease.Parameters, DateTime.Now, DefaultIp, DefaultUser, ct);
            }
        }

        internal const string DefaultIp = "0.0.0.0";
        internal const string DefaultUser = "Anonymous";

        // Installs a Reaction declared as a type for a StageManager, through the same
        // Reactions.DefineReaction an on-the-fly reaction uses.
        public StageManagerV2 Reacts<TReaction>() where TReaction : Reaction<StageManagerV2>, new()
        {
            return Reacts(new TReaction());
        }

        // ── Formatter API (V2-only, fluent) ─────────────────────────────────
        //
        // Install the formatter prototype for this Stage. Subsequent
        // PerformCmd/PerformQry/PerformCheckThenCommand calls render their
        // output via a per-Output instance of this prototype (CreateNew +
        // Reset lifecycle managed by the ExecutionOutput pool).
        //
        // Limitation (out-of-scope until later sign-off): when this Stage
        // is in Cast role and forwards a command to the Director over the
        // transport, the formatter context does NOT cross the wire. The
        // Director executes with its own formatter context. Each Stage
        // manages its own rendering format independently.

        public StageManagerV2 Formatter(IOutputFormatter prototype)
        {
            this.formatterPrototype = prototype;
            return this;
        }

        // ── Output target (push channel, Paper 9) ───────────────────────────
        //
        // Configure the transport sink a Reaction's Program.Emit projection is
        // pushed to. PerformCmd/PerformQry stay pull (the caller reads the
        // result). OutputTarget is assembly-agnostic — it lives at the
        // ActorHandler and is exposed identically on Performance, Ensemble and
        // StageManagerV2; this method just lets the StageManager assembly (a distributed,
        // decentralized swarm topology) set it. The assembly is a packaging/
        // topology decision, orthogonal to what the actor does — push vs pull is a
        // property of the destination, not of the assembly or of `print`. The push
        // renders TOON by default; pass a formatter to override. Pass a null sink
        // to revert to pull-only. Ephemeral channel; durable delivery is the
        // Outbox Reaction plane. The sink receives the immutable document, never
        // the pooled buffer.
        public StageManagerV2 OutputTarget(IOutputSink transport, IOutputFormatter format = null)
        {
            hook.SetOutputTarget(transport, format);
            return this;
        }

        // ── Tell transport (V2 surface, mirror of PerformanceV2) ────────────
        //
        // Plug the transport that carries this Stage's tells across a boundary. A
        // StageManagerV2 hosts an actor just like a Performance does (via StageManagerHook); the
        // Tell capability lives on that ActorHandler and is set here. This lets a
        // Stage's Reaction issue a `tell` in its Causation body — the replicating
        // node itself heralds the change to another actor, without a separate
        // Performance doing the emit.
        //
        // Single-assignment: the ActorHandler rejects swapping a live transport (it
        // would orphan in-flight tells), so call this once, before the first tell.
        //
        // Replication caveat: a StageManagerV2 is a REPLICATED actor (one Director, N
        // Casts). A Reaction that emits a `tell` must therefore be gated
        // `.DirectorOnly()`, so only the Director heralds — under `.Company()` every
        // replica would emit the same tell. The ack/verdict the Director journals
        // then replicates to the Casts like any other entry.
        public StageManagerV2 UseTellTransport(Puppeteer.Tell.ITransport transport)
        {
            if (transport == null) throw new ArgumentNullException(nameof(transport));
            hook.Transport = transport;
            return this;
        }

        // Install the authoring transpiler for this Stage (input-side mirror of
        // Formatter). Lowers a domain notation into a Puppeteer DSL command body
        // at author-time; only the transpiled body is journaled / forwarded,
        // never the transpiler. Default = Identity.
        public StageManagerV2 Transpiler(INotationTranspiler prototype)
        {
            this.transpilerPrototype = prototype ?? throw new ArgumentNullException(nameof(prototype));
            return this;
        }

        // Shadow of the base Logger to preserve StageManagerV2 in the fluent chain
        // (so it can be chained with V2-typed Formatter/ConfigureStorage).
        public new StageManagerV2 Logger(IPuppeteerLogger logger)
        {
            base.Logger(logger);
            return this;
        }

        public async Task<string> PerformCmd(string script, DateTime now, string ip, string user,
            CancellationToken ct = default)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            if (ip == null) throw new ArgumentNullException(nameof(ip));
            if (user == null) throw new ArgumentNullException(nameof(user));

            EnsureCanWrite();

            if (IsDirector)
            {
                using (FormatterContext.Push(formatterPrototype))
                {
                    // AsyncLocal flows into Task.Run worker thread.
                    return await Task.Run(() => ActAsDirector(() => hook.PerformCmd(script, now, ip, user)));
                }
            }
            else
            {
                var msg = new ForwardCommand(Id, Guid.NewGuid(), script, string.Empty,
                    now, ip, user);
                return await ForwardToDirector(msg, ct);
            }
        }

        public async Task<string> PerformCmd(string script, CancellationToken ct = default)
        {
            return await PerformCmd(script, DateTime.Now, DefaultIp, DefaultUser, ct);
        }

        public async Task<string> PerformCmd(string script, Parameters parameters, DateTime now, string ip, string user,
            CancellationToken ct = default)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            if (ip == null) throw new ArgumentNullException(nameof(ip));
            if (user == null) throw new ArgumentNullException(nameof(user));

            EnsureCanWrite();

            if (IsDirector)
            {
                using (FormatterContext.Push(formatterPrototype))
                {
                    return await Task.Run(() => ActAsDirector(() => hook.PerformCmd(script, parameters, now, ip, user)));
                }
            }
            else
            {
                string serializedParameters = parameters.SerializeForForwarding(dbType);
                var msg = new ForwardCommand(Id, Guid.NewGuid(), script, serializedParameters,
                    now, ip, user);
                return await ForwardToDirector(msg, parameters, ct);
            }
        }

        public async Task<string> PerformCheckThenCommand(string scriptForChk, string scriptForCmd,
            DateTime now, string ip, string user, CancellationToken ct = default)
        {
            if (scriptForChk == null) throw new ArgumentNullException(nameof(scriptForChk));
            if (scriptForCmd == null) throw new ArgumentNullException(nameof(scriptForCmd));
            if (ip == null) throw new ArgumentNullException(nameof(ip));
            if (user == null) throw new ArgumentNullException(nameof(user));

            EnsureCanWrite();

            if (IsDirector)
            {
                using (FormatterContext.Push(formatterPrototype))
                {
                    return await Task.Run(() => ActAsDirector(() => hook.PerformCheckThenCmd(scriptForChk, scriptForCmd, now, ip, user)));
                }
            }
            else
            {
                var msg = new ForwardCommand(Id, Guid.NewGuid(), scriptForChk, scriptForCmd,
                    string.Empty, now, ip, user);
                return await ForwardToDirector(msg, ct);
            }
        }

        public async Task<string> PerformCheckThenCommand(string scriptForChk, string scriptForCmd,
            Parameters parameters, DateTime now, string ip, string user, CancellationToken ct = default)
        {
            if (scriptForChk == null) throw new ArgumentNullException(nameof(scriptForChk));
            if (scriptForCmd == null) throw new ArgumentNullException(nameof(scriptForCmd));
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            if (ip == null) throw new ArgumentNullException(nameof(ip));
            if (user == null) throw new ArgumentNullException(nameof(user));

            EnsureCanWrite();

            if (IsDirector)
            {
                using (FormatterContext.Push(formatterPrototype))
                {
                    return await Task.Run(() => ActAsDirector(() => hook.PerformCheckThenCmd(scriptForChk, scriptForCmd, parameters, now, ip, user)));
                }
            }
            else
            {
                string serializedParameters = parameters.SerializeForForwarding(dbType);
                var msg = new ForwardCommand(Id, Guid.NewGuid(), scriptForChk, scriptForCmd,
                    serializedParameters, now, ip, user);
                return await ForwardToDirector(msg, parameters, ct);
            }
        }

        public string PerformQry(string script, Parameters parameters)
        {
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            using (FormatterContext.Push(formatterPrototype))
            {
                return hook.PerformQry(script, parameters);
            }
        }

        // ── Enact (capture a transpiled construction as the Action) ────────
        // The transpile runs locally at author-time; the transpiled body then
        // flows through the normal Director-executes / Cast-forwards path, so
        // the wire and the journal only ever see the lowered DSL. Identity
        // transpiler => the notation is already Puppeteer DSL, enacted verbatim.

        public Task<string> PerformEnact(string notation, CancellationToken ct = default)
        {
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            string body = transpilerPrototype.Transpile(notation);
            return PerformCmd(body, ct);
        }

        public Task<string> PerformEnact(string notation, DateTime now, string ip, string user,
            CancellationToken ct = default)
        {
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            string body = transpilerPrototype.Transpile(notation);
            return PerformCmd(body, now, ip, user, ct);
        }

        public Task<string> PerformCheckThenEnact(string check, string notation,
            DateTime now, string ip, string user, CancellationToken ct = default)
        {
            if (check == null) throw new ArgumentNullException(nameof(check));
            if (notation == null) throw new ArgumentNullException(nameof(notation));
            string body = transpilerPrototype.Transpile(notation);
            return PerformCheckThenCommand(check, body, now, ip, user, ct);
        }
    }
}
