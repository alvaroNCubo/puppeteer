using Puppeteer.Attention;
using Puppeteer.EventSourcing.Follower;
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Text;

namespace Puppeteer.EventSourcing.Interpreter.Libraries
{
	// The attention mechanism's statement:
	//
	//     remember (<start> [, <frequency> [, <times>]])
	//     {
	//         <body>
	//     }
	//     [until | while (<condition>);]
	//
	// It establishes a future condition under which the subject claims to receive
	// the floor again. It is not a domain act — it changes no domain state and
	// asserts nothing about the world; it reserves a turn to speak — and it is not
	// a host mechanism: like `tell`, it lives INSIDE the assembled verb, so only the
	// subject's own repertoire can commit the subject. There is no PerformRemember:
	// an outside caller scheduling a subject's attention would be the orchestrator
	// re-admitted one puppet at a time.
	//
	// Arming journals nothing of its own. The `remember` sentence is part of the
	// body of the command that ran it, so the intention is already in that entry;
	// the statement only hands the ActorHandler an Appointment to enter in its
	// in-memory attention agenda and hand to the clock post-commit (see
	// ActorHandler.DrainPendingArmings), exactly as a tell hands over its envelope.
	// Each activation is an ordinary PerformCmd of the body text with the frozen
	// arguments plus attempt/attempts/armedEntryId/scheduledFor — a real, journaled
	// act of the subject — so replay rebuilds the pending set from the journal alone.
	//
	// Types: start is a datetime; frequency is a TimeSpan when a library exposes one,
	// or a long/int read as ticks (TimeSpan is not a parameter-plane type, and ticks
	// is the one representation that converts nothing); times is an int > 0.
	// A frequency demands a bound: `times`, a condition, or both — a `forever` cannot
	// be written by omission.
	internal sealed class RememberStatement : Statement
	{
		private readonly SymbolTable symbolTable;

		internal AstExpression Start { get; }
		internal AstExpression Frequency { get; }
		internal AstExpression Times { get; }
		internal BlockStatement Body { get; }
		internal AttentionConditionKind ConditionKind { get; }
		internal AstExpression Condition { get; }

		internal RememberStatement(
			SymbolTable symbolTable,
			AstExpression start,
			AstExpression frequency,
			AstExpression times,
			BlockStatement body,
			AttentionConditionKind conditionKind,
			AstExpression condition)
		{
			ArgumentNullException.ThrowIfNull(symbolTable);
			ArgumentNullException.ThrowIfNull(start);
			ArgumentNullException.ThrowIfNull(body);
			if (times != null && frequency == null)
			{
				throw new LanguageException("'remember' cannot take a times count without a frequency: a one-shot fires once.");
			}
			if (frequency != null && times == null && condition == null)
			{
				throw new LanguageException("'remember' with a frequency needs a bound: give it a times count, an until/while condition, or both. A recurrence without a bound would be a forever by omission.");
			}
			if (conditionKind != AttentionConditionKind.None && condition == null)
			{
				throw new LanguageException("'remember' names a condition kind without a condition expression.");
			}
			if (conditionKind == AttentionConditionKind.None && condition != null)
			{
				throw new LanguageException("'remember' has a condition expression without a condition kind.");
			}

			this.symbolTable = symbolTable;
			Start = start;
			Frequency = frequency;
			Times = times;
			Body = body;
			ConditionKind = conditionKind;
			Condition = condition;
		}

		internal override void Execute(ExecutionOutput output)
		{
			DateTime start = EvaluateStart();
			long frequencyTicks = EvaluateFrequencyTicks();
			int times = EvaluateTimes();
			ValidateSchedule(start, frequencyTicks, times);

			long armedEntryId = Program?.EntryId ?? 0;
			if (armedEntryId <= 0)
			{
				throw new LanguageException("'remember' could not read the entry id of the act that arms it. The commitment's identity is the position of its arming act in the journal; without it the appointment cannot be recorded.");
			}

			Parameters frozen = FreezeReferencedParameters();
			Appointment appointment = new Appointment(
				armedEntryId,
				RenderBody(),
				frozen.UserParametersAsCanonicalText(),
				frozen.ArgumentsAsString(DatabaseType.IN_MEMORY),
				start,
				frequencyTicks,
				times,
				ConditionKind,
				Condition == null ? null : RenderExpression(Condition));

			// The arming act is the first entry of the commitment's group, known from this
			// moment on (live) or as replay re-applies it, so elision can keep the group whole.
			symbolTable.ActorHandler?.AttentionAgenda.NoteArming(armedEntryId);

			// Replay: the arming act is being re-applied. Rebuild the pending state for
			// the post-rehydration reconciliation, but concert no real appointment — the
			// clock must not knock for history.
			if (symbolTable.RecoveringState)
			{
				symbolTable.RegisterRecoveredArming(appointment);
				return;
			}

			EnsureClockConfigured();
			symbolTable.EnqueuePendingArming(appointment);
		}

