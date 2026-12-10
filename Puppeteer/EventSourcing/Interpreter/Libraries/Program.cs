using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using Puppeteer.EventSourcing.Follower;

namespace Puppeteer.EventSourcing.Interpreter.Libraries
{

    internal class Program : AST
    {
        private readonly DomainLibraries libraries;
        private readonly SymbolTable symbolTable;
		// B.1c: no longer readonly — ReleaseStatements() nulls it once the
		// compiled lambda (_executable) is built, to free the resolved AST of
		// cached compiled Actions. See ReleaseStatements for the invariant.
		private List<Statement> statements;
		private bool statementsReleased;
		private bool cachedHasSingleTellStatement;
		private bool cachedContainsTell;
		private bool cachedContainsRemember;
		internal bool StatementsReleased => statementsReleased;

        private readonly bool programIsEval;
        internal Statement lastExecutedStatement;

        private List<Id> idAllReferences;
        private List<Id> idParameters;
		private List<Id> idDeclarations;
		private List<Id> externalDeclarationIds;

		private readonly int[] level;
        private readonly bool isQuery;
        private Parameters parameters;
		private ParameterSignature parameterSignature;
		private readonly bool isCheck;
		// True when this Program was produced by Parser.Rehydrate() — journal replay. That
		// path OVERLOADS isCheck to mean "don't need output" and re-parses ordinary COMMANDS
		// (which legitimately create/update globals). A genuine check parsed via Parser.Parse
		// leaves this false. Scope resolution keys the read-only-context rule off this so a
		// replayed command is never mistaken for a read-only check.
		private readonly bool isRehydrationReparse;

		internal DateTime Now { get; set; }
		internal long EntryId { get; set; }
        internal string Script { get;}
		internal bool IsCompiledMode { get; private set; } = false;

		// Set by the Parser while building the Program: true iff the parse created some
		// EvalStatement. ValidateStatically reads it instead of doing
		// Collect<EvalStatement>() (a full traversal of the
		// AST per entry). In the rehydration journal there is not a single Eval
		// (they were computed and replaced by text before persisting), so the
		// flag stays false and ValidateStatically takes the full validation path
		// without paying the two traversals.
		internal bool HasEval { get; set; } = false;

		// Lever 1 of the Now optimization: true iff the script references the SYSTEM
		// parameter Now (as Id 'Now'/'@Now'), or conservatively if HasEval (an Eval can
		// synthesize the reference at execution time and it is not visible to the static
		// Collect<Id>). The Parser computes it after the parse (with the statements present) and
		// it travels cached with the Program in the operations cache. The framework only injects
		// Now on each live Perform when this flag is true: operations that do not use the
		// clock pay neither the box nor the set of Now. The journal's OccurredAt comes from the
		// Perform's local 'now', not from the parameter, so omitting the injection does not affect it. Computing
		// by NAME cannot under-inject: 'Now' is a reserved name (not declarable), so
		// the only way to reference it is to write Now/@Now, which Collect<Id> does see.
		internal bool ReferencesNow { get; set; }

		// Set by the interpreted Execute() after each run: true iff the execution
		// emitted an EWI of a blocking severity (Error/Warning). The check-then-command
		// flow reads it right after ExecuteCheck to decide whether the command is
		// conditioned, instead of the old "any output ⇒ block" rule (which wrongly
		// treated an advisory Information/Message as a failure).
		internal bool LastCheckBlocked { get; private set; }

		// B.1: AST property + Expression<Func<AST>> compiled delegate. The
		// Program IS the AST root (Program : AST). The AstFactory delegate is
		// built from an Expression tree that captures this parsed instance and
		// is compiled JIT on first access — replays and Reactions read the
		// AST via the delegate, never re-parsing the script text. Singleton
		// is viable because the AST is treated as immutable post-parse:
		// pattern matches live in caches on the Reaction, not on the AST.
		// Journal storage keeps the raw script text for human legibility; the
		// AST is the canonical machine-readable form.
		internal AST AST => this;

		private Func<AST> astFactory;
		private System.Linq.Expressions.Expression<Func<AST>> astFactoryExpression;
		internal System.Linq.Expressions.Expression<Func<AST>> AstFactoryExpression
		{
			get
			{
				if (astFactoryExpression == null)
				{
					astFactoryExpression = System.Linq.Expressions.Expression.Lambda<Func<AST>>(
						System.Linq.Expressions.Expression.Constant(this, typeof(AST)));
				}
				return astFactoryExpression;
			}
		}
		internal Func<AST> AstFactory
		{
			get
			{
				if (astFactory == null)
				{
					astFactory = AstFactoryExpression.Compile();
				}
				return astFactory;
			}
		}

		// Shared ParameterExpressions for globals referenced from this script's
		// compiled lambda. AllocateGlobalStorageExpression caches one per name
		// here so that every Id occurrence of the same global variable points
		// at the *same* ParameterExpression instance — the LambdaCompiler
		// matches variables by identity, so distinct ParameterExpressions with
		// the same Name would still fail "referenced from scope, not defined".
		private readonly Dictionary<string, ParameterExpression> globalStorageByName =
			new Dictionary<string, ParameterExpression>(StringComparer.OrdinalIgnoreCase);
		internal Dictionary<string, ParameterExpression> GlobalStorageByName => globalStorageByName;

		internal Program(DomainLibraries libraries, string script, SymbolTable symbolTable, List<Statement> statements, int [] level, bool isQuery, bool isCheck, bool isRehydrationReparse = false)
        {
            this.libraries = libraries ?? throw new ArgumentNullException(nameof(libraries));
            this.Script = script;
			this.statements = statements;
            this.symbolTable = symbolTable;
            this.programIsEval = symbolTable.InEvalMode;//Check that the Eval source cannot be used with the perform query
            this.level = level;
            this.isQuery = isQuery;
            this.parameters = Parameters.EMPTY;
            this.isCheck = isCheck;
            this.isRehydrationReparse = isRehydrationReparse;
        }

        internal int Level
        {
            get
            {
                return level.Length;
            }
        }

        // True iff the program is *exactly* one statement and that statement is
        // a TellStatement subclass. Plan 6 of the Tell primitive roadmap uses
        // this to gate ack-side pair elision: only single-tell entries are
        // safe to MarkAsSkip when the matching ack arrives, because the
        // elision API is entry-coarse and eliding a multi-statement entry
        // would discard non-tell siblings as collateral damage.
        internal bool HasSingleTellStatement
        {
            get
            {
                // B.1c: after ReleaseStatements the AST is gone; the bool was
                // snapshotted at release time (tell-elision runs on every
                // execution, including post-release compiled re-invocations).
                if (statementsReleased) return cachedHasSingleTellStatement;
                return statements.Count == 1 && statements[0] is TellStatement;
            }
        }

        // True iff the program contains any TellStatement (at any position).
        // A `tell` has no compiled-mode lowering, so AdjustCompilationMode uses
        // this to force the WHOLE program to interpreted execution. A tell-bearing
        // program is therefore never compiled and never released, so the live
        // scan below always has statements to read; the cached value only ever
        // backs released (compiled, tell-free) programs, where it is false.
        internal bool ContainsTell
        {
            get
            {
                if (statementsReleased) return cachedContainsTell;
                return ComputeContainsTell();
            }
        }