		private DateTime EvaluateStart()
		{
			object value = Start.Execute();
			if (value is DateTime start) return start;
			throw new LanguageException($"'remember' start must be a datetime, but the expression produced {DescribeValue(value)}.");
		}

		private long EvaluateFrequencyTicks()
		{
			if (Frequency == null) return 0;
			object value = Frequency.Execute();
			long ticks;
			switch (value)
			{
				case TimeSpan span: ticks = span.Ticks; break;
				case long l: ticks = l; break;
				case int i: ticks = i; break;
				default:
					throw new LanguageException($"'remember' frequency must be a TimeSpan, or a long/int number of ticks, but the expression produced {DescribeValue(value)}.");
			}
			if (ticks <= 0) throw new LanguageException($"'remember' frequency must be greater than zero, but was {ticks} ticks.");
			return ticks;
		}

		private int EvaluateTimes()
		{
			if (Times == null) return 1;
			object value = Times.Execute();
			int times;
			switch (value)
			{
				case int i: times = i; break;
				case long l when l >= 1 && l <= int.MaxValue: times = (int)l; break;
				default:
					throw new LanguageException($"'remember' times must be an int greater than zero, but the expression produced {DescribeValue(value)}.");
			}
			if (times <= 0) throw new LanguageException($"'remember' times must be greater than zero, but was {times}.");
			return times;
		}

		private static void ValidateSchedule(DateTime start, long frequencyTicks, int times)
		{
			if (frequencyTicks == 0 || times <= 1) return;
			long span;
			try
			{
				span = checked(frequencyTicks * (long)(times - 1));
			}
			catch (OverflowException)
			{
				throw new LanguageException("'remember' schedule overflows: frequency x times does not fit in a DateTime.");
			}
			if (start.Ticks > DateTime.MaxValue.Ticks - span)
			{
				throw new LanguageException("'remember' schedule overflows: the last activation would fall past DateTime.MaxValue.");
			}
		}

		private static string DescribeValue(object value)
		{
			return value == null ? "null" : $"a {value.GetType().Name} ('{value}')";
		}

		// The values the body (and the condition) read from the arming command's
		// parameters are frozen NOW, as In values — that is what `Eval` already means
		// in this plane. The system Now is deliberately not frozen: every activation
		// receives its own, otherwise a body running tomorrow would see today's clock.
		// The mechanism's own argument names are reserved: a body declaring one of them
		// would collide with the attempt bookkeeping in the invocation's argument list.
		private Parameters FreezeReferencedParameters()
		{
			Parameters frozen = new Parameters();
			Parameters source = Program?.Parameters;
			if (source == null) return frozen;

			foreach (Id id in CollectReferencedIds())
			{
				string name = id.Name;
				if (name.Length > 0 && name[0] == '@') name = name.Substring(1);
				if (name.Length == 0) continue;
				if (string.Equals(name, Parameters.SystemNowName, StringComparison.OrdinalIgnoreCase)) continue;
				if (!source.ContainsParameter(name)) continue;
				if (AttentionParameters.IsReserved(name))
				{
					throw new LanguageException($"'{name}' is reserved by 'remember' for its own activation bookkeeping (attempt, attempts, armedEntryId, scheduledFor) and cannot be a parameter of the body. Rename the parameter.");
				}
				if (frozen.ContainsParameter(name)) continue;

				Parameter parameter = source[name];
				frozen[Parameter.In, name, parameter.ParameterType] = parameter.GetValue();
			}
			return frozen;
		}

		private IEnumerable<Id> CollectReferencedIds()
		{
			foreach (Id id in Body.Collect<Id>()) yield return id;
			foreach (AssertiveTellStatement tell in Body.Collect<AssertiveTellStatement>())
			{
				foreach (Id id in CapturedByTell(tell)) yield return id;
			}
			if (Condition == null) yield break;
			foreach (Id id in Condition.Collect<Id>()) yield return id;
		}

		// A tell reads its `with` arguments BY NAME from Program.Parameters and
		// deliberately keeps them away from the ASTVisitor (see TellStatement.Visit),
		// so the walk above cannot see them. A body that says something to another
		// subject needs those values at every activation just the same, so they are
		// gathered here and frozen with the rest. The addressee instance and the `once`
		// subtree need no help: TellStatement.Visit already forwards them.
		private static IEnumerable<Id> CapturedByTell(AssertiveTellStatement tell)
		{
			foreach (AstExpression arg in tell.WithArgs)
			{
				foreach (Id id in arg.Collect<Id>()) yield return id;
			}
		}