        private bool ComputeContainsTell()
        {
            if (statements == null) return false;
            // The framework-emitted tell sentences (ack / unacknowledged) are always
            // a single top-level statement, so a direct scan detects them.
            for (int i = 0; i < statements.Count; i++)
            {
                if (statements[i] is TellStatement) return true;
            }
            // A user-authored `tell` (AssertiveTellStatement) can be nested inside an
            // if/foreach block. A nested tell has no
            // compiled-mode lowering either, so it must force the WHOLE program
            // interpreted — a nested tell that slipped through would compile and trip
            // the compiled-execution invariant in TellStatement.ExecuteExpression.
            // Walk the AST to find it at any depth. (Collect matches by exact type;
            // the abstract TellStatement is never a node's concrete type, so the
            // concrete AssertiveTellStatement — the only user-authorable, nestable
            // tell — is the node to seek.)
            // A `tells to` declaration is nestable too (it is normally written inside an
            // upgrade), and it has no compiled lowering either.
            return Collect<AssertiveTellStatement>().Any() || Collect<TellsToStatement>().Any();
        }

        // True iff the program contains a `remember` (arming or the framework's
        // `remember settled` sentence) at any depth. Like a tell, a remember has no
        // compiled-mode lowering — its Execute hands the ActorHandler an Appointment
        // through the SymbolTable — so AdjustCompilationMode forces the WHOLE program
        // interpreted. A remember-bearing program is therefore never released; the
        // cached value only ever backs released programs, where it is false.
        internal bool ContainsRemember
        {
            get
            {
                if (statementsReleased) return cachedContainsRemember;
                return ComputeContainsRemember();
            }
        }

        private bool ComputeContainsRemember()
        {
            if (statements == null) return false;
            return Collect<RememberStatement>().Any() || Collect<RememberSettledStatement>().Any();
        }

        internal bool IsQuery
        {
            get
            {
                return isQuery;
            }
        }

        internal bool IsCheck
        {
            get
            {
                return isCheck;
            }
        }

        internal bool IsRehydrationReparse
        {
            get
            {
                return isRehydrationReparse;
            }
        }

        internal Parameters Parameters
        {
            get
            {
                return parameters;
            }
            set
            {
                this.parameters = value;
            }
        }

		internal List<Id> ExternalDeclarations
		{
			get 
			{
				if (externalDeclarationIds == null)
					return new List<Id>();
				return externalDeclarationIds;
			}
			set 
			{
				if (value == null) throw new LanguageException("External declarations can not be null");

				externalDeclarationIds = value;
			}
		}

		internal string GetCommandErrorLine ()
        {
            return lastExecutedStatement == null ? "" : lastExecutedStatement.ToString();
        }

		internal void AdjustCompilationMode(bool useInterpretedMode, CompilationModePolicy compilationMode)
		{
			switch (compilationMode)
			{
				case CompilationModePolicy.Automatic:
					if (IsCompiledMode) throw new LanguageException("The Program is already in compiled execution mode.");

					// A `tell` or `remember` has no compiled-mode lowering, so a
					// program carrying either runs interpreted. This is per-program; the
					// actor's other programs keep compiling — no global
					// interpreted regression.
					IsCompiledMode = !useInterpretedMode && !ContainsTell && !ContainsRemember;
					break;
				case CompilationModePolicy.AlwaysCompiled:
					// Even under an explicit AlwaysCompiled policy a `tell`/`remember`
					// cannot be compiled; fall back to interpreted for that program.
					// AlwaysCompiled exists only to pin unit-test execution mode.
					IsCompiledMode = !ContainsTell && !ContainsRemember;
					break;
				case CompilationModePolicy.AlwaysInterpreted:
					IsCompiledMode = false;
					break;
				default:
					throw new LanguageException($"Compilation mode policy '{compilationMode}' is not recognized.");
			}
		}

		// Guards the one-time build of _executable. A compiled Program is published to the
		// shared cachedQueries BEFORE its lambda is built, and queries/emits/checks run under
		// a READ lock (concurrent). Without this guard two concurrent first-executions of the
		// same freshly-cached Program would both enter ProgramExpression() and the second
		// AllocateStorageExpression would throw ("Storage ... already been generated"), because
		// building mutates shared Id state. The lock is contended ONLY during that one-time
		// build; once _executable is set every execution takes the lock-free fast path.
		private readonly object compileLock = new object();
		private volatile Func<Parameters, Output, string> _executable;
		internal string ExecuteExpression(Parameters parameters)
		{
			return ExecuteExpressionCapturing(parameters, capture: null);
		}

		internal void ExecuteExpressionInto(Parameters parameters, RentedOutput capture)
		{
			ArgumentNullException.ThrowIfNull(capture);
			ExecuteExpressionCapturing(parameters, capture);
		}

		private string ExecuteExpressionCapturing(Parameters parameters, RentedOutput capture)
		{
			// The builder resolved (and bound this call's parameters) via SolveReferences,
			// so it skips the SolveParameters below.
			bool builtByThisCall = _executable == null && Build(parameters);

			// Every caller that did NOT build (lock-free fast path, or one that waited and
			// found the lambda already built) rebinds ITS parameters for this invocation.
			// Safe to run outside the lock: no build is in flight once _executable is set.
			if (!builtByThisCall)
			{
				this.SolveParameters(parameters);
			}

			var output = (symbolTable.RecoveringState) ? Output.RentWithoutOutput() : Output.RentWithOutput();
			string result;
			if (capture != null) output.InstallCapture(capture);
			try
			{
				result = _executable(parameters, output);
			}
			finally
			{
				output.ReleaseCapture();
			}

			Output.Return(output);
			parameters.Clear();

			return result;
		}

		// Resolves, statically validates and compiles a compiled Program once. Returns true
		// for the call that built it. A command calls it before it reserves an entry id, so
		// a body the validation refuses journals nothing, as an interpreted one does.
		internal bool Build(Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(parameters);
			if (_executable != null) return false;

			lock (compileLock)
			{
				// Double-checked: a concurrent caller may have built it while we waited.
				if (_executable != null) return false;

				// A program that cannot be resolved or built fails the same way for every
				// input, unlike one that faults while running on an input.
				try
				{
					this.SolveReferences(parameters, withStaticValidation: true);

					var programExpression = this.ProgramExpression();
					var sw = LabInstrumentation.OnCompileElapsedTicks != null ? System.Diagnostics.Stopwatch.StartNew() : null;
					_executable = programExpression.Compile();
					if (sw != null) { sw.Stop(); LabInstrumentation.OnCompileElapsedTicks(sw.ElapsedTicks); }
				}
				catch (Exception buildFault)
				{
					ReactionDefinitionFault.Mark(buildFault);
					throw;
				}

				this.idParameters = null;
				return true;
			}
		}