		// The body's statements rendered canonically at column zero: this text is what
		// each activation performs, and therefore the identity of the Action the body
		// becomes (the command cache keys by canonical text). IN_MEMORY is the neutral
		// render, as UpgradeStatement uses for its signature.
		private string RenderBody()
		{
			StringBuilder sb = new StringBuilder();
			foreach (Statement statement in Body.Commands)
			{
				statement.Write(sb, 0, DatabaseType.IN_MEMORY);
			}
			string text = sb.ToString();
			if (string.IsNullOrWhiteSpace(text))
			{
				throw new LanguageException("'remember' body is empty: a commitment must have something to do when it is called back.");
			}
			return text;
		}

		private static string RenderExpression(AstExpression expression)
		{
			StringBuilder sb = new StringBuilder();
			expression.write(sb, DatabaseType.IN_MEMORY);
			return sb.ToString();
		}

		private void EnsureClockConfigured()
		{
			if (symbolTable.ActorHandler == null)
			{
				throw new LanguageException("'remember' attempted to execute without an ActorHandler reachable from the SymbolTable. This is a framework wiring error — file an issue.");
			}
			if (symbolTable.ActorHandler.AttentionClock == null)
			{
				throw new LanguageException("'remember' attempted to execute on an actor without a configured attention clock. Configure one with actor.UseAttentionClock(...) before arming commitments (or remove the statement from the script).");
			}
		}

		internal override Expression ExecuteExpression(ParameterExpression parametersParam, ParameterExpression outputParam)
		{
			throw new LanguageException("Internal invariant violation: a 'remember' statement was reached under compiled execution. Programs that contain a remember must run interpreted (see Program.AdjustCompilationMode).");
		}

		// Static validation runs inside SolveReferences, BEFORE Perform and before any
		// journal write. A refusal here is therefore an infelicity in the enact sense —
		// the command that carries the `remember` constitutes nothing and leaves zero
		// entries — where the same refusal raised from Execute would be a misfire, one
		// self-contained entry. The wiring checks (clock, storage) and the reserved-name
		// collision are decidable at this point, so they belong here; Execute keeps them
		// too as a belt for the cache-hit path, where static validation does not re-run.
		// Replay skips them: a journaled arming was already accepted once, and the clock
		// is typically configured after rehydration.
		internal override void ValidateStatically()
		{
			Body.ValidateStatically();
			if (symbolTable.RecoveringState) return;
			RefuseReservedParameterNames();
			EnsureClockConfigured();
		}

		// The mechanism supplies attempt, attempts, armedEntryId and scheduledFor to
		// every activation, so a body is meant to READ them — that is what lets it say
		// which attempt it is on. What it may not do is OWN the name. A parameter of
		// the arming command carrying that name, or a variable the body assigns to it,
		// would put two meanings on one word at the moment the activation binds ours,
		// and the one that lost would lose silently. A global the actor already carries
		// is the same collision seen from the other side: a global the body never names
		// is simply hidden and harmless, but one the body DOES name would be read as
		// the mechanism's value and never as the actor's. Reading is the feature;
		// owning the name, in any of the three ways, is refused here, before anything
		// is journaled.
		private void RefuseReservedParameterNames()
		{
			Parameters source = Program?.Parameters;
			foreach (Id id in CollectReferencedIds())
			{
				string name = id.Name;
				if (name.Length > 0 && name[0] == '@') name = name.Substring(1);
				if (name.Length == 0) continue;
				if (!AttentionParameters.IsReserved(name)) continue;

				if (source != null && source.ContainsParameter(name))
				{
					throw new LanguageException($"'{name}' is reserved by 'remember' for its own activation bookkeeping (attempt, attempts, armedEntryId, scheduledFor) and cannot be a parameter of the body. Rename the parameter.");
				}

				if (id.IsGlobalVariable)
				{
					throw new LanguageException($"'{name}' is reserved by 'remember' for its own activation bookkeeping (attempt, attempts, armedEntryId, scheduledFor), and the actor already carries a global by that name. The mechanism binds its own at every activation, so the body would read the mechanism's value and never the global's — silently. Rename the global, or the body's use of it.");
				}

				if (id.IsLValue)
				{
					throw new LanguageException($"'{name}' is reserved by 'remember' for its own activation bookkeeping (attempt, attempts, armedEntryId, scheduledFor). The body may read it, but assigning to it would take the name the mechanism binds at every activation. Rename the variable.");
				}
			}
		}

		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
			Body.PreparePatternMatching(patternAst, ref position);
		}

		internal override void Visit(ASTVisitor v)
		{
			if (this.GetType() == v.Target)
			{
				v.OnVisit(this);
			}
			Start.Visit(v);
			Frequency?.Visit(v);
			Times?.Visit(v);
			Condition?.Visit(v);
			Body.Visit(v);
		}