		// B.1c: drop the resolved AST of a compiled Program once its lambda is
		// built. Memory win for the unbounded actionCommands cache: each cached
		// compiled Action retains a full resolved AST (fat Id nodes with
		// ForcedType / parameter / symbol / storage-expression refs) that is
		// dead weight after compilation — execution runs through _executable,
		// the journal needs only Script + Parameters (both retained), and the
		// canonical text is preserved in builderStr.
		//
		// Invariant: release ONLY when IsCompiledMode && _executable != null.
		// Interpreted Programs (V1 scripts) run Execute() which walks statements
		// on EVERY invocation, so they must keep it — but interpreted Programs
		// are never cached in actionCommands (they are ephemeral per-event), so
		// this gate effectively targets V2 Actions and promoted Actions.
		//
		// Pattern matching is unaffected: Reactions re-parse entry.Script into
		// their own per-Reaction Program copy (Reaction.SolveActionReferences),
		// never touching this instance's statements.
		internal void ReleaseStatements(DatabaseType databaseType)
		{
			if (statementsReleased) return;
			if (!IsCompiledMode || _executable == null) return;
			if (statements == null) return;

			// Warm the canonical-text cache before dropping the AST it renders from.
			_ = ConvertToString(databaseType);
			// Preserve the cheap shape queries that must outlive the AST. (A
			// tell-bearing program is forced interpreted and never reaches here, so
			// cachedContainsTell is only ever snapshotted false — but keep it honest.)
			cachedHasSingleTellStatement = statements.Count == 1 && statements[0] is TellStatement;
			cachedContainsTell = ComputeContainsTell();
			// Same reasoning as the tell: a remember-bearing program is forced interpreted
			// and never reaches here, so this only ever snapshots false — kept honest.
			cachedContainsRemember = ComputeContainsRemember();

			// Drop the Statement tree and the all-references list. idDeclarations
			// is kept (small, and Declarations may be queried) — the bulk freed
			// is the Statement nodes plus the Ids reachable only via idAllReferences.
			statements = null;
			idAllReferences = null;
			statementsReleased = true;
		}

		internal Expression<Func<Parameters, Output, string>> ProgramExpression()
		{
			var parametersParam = Expression.Parameter(typeof(Parameters), "_$_context_parameters");
			var outputParam = Expression.Parameter(typeof(Output), "_$_context_output");

			List<Expression> cmds = new List<Expression>();

			Expression inicializar = Expression.Call(
				outputParam,
				typeof(Output).GetMethod(nameof(Output.Clear), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, Array.Empty<Type>())
			);

			cmds.Add(inicializar);

			var referencedParams = this.idParameters
				.Select(id => id.Parameter)
				.Distinct();

			var referencedParamsAndGlobalVarDeclationsExp = new List<ParameterExpression>();
			foreach (Parameter referencedParameter in referencedParams)
			{
				referencedParamsAndGlobalVarDeclationsExp.Add(referencedParameter.ParameterDeclarationExpression(parametersParam));
				cmds.Add(referencedParameter.ParameterInitializationExpression());
			}

			foreach (Statement source in statements)
			{
				// A `keep` in the body of an upgrade is visible after the body, and the body
				// does not run once its upgrade is applied. Its storage is therefore bound
				// here, before the upgrade, so the statements that follow find the slot
				// whether or not the body runs on this perform.
				if (source is UpgradeStatement upgrade)
				{
					foreach (NewInstanceStatement keep in upgrade.Collect<NewInstanceStatement>())
					{
						if (keep.IsKeep && keep.TryGetDeclaredVariable(out Id keptId) && keptId.LValueStorageExpression == null)
						{
							cmds.Add(keptId.AllocateStorageExpression(parametersParam, useLValueReference: true));
						}
					}
				}

				// A DIRECT top-level local (a `var` at the top level) needs its VariableSymbol
				// storage declared and initialized in this lambda's block, mirroring
				// BlockStatement; a block-local is self-contained inside its own
				// BlockStatement.ExecuteExpression.
				if (source is NewInstanceStatement topLevelAssignment
					&& topLevelAssignment.TryGetDeclaredVariable(out Id lValueId)
					&& lValueId.IsLocalVariable)
				{
					cmds.Add(topLevelAssignment.AllocateLocalStorageExpression(parametersParam));
					ParameterExpression localStorage = (ParameterExpression)topLevelAssignment.LocalStorageExpression;
					if (localStorage != null) referencedParamsAndGlobalVarDeclationsExp.Add(localStorage);
				}

				cmds.Add(source.ExecuteExpression(parametersParam, outputParam));
			}

			foreach (var id in this.idParameters)
			{
				id.ReleaseLocalParameter();
			}

			var referencedGlobalVars = this.idAllReferences
				.Where(id => id.IsGlobalVariable && id.LValueStorageExpression != null)
				.GroupBy(id => id.Name, StringComparer.OrdinalIgnoreCase)
				.Select(g => g.First());

			foreach (Id referencedGlobal in referencedGlobalVars)
			{
				referencedParamsAndGlobalVarDeclationsExp.Add((ParameterExpression) referencedGlobal.LValueStorageExpression);
			}

			Expression finalizar = Expression.Call(
				outputParam,
				typeof(Output).GetMethod(nameof(Output.Finish), BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, Array.Empty<Type>())
			);
			cmds.Add(finalizar);

			Expression toStr = Expression.Call(
				outputParam,
				typeof(Output).GetMethod(nameof(Output.Materialize), BindingFlags.Instance | BindingFlags.NonPublic, Array.Empty<Type>())
			);
			cmds.Add(toStr);

			BlockExpression blockExpr = Expression.Block(
				referencedParamsAndGlobalVarDeclationsExp,
				cmds
			);

			var lambda = Expression.Lambda<Func<Parameters, Output, string>>(blockExpr, parametersParam, outputParam);

			return lambda;
		}

		private string Execute(bool clearParameters, RentedOutput capture = null)
        {
			// A replay path that performs without rebinding first (the serial follower).
			if (resolvesReferencesOnFirstUse) ResolvePendingReferences(parameters);
			ExecutionOutput output = (symbolTable.RecoveringState) ? ExecutionOutput.RentWithoutOutput() : ExecutionOutput.RentWithOutput();
			output.Clear();
            foreach (Statement source in statements)
            {
                this.lastExecutedStatement = source;
                source.Execute(output);
            }
            output.Finish();
            string result;
            if (capture == null)
            {
                result = output.ToString();
            }
            else
            {
                output.PrintBuffer.InstallCapture(capture);
                try
                {
                    result = output.PrintBuffer.Materialize();
                }
                finally
                {
                    output.PrintBuffer.ReleaseCapture();
                }
            }
			// Capture BEFORE Return (which clears the buffers): only Error/Warning
			// EWIs condition the command; an Information/Message does not.
			LastCheckBlocked = output.HasBlockingEWI();

			ExecutionOutput.Return(output);
			if (clearParameters || output.HasEWIS())
			{
				parameters.Clear();
            }

            return result;
        }

		internal string Execute()
        {
            return Execute(clearParameters: true);
        }