		internal override void PropagateProgram(Program program)
		{
			base.PropagateProgram(program);
			Body.PropagateProgram(program);
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("remember (");
			Start.write(result, databaseType);
			if (Frequency != null)
			{
				result.Append(", ");
				Frequency.write(result, databaseType);
				if (Times != null)
				{
					result.Append(", ");
					Times.write(result, databaseType);
				}
			}
			result.Append(")\r");
			Body.Write(result, tabs, databaseType);
			if (Condition != null)
			{
				if (tabs > 0) result.Append(GenerateTabs(tabs));
				result.Append(ConditionKind == AttentionConditionKind.Until ? "until (" : "while (");
				Condition.write(result, databaseType);
				result.Append(");\r");
			}
		}
	}

	// Framework-emitted journal sentence (never user-authored):
	//
	//     remember settled @appointmentId;
	//
	// The id is an argument, never a literal in the text: the sentence therefore has
	// ONE canonical form and one stable ActionId for every commitment that ever
	// settles, and it is journaled as a parametrized Action rather than a literal
	// Script — which is what lets a Reaction observe it at all.
	//
	// Recorded when a commitment's until/while condition closes it before its
	// schedule runs out. It is the commitment's terminal entry in that case: without
	// it, "ended early" would be indistinguishable from "still pending" — the very
	// silence-versus-deafness confusion the mechanism exists to resolve. Exhaustion
	// needs no sentence of its own: it is derivable from the last activation carrying
	// attempt == attempts.
	internal sealed class RememberSettledStatement : Statement
	{
		private readonly SymbolTable symbolTable;

		internal AstExpression AppointmentId { get; }

		internal RememberSettledStatement(SymbolTable symbolTable, AstExpression appointmentId)
		{
			ArgumentNullException.ThrowIfNull(symbolTable);
			ArgumentNullException.ThrowIfNull(appointmentId);
			this.symbolTable = symbolTable;
			AppointmentId = appointmentId;
		}

		private long EvaluateAppointmentId()
		{
			object value = AppointmentId.Execute();
			long id;
			switch (value)
			{
				case long l: id = l; break;
				case int i: id = i; break;
				default:
					throw new LanguageException($"'remember settled' needs an appointment id of type long, but the expression produced {(value == null ? "null" : $"a {value.GetType().Name} ('{value}')")}.");
			}
			if (id <= 0) throw new LanguageException($"'remember settled' needs an appointment id greater than zero, but was {id}.");
			return id;
		}

		internal override void Execute(ExecutionOutput output)
		{
			if (symbolTable.RecoveringState || symbolTable.AttentionSettlingInProgress)
			{
				long appointmentId = EvaluateAppointmentId();
				symbolTable.MarkAppointmentSettled(appointmentId);
				long settlingEntryId = Program?.EntryId ?? 0;
				if (settlingEntryId > 0) symbolTable.ActorHandler?.AttentionAgenda.NoteMember(appointmentId, settlingEntryId);
				return;
			}
			throw new LanguageException("'remember settled' is journaled by the attention mechanism when a commitment's condition closes it, not by user code. It cannot be issued from a script (PerformCommand, PerformQuery, or a Reaction body). Remove the statement from the script.");
		}

		internal override Expression ExecuteExpression(ParameterExpression parametersParam, ParameterExpression outputParam)
		{
			throw new LanguageException("Internal invariant violation: a 'remember settled' statement was reached under compiled execution. Programs that contain a remember must run interpreted (see Program.AdjustCompilationMode).");
		}

		// Refused statically — before any journal write — unless the mechanism itself is
		// emitting it (AttentionSettlingInProgress) or the journal is replaying one it
		// already holds. A forged sentence therefore constitutes nothing: zero entries.
		internal override void ValidateStatically()
		{
			if (symbolTable.RecoveringState || symbolTable.AttentionSettlingInProgress) return;
			throw new LanguageException("'remember settled' is journaled by the attention mechanism when a commitment's condition closes it, not by user code. It cannot be issued from a script (PerformCommand, PerformQuery, or a Reaction body). Remove the statement from the script.");
		}

		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
		}

		// The id expression must reach the visitor: ReferencesSolver walks the AST through
		// it, and an Id it never sees is never marked as a parameter — it would resolve as
		// a variable and fail at execution with "has not been defined". A statement that
		// hides a child from the visitor hides it from resolution too.
		internal override void Visit(ASTVisitor v)
		{
			if (this.GetType() == v.Target)
			{
				v.OnVisit(this);
			}
			AppointmentId.Visit(v);
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("remember settled ");
			AppointmentId.write(result, databaseType);
			result.Append(";");
		}
	}
}