		internal void ExecuteInto(RentedOutput capture)
        {
            ArgumentNullException.ThrowIfNull(capture);
            Execute(clearParameters: true, capture);
        }

        private string ExecuteEval()
        {
            return Execute(false);
        }

        // A check honors the SAME compilation mode as a command/query: it runs through the
        // compiled lambda when IsCompiledMode, interpreted otherwise. Historically a check
        // always ran interpreted here because the command-gating signal LastCheckBlocked was
        // only computed by the interpreted Execute(); the compiled branch below wires it
        // (reading Output.HasBlockingEWI before the Output returns to the pool). Unlike
        // ExecuteExpression, a check does NOT clear parameters afterwards — the two-phase
        // check-then-command lifecycle (ActorHandler.PerformCheckThenCmd) owns parameter state.
        //
        // The blocking verdict is returned per call. A compiled check is a cached Program shared
        // by every concurrent reader, so a verdict kept on the instance could be overwritten by
        // another reader's run before this caller read it, letting one call's command be skipped
        // (or attempted) on another call's verdict. The interpreted branch keeps per-instance
        // state by design and is only run by one caller at a time (see ActorHandler.PerformChk).
        internal string ExecuteCheck(Parameters parameters, out bool blocked)
        {
            if (IsCompiledMode)
            {
                return ExecuteCheckCompiled(parameters, out blocked);
            }
            string result = Execute(false);
            blocked = LastCheckBlocked;
            return result;
        }

        private string ExecuteCheckCompiled(Parameters parameters, out bool blocked)
        {
            // Same compile-once guard as ExecuteExpression: checks run under a READ lock, so
            // the one-time build of the shared cached Program's lambda must be serialized.
            bool builtByThisCall = false;
            if (_executable == null)
            {
                lock (compileLock)
                {
                    if (_executable == null)
                    {
                        this.SolveReferences(parameters, withStaticValidation: true);
                        var programExpression = this.ProgramExpression();
                        var sw = LabInstrumentation.OnCompileElapsedTicks != null ? System.Diagnostics.Stopwatch.StartNew() : null;
                        _executable = programExpression.Compile();
                        if (sw != null) { sw.Stop(); LabInstrumentation.OnCompileElapsedTicks(sw.ElapsedTicks); }
                        this.idParameters = null;
                        builtByThisCall = true;
                    }
                }
            }

            if (!builtByThisCall)
            {
                this.SolveParameters(parameters);
            }

            var output = (symbolTable.RecoveringState) ? Output.RentWithoutOutput() : Output.RentWithOutput();
            string result = _executable(parameters, output);
            // The command-gating signal the interpreted Execute captures at its tail: only
            // Error/Warning EWIs condition the command. Read BEFORE returning to the pool.
            blocked = output.HasBlockingEWI();
            Output.Return(output);
            // Deliberately NO parameters.Clear() (see ExecuteCheck comment).
            return result;
        }

        internal void LoadArguments(Parameters arguments, bool recomputeEvalParameters = true)
        {
			if (!this.IsCompiledMode || _executable == null)
			{
				this.parameters = arguments;
			}

			// Eval parameters are computed transactionally at COMMAND time and their result
			// is journaled with the invocation. Recomputing them means EXECUTING the eval
			// expression (e.g. `company.Sales.DomainFrom(host)`) — which is correct at command
			// time but WRONG on a replay/observer that only carries the arguments blob and a
			// type-seeded (value-less) symbol table: the expression dereferences a null global
			// and throws. When recomputeEvalParameters is false (the Reaction matcher path),
			// keep the journaled value already loaded into `arguments` instead of re-executing.
			if (!recomputeEvalParameters) return;

			foreach (var argument in arguments)
            {
                if (argument.ParameterModifier == Parameter.Eval)
                {
                    var resultEval = EvaluateEvalParameters(argument, arguments);
                    argument.Value = resultEval;
                }
            }
        }


		private Dictionary<string, (string EvalScript, Func<Parameters, Output, string> Executable)> _executableEvalParameter = new Dictionary<string, (string, Func<Parameters, Output, string>)>();

		// `this.parameters` is used here for the SHAPE only — the slot names and declared types the
		// sub-program resolves against. Which INSTANCE it reads and writes is decided per call, by
		// the Parameters handed to the compiled delegate; see EvaluateEvalParameters.
		private Program CreateEvalProgram(Parameter parameter)
		{
			Parser parser = new Parser(this.libraries, this.symbolTable);
			parser.SetSource(parameter.EvalScript);
			var evalProgram = parser.Parse(isQuery: false, isCheck: false);
			evalProgram.SetContextInfo();
			evalProgram.AdjustCompilationMode(useInterpretedMode: false, CompilationModePolicy.Automatic);
			evalProgram.Parameters = this.parameters;
			evalProgram.SolveReferences(this.parameters, withStaticValidation: true);
			parameter.Program = evalProgram;
			parameter.Program.Parameters = this.parameters;
			return evalProgram;
		}

		// The eval sub-program is a `<name> = (<type>)(<expression>);` assignment INTO the parameter
		// slot: running it IS how the value is computed, and reading that slot back is how it is
		// retrieved. Both halves therefore have to name the SAME instance, and it must be the
		// CALLER's set — the one the body binds its parameters from and the one ArgumentsAsString
		// journals. So the compiled sub-program is executed against `arguments`, never against
		// `this.parameters`.
		//
		// `this.parameters` is the caller's set only while the Program has not compiled yet
		// (LoadArguments rebinds it under exactly that condition). A rehydrated Action is compiled
		// while REPLAYING its journaled invocations, so from the first live invocation onward
		// `this.parameters` is the Action's own header-built set and `arguments` is the caller's —
		// two different instances, permanently. Executing against the former deposited the
		// computed value there while the caller's slot stayed null: the body bound default(T) and
		// the invocation was journaled with the '?' null marker in a non-nullable slot, a row the
		// reader cannot accept and which permissive rehydration then drops from rebuilt state. A
		// sibling parameter READ by the expression came from that stale set for the same reason.
		private object EvaluateEvalParameters(Parameter parameter, Parameters arguments)
		{
			ArgumentNullException.ThrowIfNull(arguments);

			var evalScript = parameter.EvalScript;
			if (!_executableEvalParameter.TryGetValue(parameter.Name, out var evalParameterCacheEntry) || evalParameterCacheEntry.EvalScript != evalScript)
			{
				Program evalProgram = CreateEvalProgram(parameter);
				var programExpression = parameter.Program.ProgramExpression();
				var swEval = LabInstrumentation.OnEvalCompileElapsedTicks != null ? System.Diagnostics.Stopwatch.StartNew() : null;
				var executable = programExpression.Compile();
				if (swEval != null) { swEval.Stop(); LabInstrumentation.OnEvalCompileElapsedTicks(swEval.ElapsedTicks); }
				evalParameterCacheEntry = (evalScript, executable);
				_executableEvalParameter[parameter.Name] = evalParameterCacheEntry;
				parameter.Program.idParameters = null;
			}
			var output = Output.RentWithoutOutput();
			evalParameterCacheEntry.Executable(arguments, output);
			Output.Return(output);

			return parameter.GetValue();
		}

        private string builderStr = null;
        internal string ConvertToString(DatabaseType databaseType)
        {
            if (builderStr != null) return builderStr;

            StringBuilder builder = new StringBuilder();
            foreach (Statement source in statements)
            {
                source.Write(builder, 0, databaseType);
            }
            builderStr = builder.ToString();
            return builderStr;
        }


        // ConvertToString caches builderStr on the first call. ActorHandler
        // invokes that first render in PrepareCommand, BEFORE Perform — for a
        // program with Eval that render is the LITERAL form `Eval(<expr>);` because
        // EvalStatement.forDairy is still null. After executing (when each executed
        // Eval has populated its forDairy with the evaluated assignment), ActorHandler
        // invalidates this cache to re-render the EVALUATED form and journal it
        // (determinism on replay). Only used in the Eval path (HasEval).
        internal void InvalidateDairyRenderCache()
        {
            builderStr = null;
        }

        internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
        {
            foreach (Statement source in statements)
            {
                source.PreparePatternMatching(patternAst, ref position);
            }
        }

        internal PatternMatcher CreatePatternMatcher(ActorHandler.ConcurrentParametersPool parametersPool)
        {
            ArgumentNullException.ThrowIfNull(parametersPool);

            return new PatternMatcher(this, parametersPool);
        }

        internal override void Visit(ASTVisitor v)
        {
            if (this.GetType() == v.Target)
            {
                v.OnVisit(this);
            }
            foreach (Statement source in statements)
            {
                source.Visit(v);
            }
        }

		internal void SolveReferences(Parameters initialParameterSet, bool withStaticValidation)
		{
			if (initialParameterSet == null) throw new ArgumentNullException(nameof(initialParameterSet));
			if (!withStaticValidation && this.parameterSignature != null) throw new LanguageException("The program references have already been resolved; they cannot be resolved again.");

			var solver = new ReferencesSolver(this, initialParameterSet);
			solver.SolveIdReferences();
			if (withStaticValidation) ValidateStatically();
			this.parameterSignature = solver.ParameterSignature();
			this.idAllReferences = solver.IdAllReferences().ToList();
			this.idParameters = solver.IdsParameter().ToList();
			this.idDeclarations = solver.IdDeclarations().ToList();
		}

		// The declaration contract of this script, computed once from its text (it does not
		// depend on puppet memory) and kept after a compiled Program releases its statements:
		//   keepDeclarations    every `keep`, with the label of the upgrade that holds it;
		//   namesWrittenOutside every name a plain assignment writes that no declaration of
		//                       this script introduces, so it must be a slot of puppet memory
		//                       or an @parameter when the script runs.
		private List<(string Name, string UpgradeName)> keepDeclarations;
		private List<string> namesWrittenOutside;

		// Checks the declarations of the script against each other: a name is declared once
		// per scope chain, a slot of puppet memory and a local never share a name within one
		// script, a local never shadows another local, and a plain assignment never precedes
		// the declaration that introduces its name. None of this depends on puppet memory, so
		// it runs at parse time, replay included.
		internal void ValidateDeclarationsStatically()
		{
			var assignments = this.Collect<NewInstanceStatement>().Where(x => x.LValue is Id).ToList();
			var declarations = assignments.Where(x => x.Kind != DeclarationKind.Assignment).ToList();
			var loopVariables = this.Collect<ForEachStatement>()
				.SelectMany(x => new[] { x.Variable, x.IndexVariable })
				.Where(x => x != null)
				.ToList();

			var keeps = new List<(string Name, string UpgradeName)>();
			for (int i = 0; i < declarations.Count; i++)
			{
				NewInstanceStatement declaration = declarations[i];
				Id declared = (Id)declaration.LValue;
				if (declaration.IsKeep) keeps.Add((declared.Name, declaration.EnclosingUpgradeName));

				for (int j = 0; j < i; j++)
				{
					NewInstanceStatement earlier = declarations[j];
					Id earlierDeclared = (Id)earlier.LValue;
					if (!string.Equals(earlierDeclared.Name, declared.Name, StringComparison.OrdinalIgnoreCase)) continue;

					if (earlier.IsKeep && declaration.IsKeep)
					{
						throw new LanguageException($"'keep {declared.Name}' is declared twice in the same script.");
					}
					if (earlier.IsKeep != declaration.IsKeep)
					{
						throw new LanguageException($"'{declared.Name}' is declared both with 'keep' and with 'var' in the same script; a slot of puppet memory and a local of the same script cannot share a name.");
					}
					if (SharesScopeChain(earlierDeclared, declared))
					{
						throw new LanguageException($"'var {declared.Name}' is already declared in this scope or in an enclosing one; a local cannot shadow another local of the same script.");
					}
				}

				if (declaration.IsVar)
				{
					foreach (Id loopVariable in loopVariables)
					{
						if (string.Equals(loopVariable.Name, declared.Name, StringComparison.OrdinalIgnoreCase) && SharesScopeChain(loopVariable, declared))
						{
							throw new LanguageException($"'var {declared.Name}' shadows the loop variable '{loopVariable.Name}'; a local cannot shadow another local of the same script.");
						}
					}
				}
			}

			var outside = new List<string>();
			for (int i = 0; i < assignments.Count; i++)
			{
				NewInstanceStatement assignment = assignments[i];
				if (assignment.Kind != DeclarationKind.Assignment) continue;
				Id target = (Id)assignment.LValue;

				bool bound = loopVariables.Any(v => string.Equals(v.Name, target.Name, StringComparison.OrdinalIgnoreCase) && v.IsReferencedBy(target));
				for (int j = 0; j < assignments.Count && !bound; j++)
				{
					NewInstanceStatement candidate = assignments[j];
					if (candidate.Kind == DeclarationKind.Assignment) continue;
					Id declared = (Id)candidate.LValue;
					if (!declared.IsReferencedBy(target)) continue;
					if (j > i)
					{
						throw new LanguageException($"'{target.Name}' is assigned before its declaration '{(candidate.IsKeep ? "keep" : "var")} {target.Name}' in the same script.");
					}
					bound = true;
				}
				if (!bound && !outside.Contains(target.Name, StringComparer.OrdinalIgnoreCase)) outside.Add(target.Name);
			}

			this.keepDeclarations = keeps;
			this.namesWrittenOutside = outside;
		}

		private static bool SharesScopeChain(Id one, Id other)
		{
			return one.IsReferencedBy(other) || other.IsReferencedBy(one);
		}

		// True when a `var` or a loop variable of this script introduces the name `target`
		// writes, so the write lands in a local whatever puppet memory holds under that name.
		internal bool DeclaresLocalFor(Id target)
		{
			ArgumentNullException.ThrowIfNull(target);
			foreach (NewInstanceStatement assignment in this.Collect<NewInstanceStatement>())
			{
				if (!assignment.IsVar) continue;
				Id declared = (Id)assignment.LValue;
				if (declared == target || declared.IsReferencedBy(target)) return true;
			}
			foreach (ForEachStatement loop in this.Collect<ForEachStatement>())
			{
				if (loop.Variable != null && (loop.Variable == target || loop.Variable.IsReferencedBy(target))) return true;
				if (loop.IndexVariable != null && (loop.IndexVariable == target || loop.IndexVariable.IsReferencedBy(target))) return true;
			}
			return false;
		}

		// Checks the declaration contract against puppet memory right before a perform runs,
		// so a refused script changes nothing: a `keep` must not find its slot already in
		// memory (unless it sits in an upgrade already applied, whose body will not run), and
		// a plain assignment to a name no declaration of the script introduces must write a
		// slot that memory already holds, or an @parameter. Replay is exempt: the journal only
		// holds scripts that passed this check when they were performed.
		internal void ValidateDeclarationsAgainstPuppetMemory(Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(parameters);
			if (symbolTable.RecoveringState || IsRehydrationReparse || ReplayResolutionScope.Active) return;
			if (keepDeclarations == null) throw new LanguageException("The declarations of the program were not validated when it was parsed.");

			foreach (var keep in keepDeclarations)
			{
				if (!symbolTable.HasVariable(keep.Name)) continue;
				if (keep.UpgradeName != null && symbolTable.IsUpgradeApplied(keep.UpgradeName)) continue;
				throw NewInstanceStatement.KeepOfExistingSlot(keep.Name);
			}
			foreach (string name in namesWrittenOutside)
			{
				if (parameters.ContainsParameter(name)) continue;
				// An Eval body writes the names the script that holds it declared.
				if (ExternalDeclarations.Any(declared => string.Equals(declared.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
				if (symbolTable.HasVariable(name)) continue;
				throw NewInstanceStatement.NotDeclared(name);
			}
		}

		// Set on an interpreted Action rebuilt from a journaled Define: it resolves its
		// references when it is first used rather than when the Define is read, because
		// the entries that precede the Define in the journal may not have been applied yet.
		private bool resolvesReferencesOnFirstUse;

		internal void ResolveReferencesOnFirstUse()
		{
			if (IsCompiledMode) throw new LanguageException("A compiled Program resolves its references when it is built.");
			if (this.parameterSignature != null) throw new LanguageException("The program references have already been resolved; they cannot be resolved again.");
			resolvesReferencesOnFirstUse = true;
		}

		private void ResolvePendingReferences(Parameters parameters)
		{
			if (!resolvesReferencesOnFirstUse) return;
			resolvesReferencesOnFirstUse = false;
			SolveReferences(parameters, withStaticValidation: false);
		}

        internal void SolveParameters(Parameters parameters)
        {
			ArgumentNullException.ThrowIfNull(parameters);
			ResolvePendingReferences(parameters);
			if (this.parameterSignature != null && ! this.parameterSignature.IsCompatible(parameters))
			{
				throw new LanguageException("The provided parameters are not compatible with the Program's parameter signature.");
			}
			if (!IsCompiledMode && this.idParameters != null)
			{
				foreach (var id in this.idParameters)
				{
					if (parameters.ContainsParameter(id.Name) && id.Parameter != null)
					{
						id.DeclareAsLocalParameter(parameters[id.Name]);
					}
					else
					{
						throw new LanguageException($"Parameter '{id.Name}' was not provided.");
					}
				}
			}
		}

		internal void ValidateStatically()
		{
			bool hasEvals = this.HasEval;
			if (! hasEvals)
			{
				foreach (var source in this.statements)
				{
					source.ValidateStatically();
				}
			}
			else
			{
				// Best-effort: when there is Eval we omit the full static validation
				// (the identifiers synthesized by Eval are not known at resolve time), but
				// we propagate the declared type of each global assigned via NewInstanceStatement
				// whose rValue.ComputeType() resolves without touching the Eval path. Without this, the
				// Id.ForcedType setter never runs for an assignment like `g = Base(obj);` and
				// SymbolTable.Entry("g").type stays null when this entry's resolver task finishes.
				// If a later journal entry references that global as an RValue,
				// the resolver cannot assign it ForcedType (the resolution requires
				// symbol.type != null) and the static validation of the later entry falls into
				// DotAccess.ComputeCallExpressionType with instanceClass==null. The production
				// symptom is the resolver task logging NRE/LanguageException for each entry
				// dependent on the global.
				foreach (var statement in this.statements.OfType<NewInstanceStatement>())
				{
					if (statement.LValue is Id id && id.IsOriginalLValueDeclaration && id.ForcedType == null)
					{
						Type t;
						try { t = statement.RValue.ComputeType(); }
						catch { t = null; }
						if (t != null) id.ForcedType = t;
					}
				}
			}
		}


        internal void SetContextInfo()
        {
			foreach (var source in this.statements)
			{
				source.PropagateProgram(this);
			}
		}

		// Lever 1 of the Now optimization: scans the program's Ids only once (at
		// parse-time, statements present) looking for a reference to the SYSTEM parameter
		// Now. Reuses the same Collect<Id> that ReferencesSolver uses as the canonical view of
		// all ids, so it is as complete as the reference resolution. Normalizes
		// the '@' alias ('@Now' is an alias of 'Now') by span without allocating. The caller
		// (Parser) combines it with HasEval for the conservative case.
		internal bool ScriptReferencesSystemNow()
		{
			foreach (Id id in this.Collect<Id>())
			{
				ReadOnlySpan<char> name = id.Name.AsSpan();
				if (name.Length > 0 && name[0] == '@') name = name.Slice(1);
				if (name.Equals(Parameters.SystemNowName.AsSpan(), StringComparison.OrdinalIgnoreCase))
				{
					return true;
				}
			}
			return false;
		}

        internal List<Id> Declarations
        {
            get
            {
				if (idDeclarations == null) 
					return new List<Id>();
                return idDeclarations;
            }
        }

        class ReferencesSolver
        {
            private readonly List<Id> allDeclarations;
            private readonly List<Id> localDeclarations;
            private readonly List<Id> allIds;
            private readonly HashSet<Id> parametersIds;
			// Every assigned Id that writes a slot of puppet memory (see the ctor).
			private readonly HashSet<Id> memoryIds = new HashSet<Id>();
			private readonly SymbolTable symbolTable;
			private readonly bool isQuery;
			private readonly bool isCheck;
			private readonly bool isRehydrationReparse;

			// A genuine read-only user context: a real PerformQuery or a real check. Such a
			// context touches no journal and has no global write surface, so its user scope
			// is local-only: a top-level assignment creates a LOCAL and a scope-0 global
			// create is unreachable — the same reason tell/upgrade are rejected there.
			// isCheck alone is NOT enough: journal replay OVERLOADS isCheck to mean "don't
			// need output" and re-parses ordinary COMMANDS (which DO create globals). Two
			// independent signals exclude every replay flavor:
			//   * isRehydrationReparse — the parse-time mark set by Parser.Rehydrate (covers a
			//     direct SolveReferences even when RecoveringState was never set);
			//   * RecoveringState — the runtime replay window, which also covers Eval bodies
			//     re-parsed at replay time (their reparse does not carry the parse-time mark).
			private bool IsReadOnlyUserContext =>
				(isQuery || isCheck) && !isRehydrationReparse && !symbolTable.RecoveringState;

			internal ReferencesSolver(Program program, Parameters initialParameterSet)
            {
				this.symbolTable = program.symbolTable;
				this.isQuery = program.IsQuery;
				this.isCheck = program.IsCheck;
				this.isRehydrationReparse = program.IsRehydrationReparse;

				if (isCheck && IsReadOnlyUserContext)
				{
					RejectGlobalAssignmentInCheck(program, initialParameterSet);
				}

				var assignmentStatements = program.Collect<NewInstanceStatement>()
					.Where(x => x.LValue is Id)
					.ToList();

				if (IsReadOnlyUserContext)
				{
					NewInstanceStatement keep = assignmentStatements.FirstOrDefault(x => x.IsKeep);
					if (keep != null) throw NewInstanceStatement.KeepInReadOnlyContext(((Id)keep.LValue).Name, isQuery ? "a query" : "a check");
				}

                var forVariables = program.Collect<ForEachStatement>().Where(x => x.Variable != null).Select(x => (Id)x.Variable).ToList();
                var forIndexVariables = program.Collect<ForEachStatement>()
                    .Where(x => x.IndexVariable != null)
                    .Select(x => (Id)x.IndexVariable).ToList();

				// The lifetime of every assigned name comes from its declaration, never from the
				// block it sits in: a `keep` (and a plain assignment bound to one) writes puppet
				// memory, a `var` or a loop variable (and a plain assignment bound to one) writes
				// a local. A plain assignment no declaration of the script binds writes a slot of
				// puppet memory; ValidateDeclarationsAgainstPuppetMemory has already refused it
				// before a live perform when no such slot exists, and replay only reads scripts
				// that passed that check.
				var lValuesFromAssignments = new List<Id>();
				foreach (NewInstanceStatement statement in assignmentStatements)
				{
					Id target = (Id)statement.LValue;
					switch (statement.Kind)
					{
						case DeclarationKind.Var:
							lValuesFromAssignments.Add(target);
							break;
						case DeclarationKind.Keep:
							memoryIds.Add(target);
							if (!symbolTable.HasVariable(target.Name)) lValuesFromAssignments.Add(target);
							break;
						default:
							Id binding = assignmentStatements
								.Where(x => x.Kind != DeclarationKind.Assignment)
								.Select(x => (Id)x.LValue)
								.Concat(forVariables)
								.Concat(forIndexVariables)
								.FirstOrDefault(declared => declared.IsReferencedBy(target));
							// An Eval body writes the names of the script that holds it: the
							// enclosing script's declarations arrive as ExternalDeclarations.
							Id external = binding == null
								? program.ExternalDeclarations.FirstOrDefault(declared => declared != target && declared.IsLValue && declared.IsReferencedBy(target))
								: null;
							if (external != null)
							{
								if (external.IsGlobalVariable) memoryIds.Add(target);
								if (!symbolTable.HasVariable(target.Name) || !external.IsGlobalVariable) lValuesFromAssignments.Add(target);
							}
							else if (binding == null)
							{
								memoryIds.Add(target);
								if (!symbolTable.HasVariable(target.Name)) lValuesFromAssignments.Add(target);
							}
							else if (memoryIds.Contains(binding) || IsKeepDeclaration(assignmentStatements, binding))
							{
								memoryIds.Add(target);
								if (!symbolTable.HasVariable(target.Name)) lValuesFromAssignments.Add(target);
							}
							else
							{
								lValuesFromAssignments.Add(target);
							}
							break;
					}
				}
                localDeclarations = lValuesFromAssignments
                    .Union(forVariables)
                    .Union(forIndexVariables)
                    .OrderBy(x => x.Level).ToList();
                allDeclarations = program.ExternalDeclarations.Count > 0 ? program.ExternalDeclarations.Union(localDeclarations).ToList() : localDeclarations;
                allIds = program.Collect<Id>().ToList();
				parametersIds = new HashSet<Id>();

				// First, process LValues that are parameters AND exist in the symbol table
				// (those that don't exist in the table will be processed in the allDeclarations loop)
				var parameterLValues = program.Collect<NewInstanceStatement>()
					.Where(x => x.LValue is Id)
					.Select(x => (Id)x.LValue)
					.Where(id => initialParameterSet.ContainsParameter(id.Name) && symbolTable.HasVariable(id.Name))
					.ToList();

				foreach (var paramLValue in parameterLValues)
				{
					paramLValue.Program = program;
					paramLValue.DeclareAsLocalParameter(initialParameterSet[paramLValue.Name]);
					paramLValue.MarkAsLValue();
					parametersIds.Add(paramLValue);
				}

				// Second, process LValues that write a slot puppet memory already holds
				var globalLValues = assignmentStatements
					.Select(x => (Id)x.LValue)
					.Where(id => memoryIds.Contains(id) && symbolTable.HasVariable(id.Name) && !initialParameterSet.ContainsParameter(id.Name))
					.ToList();

				foreach (var globalLValue in globalLValues)
				{
					globalLValue.Program = program;
					RejectGlobalDeclarationInQuery(globalLValue);
					globalLValue.DeclareAsGlobalVariable();
					globalLValue.MarkAsLValue();
					var symbol = symbolTable.Entry(globalLValue.Name);
					if (symbol != null && symbol.type != null)
					{
						globalLValue.ForcedType = symbol.type;
					}
				}

				var programLevel = program.Level;
                foreach (var id in allDeclarations)
                {
					id.Program = program;
					if (initialParameterSet.ContainsParameter(id.Name))
                    {
						parametersIds.Add(id);
						id.DeclareAsLocalParameter(initialParameterSet[id.Name]);
                    }

					if (memoryIds.Contains(id) && !id.IsParameter)
                    {
                        RejectGlobalDeclarationInQuery(id);
                        id.DeclareAsGlobalVariable();
                    }
                    else if (id.Level >= programLevel && !id.IsGlobalVariable && !id.IsParameter)
                    {
                        id.DeclareAsLocalVariable();
                    }

					id.MarkAsLValue();
                }

				// Eval re-declaration unification:
				// EvalStatement.Execute re-enters SolveReferences passing the
				// inner program's declarations as the parent's ExternalDeclarations
				// (and vice versa when parsing the next Eval). At the TOP-LEVEL
				// the HasVariable filter avoids the problem because the eval's x stays
				// Global. Inside a block the x is Local (IsolatedStorage), does not
				// enter the SymbolTable and each successive Eval('x = ...;') produces a
				// new x_evalN in localDeclarations. Without unifying, parent ends up with
				// two distinct OriginalLValueDeclaration for the same name and, when
				// re-resolving after the second Eval, ReferencesTo tries to rebind the
				// x RValue already bound to x_eval1 toward x_eval2 and throws "ambigous
				// declaration". Here we detect that case and unify the local with
				// the external: the inner Eval's assignment ends up writing to the
				// same symbol that the outer block's reads already see.
				if (program.ExternalDeclarations.Count > 0)
				{
					var externalsByName = program.ExternalDeclarations
						.Where(ext => ext.IsLValue && ext.IsOriginalLValueDeclaration)
						.ToLookup(ext => ext.Name, StringComparer.OrdinalIgnoreCase);
					var unified = new List<Id>();
					foreach (var localLValue in localDeclarations)
					{
						if (!localLValue.IsLValue) continue;
						if (!localLValue.IsOriginalLValueDeclaration) continue;
						var matchingExternal = externalsByName[localLValue.Name]
							.FirstOrDefault(ext => ext != localLValue && ext.IsReferencedBy(localLValue));
						if (matchingExternal != null)
						{
							localLValue.ReferencesTo(matchingExternal);
							unified.Add(localLValue);
						}
					}
					foreach (var localLValue in unified)
					{
						allDeclarations.Remove(localLValue);
					}
				}

                foreach (var id in allIds)
                {
					id.Program = program;
					if (initialParameterSet.ContainsParameter(id.Name))
                    {
                        id.DeclareAsLocalParameter(initialParameterSet[id.Name]);
						parametersIds.Add(id);
					}

					if (! id.IsLValue)
					{
						id.MarkAsRValue();
					}
                }

				// program.HasEval avoids the Collect<EvalStatement>() (a full traversal of the
				// AST) when the Program has no evals — the case of all the journal's scripts
				// during rehydration. If there are no evals the foreach would do nothing
				// anyway, but the Collect still walked the whole tree.
				if (! program.IsCompiledMode && program.HasEval)
				{
					foreach(var eval in program.Collect<EvalStatement>())
					{
						eval.Program = program;
					}
				}
            }

			private static bool IsKeepDeclaration(List<NewInstanceStatement> assignmentStatements, Id declared)
			{
				return assignmentStatements.Any(x => x.IsKeep && x.LValue == declared);
			}

            internal void SolveIdReferences()
            {
                SolveReferencesToLValues();
                SolveReferencesToRValues();
            }

            internal void SolveReferencesToLValues()
            {
					for(int declIdx = 0; declIdx < localDeclarations.Count; declIdx++)
					{
						Id declaration = localDeclarations[declIdx];

						if (declaration.IsOriginalLValueDeclaration)
						{
							for (int refIdx = declIdx + 1; refIdx < localDeclarations.Count; refIdx++)
							{
								Id reference = localDeclarations[refIdx];
								if (declaration.IsReferencedBy(reference))
								{
									reference.ReferencesTo(declaration);
								}
							}

							if (!declaration.IsParameter)
							{
								var references = allIds.Where(
									reference =>
										reference != declaration &&
										!reference.IsLValue && 
										!reference.IsParameter &&
										string.Equals(reference.Name, declaration.Name, StringComparison.OrdinalIgnoreCase) &&
										declaration.IsReferencedBy(reference)
								);
								foreach (Id reference in references)
								{
									reference.ReferencesTo(declaration);
								}
							}
						}
					}
            }

            internal void SolveReferencesToRValues()
            {
                var ids = allIds;
                foreach (Id declaration in allDeclarations)
                {
					if (declaration.IsOriginalLValueDeclaration && !declaration.IsParameter)
					{
						var references = ids.Where(
							reference =>
								string.Equals(reference.Name, declaration.Name, StringComparison.OrdinalIgnoreCase) &&
								! reference.IsLValue &&
								declaration.IsReferencedBy(reference)
						);
						foreach (Id reference in references)
						{
							reference.ReferencesTo(declaration);
						}
					}
                }
				foreach (Id reference in allIds)
				{
					if (! reference.IsLValue && ! reference.IsParameter && ! reference.IsLocalVariable)
					{
						if (this.symbolTable.HasVariable(reference.Name))
						{
							reference.DeclareAsGlobalVariable();
							reference.MarkAsRValue();
							var symbol = symbolTable.Entry(reference.Name);
							if (symbol != null && symbol.type != null)
							{
								reference.ForcedType = symbol.type;
							}
						}
					}
				}
            }

			// A read-only context (query or check) is never journaled, so it must not write a
			// slot of puppet memory — that would mutate actor state — at any depth of blocks.
			// A name a `var` declares is a local and never reaches this guard. The parser
			// cannot make this distinction eagerly: the Lexer drops the '@' alias and the
			// parameter set is unknown until reference resolution, so an Out/InOut parameter
			// LValue is Scope.Parameter by the time this runs and never reaches the
			// DeclareAsGlobalVariable sites that call this — only genuine globals do.
			private void RejectGlobalDeclarationInQuery(Id lValue)
			{
				if (IsReadOnlyUserContext)
				{
					string context = isQuery ? "a query" : "a check";
					throw new LanguageException($"Global variable declarations are not allowed in queries. Cannot assign to the global variable '{lValue.Name}' in {context} because {context} is read-only. If '{lValue.Name}' is meant to receive a computed result, declare it as an output parameter (Parameter.Out) and reference it as '@{lValue.Name}'.");
				}
			}

			// The resolution-time counterpart of Parser.RequireNoGlobalAssignment. Parsing
			// refuses a check that assigns a global of the subject, but a global can appear
			// between that parse and this resolution (they run under separate acquisitions of
			// the lock, so a command can commit in between), and an Eval body inside a check
			// is parsed at run time without passing through Parser.Parse. Here the parameter
			// set is known, so a parameter that shares a global's name is not refused; a name
			// an earlier resolution of this Program bound as a local stays a local.
			private void RejectGlobalAssignmentInCheck(Program program, Parameters initialParameterSet)
			{
				foreach (NewInstanceStatement assignment in program.Collect<NewInstanceStatement>())
				{
					Id target = assignment.AssignedVariable();
					if (target == null) continue;
					if (initialParameterSet.ContainsParameter(target.Name)) continue;
					if (target.IsLocalVariable) continue;
					if (program.DeclaresLocalFor(target)) continue;
					if (symbolTable.HasVariable(target.Name))
					{
						throw NewInstanceStatement.GlobalAssignmentInCheck(target.Name);
					}
				}
			}

			internal IEnumerable<Id> IdDeclarations()
			{
				return allDeclarations;
			}

			internal IEnumerable<Id> IdAllReferences()
			{
				return allIds;
			}

			internal IEnumerable<Id> IdsParameter()
			{
				return parametersIds;
			}

			internal ParameterSignature ParameterSignature()
			{
				var referencedParams = this.allIds
					.Where(id => id.IsParameter)
					.Select(id => id.Parameter)
					.Distinct();

				var result = new ParameterSignature(referencedParams);
				return result;
			}
        }

        class VariableNamesCollector : ASTVisitor
        {
            private readonly List<string> ids = new List<string>();


            internal VariableNamesCollector(CallStatement call) : base(call, typeof(Id))
            {
            }

            internal VariableNamesCollector(AstExpression exp) : base(exp, typeof(Id))
            {
            }

            internal override void OnVisit(AST node)
            {
                Id id = (Id)node;
                var name = id.Name.ToLower();
                if (!ids.Contains(name)) ids.Add(name);
            }

            internal IEnumerable<string> GetAll()
            {
                return ids;
            }
        }
    }
}
