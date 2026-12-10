using Puppeteer.EventSourcing.Follower;
using Puppeteer.Tell;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;

namespace Puppeteer.EventSourcing.Interpreter.Libraries
{
	// Family of statements that materialise the cross-actor `tell` primitive in the
	// DSL. A `tell` is a directed assertive speech act: the sender commits, in its
	// OWN vocabulary, to the truth of a proposition addressed to a hearer. It does
	// not invoke the receiver and does not name how the message travels.
	//
	// The rendered sentence reaches the journal automatically via Statement.Write
	// (program.ConvertToString → dairy WriteScriptEntry / Define+Invocation); the
	// produced TellEnvelope is enqueued in symbolTable.PendingTells so that
	// ActorHandler.PerformCmd can drain it post-commit, outside the write lock.
	internal abstract class TellStatement : Statement
	{
		private readonly SymbolTable symbolTable;

		private protected TellStatement(SymbolTable symbolTable)
		{
			ArgumentNullException.ThrowIfNull(symbolTable);
			this.symbolTable = symbolTable;
		}

		private protected SymbolTable SymbolTable => symbolTable;

		// A name or id position renders to text for the journal and the wire. The
		// framework passes these as string parameters, so this is normally the identity;
		// the conversion covers a literal an author wrote in another primitive type.
		private protected static string AsText(object value)
		{
			return value == null ? null : value as string ?? Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);
		}

		// Write is the inverse of Parse, and Parse reads a bare word in a name position
		// as the NAME. So a literal name renders bare -- `to Loyalty`, not `to 'Loyalty'`
		// -- while anything else renders as the expression it is, which is how the
		// framework's own sentences come out as `@parameter`. A literal that would not
		// lex back as an identifier keeps its quotes, since bare is not a form it could
		// be read back from.
		// A name position holds a TERM, and what the term means cannot be decided when it
		// is parsed: the language absorbs the '@' sigil as a legibility alias, so `@role`
		// and `role` reach the parser identically. Resolution decides instead -- if
		// something by that name is in scope, the word REFERS to it; if nothing is, the
		// word IS the name. That is why the framework's own `from @addressee` yields the
		// role it was invoked with, while an author's `to Loyalty` still means Loyalty.
		private protected string ResolveNamePosition(AstExpression name)
		{
			if (name is Id id)
			{
				// A declared addressee IS its name, whatever else happens to be in scope. This
				// is the whole practical worth of the declaration: without it, an author who
				// happens to hold a variable named like a role would have their sentence quietly
				// change meaning.
				if (SymbolTable.IsDeclaredAddressee(id.Name)) return id.Name;

				Parameters source = Program?.Parameters;
				if (source != null && source.ContainsParameter(id.Name)) return AsText(source[id.Name].GetValue());
				if (id.IsParameter || id.IsGlobalVariable) return AsText(id.Execute());
				return id.Name;
			}
			return AsText(ResolveArgValue(name));
		}

		private protected static void WriteNamePosition(StringBuilder result, AstExpression name, DatabaseType databaseType)
		{
			if (name is Id id && IsBareName(id.Name))
			{
				result.Append(id.Name);
				return;
			}
			if (name is LiteralString literal && IsBareName(literal.Value))
			{
				result.Append(literal.Value);
				return;
			}
			name.write(result, databaseType);
		}

		private static bool IsBareName(string value)
		{
			if (string.IsNullOrEmpty(value)) return false;
			if (!char.IsLetter(value[0]) && value[0] != '_') return false;
			for (int i = 1; i < value.Length; i++)
			{
				if (!char.IsLetterOrDigit(value[i]) && value[i] != '_') return false;
			}
			return true;
		}

		internal override Expression ExecuteExpression(ParameterExpression parametersParam, ParameterExpression outputParam)
		{
			// Unreachable by design: a `tell` has no compiled-mode lowering, so a
			// program that contains one is forced to interpreted execution in
			// Program.AdjustCompilationMode. The actor's other programs keep
			// compiling — only the Reaction Causation body that holds the tell (a
			// post-commit, non-hot path) interprets. Reaching here means that
			// invariant was bypassed.
			throw new LanguageException("Internal invariant violation: a 'tell' statement was reached under compiled execution. Programs that contain a tell must run interpreted (see Program.AdjustCompilationMode).");
		}

		internal override void ValidateStatically()
		{
		}

		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
		}

		internal override void Visit(ASTVisitor v)
		{
			if (this.GetType() == v.Target)
			{
				v.OnVisit(this);
			}
		}

		// Subclass helpers ---------------------------------------------------

		private protected void EnsureTransportConfigured()
		{
			if (symbolTable.ActorHandler == null)
			{
				throw new LanguageException("Tell statement attempted to execute without an ActorHandler reachable from the SymbolTable. This is a framework wiring error — file an issue.");
			}

			if (symbolTable.ActorHandler.Transport == null)
			{
				throw new LanguageException("Tell statement attempted to execute on an actor without a configured Transport. Set actor.Handler.Transport before issuing 'tell' statements (or remove the statement from the script).");
			}
		}

		// Where a `tell` may be authored is decided by the plane it runs in, not by
		// who reached it. A tell enqueues an envelope on the actor and journals the
		// sentence that says what the actor decided to say, so it belongs wherever
		// the actor may change: the body of a command, whether that command was
		// invoked directly or is a Reaction's Causation continuation. It is refused
		// in the read-only planes — a query and a check evaluate the actor without
		// changing it, and a check runs twice (once unlocked, once under the write
		// lock), so a tell there would dispatch on a speculative reading. Those two
		// refusals are static, in Parser.ParseTellStatement.
		//
		// Records the originating entry id for an envelope id so the ack-side elision
		// can find this tell when the matching ack arrives. Also marks the entry as
		// single-tell-eligible when the program contains exactly one TellStatement —
		// the framework only emits MarkAsSkip on the pair when both entries are
		// single-statement (entry-coarse elision API).
		private protected void RegisterTellEntryForElision(string envelopeId)
		{
			if (Program == null) return;
			long entryId = Program.EntryId;
			if (entryId <= 0) return;
			SymbolTable.RegisterTellEnvelopeEntry(envelopeId, entryId);
			if (Program.HasSingleTellStatement)
			{
				SymbolTable.MarkSingleTellEntry(entryId);
			}
		}

		// Capture the minimal facts a pending tell needs for post-rehydration fate
		// recovery. Called ONLY on the replay branch (RecoveringState) — the live
		// path keeps the full envelope in PendingTells, so it needs no recovery
		// record. The verdict the recovery pass later journals is LOGICAL (names the
		// addressee, never the transport), so only the addressee facts are kept.
		private protected void RegisterTellRecoveryInfo(string envelopeId, string addressee, object addresseeInstanceValue)
		{
			SymbolTable.RegisterTellRecoveryInfo(
				envelopeId,
				new TellRecoveryInfo(addressee, addresseeInstanceValue?.ToString()));
		}

		// Collect the ordered typed VALUES of the `with` payload into a Parameters
		// object — the data that travels to the receiver. Reactions never compute: a
		// captured `@token` arg is a parameter reference whose value was matched from
		// the journal and is already present (and already serialized) in the program's
		// live Parameters, so it is read BY NAME from that source. A literal arg
		// evaluates directly and is typed from its runtime value. Values are serialized
		// in order via ArgumentsAsString; the parameter names/types never travel (the
		// receiver applies them positionally to the command it already holds). Returns
		// null when the message carries no payload.
		private protected Parameters CollectWithValues(AstExpression[] withArgs)
		{
			if (withArgs == null || withArgs.Length == 0) return null;

			Parameters source = Program?.Parameters;
			Parameters collected = null;
			for (int i = 0; i < withArgs.Length; i++)
			{
				AstExpression arg = withArgs[i];
				collected ??= new Parameters();
				string slot = PositionalSlotName(i);
				if (arg is Id id && source != null && source.ContainsParameter(id.Name))
				{
					Parameter p = source[id.Name];
					collected[slot, p.ParameterType] = p.GetValue();
					continue;
				}

				object value = arg.Execute();
				collected[slot, value?.GetType() ?? typeof(object)] = value;
			}
			return collected;
		}

		// The name of the payload slot at <position>. The `with` payload is a POSITIONAL
		// list, so the slot is named by its position and by NOTHING else.
		//
		// A Parameters set is keyed BY NAME and overwrites the slot when the name repeats.
		// Naming a captured slot after the capture therefore made the payload name-keyed,
		// which loses a POSITION whenever two `with` arguments resolve to the same name:
		// one value fewer crosses, and every position after the collision shifts by one.
		// It fails silently in both directions — the arity the hearer expects is the
		// hearer's own declaration, and nothing on the sending side compares the two.
		private protected static string PositionalSlotName(int position)
		{
			return "arg" + position.ToString(CultureInfo.InvariantCulture);
		}

		// Resolve a `with` argument to its runtime VALUE without requiring the arg to
		// be bound as a symbol. A captured `@token` is read BY NAME from the live
		// Parameters (the same source CollectWithValues uses); a literal or constant
		// evaluates directly. This is what lets the content-hash fold the captured
		// values: Reactions never compute, so the captures are not bound for
		// Id.Execute() in the reaction-action scope, but their values are present in
		// Program.Parameters.
		private protected object ResolveArgValue(AstExpression arg)
		{
			if (arg is Id id)
			{
				Parameters source = Program?.Parameters;
				if (source != null && source.ContainsParameter(id.Name))
				{
					return source[id.Name].GetValue();
				}
			}
			return arg.Execute();
		}

		// Evaluate an expression (e.g. the addressee instance id) to a runtime value.
		// The downstream code branches on the returned object directly so no defensive
		// ToString() is performed here.
		private protected static object EvaluateExpr(AstExpression expr)
		{
			return expr?.Execute();
		}

		// FNV-1a 64-bit. Public-domain, fast, deterministic across runs and
		// processes — exactly what content-hash identity needs. Used directly on
		// ReadOnlySpan<char> and on primitive value bytes to avoid per-execute string
		// allocations.
		private protected const long FNV_OFFSET_BASIS = unchecked((long)0xcbf29ce484222325UL);
		private protected const long FNV_PRIME = unchecked((long)0x100000001b3UL);

		private protected static long FoldSeparator(long h)
		{
			return unchecked((h ^ 0x1FL) * FNV_PRIME);
		}

		private protected static long FoldString(long h, string s)
		{
			if (s == null) return unchecked((h ^ 0xFFL) * FNV_PRIME);
			ReadOnlySpan<char> span = s.AsSpan();
			for (int i = 0; i < span.Length; i++)
			{
				char c = span[i];
				h = unchecked((h ^ (byte)(c & 0xFF)) * FNV_PRIME);
				h = unchecked((h ^ (byte)(c >> 8)) * FNV_PRIME);
			}
			return h;
		}

		private protected static long FoldLong(long h, long v)
		{
			for (int shift = 0; shift < 64; shift += 8)
			{
				h = unchecked((h ^ (byte)((v >> shift) & 0xFF)) * FNV_PRIME);
			}
			return h;
		}

		// Mix any value reachable from the DSL (literals, evaluated expressions) into
		// the running FNV hash. The common cases (string, int, long, double, bool,
		// null) are zero-alloc.
		private protected static long FoldValue(long h, object value)
		{
			switch (value)
			{
				case null:
					return unchecked((h ^ 0x00L) * FNV_PRIME);
				case string s:
					return FoldString(h, s);
				case long l:
					return FoldLong(h, l);
				case int i:
					return FoldLong(h, i);
				case short sh:
					return FoldLong(h, sh);
				case byte b:
					return FoldLong(h, b);
				case bool boo:
					return FoldLong(h, boo ? 1L : 0L);
				case double d:
					return FoldLong(h, BitConverter.DoubleToInt64Bits(d));
				case decimal dec:
					int[] parts = decimal.GetBits(dec);
					long combined = ((long)parts[3] << 32) ^ ((long)parts[2] << 16) ^ ((long)parts[1] << 8) ^ parts[0];
					return FoldLong(h, combined);
				case DateTime dt:
					return FoldLong(h, dt.Ticks);
				default:
					return FoldString(h, value.ToString());
			}
		}

		// Format a content hash as the envelope.Id when the developer omitted
		// `once 'X'`. This is the single string allocation the content-hash path
		// takes, and only when an envelope is actually constructed for outbound
		// delivery — replay never reaches here because Execute short-circuits on
		// RecoveringState before constructing the envelope.
		private protected static string FormatContentHash(long hash)
		{
			return hash.ToString("x16");
		}
	}

	// The assertive `tell`:
	//   tell <Message> [with <v1, v2, ...>] to <Addressee>[(<c1>[, <c2>, ...])] [once <idExpr>];
	//
	// <Message> is a fact the sender lived, named in ITS OWN vocabulary (never the
	// receiver's verb). The `with` values are the payload and deduce the typed
	// signature of the message-action (reusing V2 Action journaling). `to <Addressee>`
	// is the hearer (a logical role); the optional (<c1>, ...) names a specific
	// instance in the HEARER'S coordinates — one for a flat id, one per dimension for
	// a hearer whose address has several. The sender carries them and never opens
	// them: how they collapse to the hearer's key is the hearer's Formation, which
	// only deployment knows (see TellEnvelope.AddresseeCoordinates).
	// Per-utterance identity defaults to the content
	// hash of (message, addressee, instance, ordered values); the optional `once`
	// EXPRESSION pins it to an author-chosen key for an idempotent utterance.
	//
	// The `once` clause is PARAMETRIC, mirroring the matcher's `once <param>`: the
	// body is compiled once at DefineReaction but the expression is evaluated PER
	// event, so a single Action firing on purchases A1, A2, A3 issues three tells
	// with identities A1, A2, A3 — never one Action per purchase. A bare `@parameter`
	// (once @order) captures the meaningful per-event value; a string literal
	// (once 'welcome-42') pins a constant idempotent key exactly as before; and a
	// string-valued expression (once 'reward-' + @order) composes the two.
	internal sealed class AssertiveTellStatement : TellStatement
	{
		// The message name and the addressee role are TERMS, not text captured at parse
		// time. A bare word in either position still means the name itself; what changes
		// is that the value now reaches the matcher through this utterance's INVOCATION,
		// the way every other captured value does, instead of being lifted out of the
		// definition's text. That is what lets a pattern correlate a role across two
		// seeks -- `to $destino` then `from $destino` -- reading one plane, not two.
		internal AstExpression MessageNameExpression { get; }
		internal AstExpression AddresseeExpression { get; }

		// Resolved the way a `with` arg is, not by bare Execute(): a captured @parameter
		// is read BY NAME from the live Parameters, because pattern preparation runs
		// outside the binding that Id.Execute() would need.
		internal string MessageName => ResolveNamePosition(MessageNameExpression);
		internal string Addressee => ResolveNamePosition(AddresseeExpression);

		internal AstExpression[] WithArgs { get; }
		// The hearer's coordinates, in order. Empty for a role-only tell.
		internal AstExpression[] AddresseeCoordinates { get; }
		// Optional `once <expr>`. When present, the per-utterance identity IS the value
		// the expression evaluates to (content does NOT enter the identity), so N
		// utterances under the same resolved key collapse to one commitment. A literal
		// is just a constant expression (the pre-expression `once '<literal>'` shape).
		// Null → content-hash identity.
		internal AstExpression OnceExpression { get; }

		internal AssertiveTellStatement(SymbolTable symbolTable, AstExpression messageName, AstExpression[] withArgs, AstExpression addressee, AstExpression[] addresseeCoordinates, AstExpression onceExpression)
			: base(symbolTable)
		{
			ArgumentNullException.ThrowIfNull(messageName);
			ArgumentNullException.ThrowIfNull(withArgs);
			ArgumentNullException.ThrowIfNull(addressee);
			ArgumentNullException.ThrowIfNull(addresseeCoordinates);

			MessageNameExpression = messageName;
			WithArgs = withArgs;
			AddresseeExpression = addressee;
			AddresseeCoordinates = addresseeCoordinates;
			OnceExpression = onceExpression;
		}

		// The `once` expression's identifiers must be reachable by reference
		// resolution so a captured `@parameter` inside it binds to the per-event value
		// (the same treatment the reaction action gives its parameters). The two name
		// positions are exposed for the same reason, now that they are expressions, and
		// so is the addressee instance: an instance composed over a capture
		// (`to Addressee('node-' + @tag)`) can only evaluate if its identifiers are
		// bound, and a subtree hidden from resolution left them undefined, so only a
		// literal instance could be addressed. The `with` args are exposed for the same
		// reason: in a command body they are expressions of that body -- a local, a call
		// over an @parameter, arithmetic -- and an identifier hidden from resolution was
		// never bound, so it failed as an undefined variable after the act was journaled.
		// A bare captured @parameter is still read BY NAME from Program.Parameters (see
		// ResolveArgValue). The base Visit performs the self type-match against the visitor.
		internal override void Visit(ASTVisitor v)
		{
			base.Visit(v);
			MessageNameExpression.Visit(v);
			for (int i = 0; i < WithArgs.Length; i++)
			{
				WithArgs[i].Visit(v);
			}
			AddresseeExpression.Visit(v);
			for (int i = 0; i < AddresseeCoordinates.Length; i++)
			{
				AddresseeCoordinates[i].Visit(v);
			}
			OnceExpression?.Visit(v);
		}

		// The coordinates resolve the way the `once` identity does: a bare captured
		// `@parameter` is read by name from the live Parameters (pattern preparation
		// runs outside the binding Id.Execute() needs), and any other expression
		// evaluates over the bound captures. Empty when no instance is named.
		private object[] ResolveAddresseeCoordinates()
		{
			object[] values = new object[AddresseeCoordinates.Length];
			for (int i = 0; i < values.Length; i++)
			{
				values[i] = ResolveArgValue(AddresseeCoordinates[i]);
			}
			return values;
		}

		// The instance as THIS actor renders it: the value itself for a single
		// coordinate (exactly what it always was, so journaled identities do not move),
		// and RenderCoordinates for several. Null when no instance is named.
		private static object InstanceOf(object[] coordinates)
		{
			if (coordinates.Length == 0) return null;
			if (coordinates.Length == 1) return coordinates[0];
			return RenderCoordinates(coordinates);
		}

		// A coordinate that evaluated to null names nobody. A single one keeps its
		// historical meaning (no instance); among several it is an address with a hole.
		private void RequireCompleteCoordinates(object[] coordinates)
		{
			if (coordinates.Length < 2) return;
			for (int i = 0; i < coordinates.Length; i++)
			{
				if (coordinates[i] == null)
					throw new LanguageException($"'tell {MessageName} to {Addressee}(...)': coordinate {i} evaluated to null. An addressee is named by every one of its coordinates; none of them may be null.");
			}
		}

		// The sender's own rendering of an addressee named by several coordinates. It
		// is the input of the utterance's content identity, the instance its recovery
		// record keeps, and the instance the acknowledgement echoes, so it must be
		// deterministic and injective: strings are quoted and escaped, so a comma or a
		// quote inside a coordinate cannot make two different tuples render alike, and
		// every other value renders in the invariant culture (a DateTime by its own
		// calendar components, never by its Kind). It is NOT the hearer's key — this
		// actor does not know the hearer's Formation; a transport that does resolves
		// the typed coordinates instead.
		internal static string RenderCoordinates(object[] coordinates)
		{
			ArgumentNullException.ThrowIfNull(coordinates);
			StringBuilder rendered = new StringBuilder();
			for (int i = 0; i < coordinates.Length; i++)
			{
				if (i > 0) rendered.Append(", ");
				switch (coordinates[i])
				{
					case null:
						rendered.Append("null");
						break;
					case string text:
						rendered.Append('\'');
						foreach (char c in text)
						{
							if (c == '\'' || c == '\\') rendered.Append('\\');
							rendered.Append(c);
						}
						rendered.Append('\'');
						break;
					case bool flag:
						rendered.Append(flag ? "true" : "false");
						break;
					case DateTime date:
						rendered.Append(date.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture));
						break;
					case Enum member:
						rendered.Append(member.ToString());
						break;
					case IFormattable formattable:
						rendered.Append(formattable.ToString(null, CultureInfo.InvariantCulture));
						break;
					default:
						rendered.Append(coordinates[i].ToString());
						break;
				}
			}
			return rendered.ToString();
		}

		// Resolve the `once` expression to the per-utterance identity string. Mirrors
		// the `with` capture idiom (ResolveArgValue): a bare captured `@parameter` is
		// read by name from the live Parameters, and any other expression (a literal or
		// a composed string) is evaluated directly. The result is rendered with the
		// invariant culture so a numeric/date-typed identity is byte-stable across
		// runs, replays, and data centers — the same determinism the content hash gives.
		private string ResolveOnceIdentity()
		{
			object value = ResolveArgValue(OnceExpression);
			if (value == null)
			{
				throw new LanguageException("'tell ... once <expr>' evaluated to null. The once identity must resolve to a non-empty value — a captured @parameter (e.g. once @order), a literal (once 'welcome-42'), or a string-valued expression (e.g. once 'reward-' + @order).");
			}
			string id = value as string
				?? (value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value.ToString());
			if (string.IsNullOrEmpty(id))
			{
				throw new LanguageException("'tell ... once <expr>' evaluated to an empty identity. The once identity must be a non-empty value.");
			}
			return id;
		}

		// Register this outbound tell as a script-side ScriptTellStatement so the
		// matcher (PatternMatcher) can compare it against TellPatternNode entries in
		// the Reaction's pattern. Argument expressions are resolved to their values
		// here — same contract the matcher uses for ScriptMethodCall: matching is
		// static, so only a literal or a parameter yields a value. Any other `with`
		// argument (a local, a call, arithmetic) is an expression of the body whose
		// value exists only while the body runs, and reaches the matcher as a typed
		// placeholder. A content-hashed identity folds every value, so it is unknown
		// to the matcher when any of them is.
		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
			object instanceValue = InstanceOf(ResolveAddresseeCoordinates());
			object[] withValues = new object[WithArgs.Length];
			bool payloadKnown = true;
			for (int i = 0; i < WithArgs.Length; i++)
			{
				withValues[i] = ResolvePatternArgValue(WithArgs[i]);
				if (withValues[i] is TypedValuePlaceholder) payloadKnown = false;
			}
			string envelopeId = OnceExpression != null
				? ResolveOnceIdentity()
				: payloadKnown ? FormatContentHash(ComputeContentHash(MessageName, Addressee, instanceValue, withValues)) : null;
			patternAst.RegisterTellStatement(MessageName, Addressee, instanceValue, withValues, envelopeId, position++);
		}

		private object ResolvePatternArgValue(AstExpression arg)
		{
			if (arg is Id id)
			{
				Parameters source = Program?.Parameters;
				if (source != null && source.ContainsParameter(id.Name)) return source[id.Name].GetValue();
			}
			return AstExpression.ExtractArgumentValues(new[] { arg })[0];
		}

		private object[] ResolveWithArgValues()
		{
			object[] values = new object[WithArgs.Length];
			for (int i = 0; i < WithArgs.Length; i++)
			{
				values[i] = ResolveArgValue(WithArgs[i]);
			}
			return values;
		}

		// An utterance to a name this actor never declared is the actor contradicting
		// itself: it says it speaks to someone it never said it speaks to. That is a
		// claim about its OWN conduct, so refusing it is legitimate -- and it is the only
		// thing the declaration can check, since whether the addressee exists is the
		// transport's to discover, never this actor's to assert.
		private void RequireDeclaredAddressee()
		{
			string role = Addressee;
			if (SymbolTable.IsDeclaredAddressee(role)) return;

			throw new LanguageException($"This actor tells '{role}', which it never declared it addresses. Declare it first with `tells to {role};` -- ordinarily inside an upgrade, so the cast is an act in the journal and replay rebuilds it.");
		}

		// Build the outbound envelope for this utterance. Used by both the live branch
		// (enqueued to PendingTells for post-commit delivery) and the replay branch
		// (retained for a possible red-black takeover re-delivery, never enqueued). The
		// `with` VALUES resolve from Program.Parameters, which replay has already loaded
		// with the journaled invocation arguments — so a replay-built envelope carries
		// the same payload the live one did.
		private TellEnvelope BuildEnvelope(string envelopeId, object instanceValue, object[] coordinates)
		{
			return new TellEnvelope(
				Id: envelopeId,
				MessageName: MessageName,
				Addressee: Addressee,
				AddresseeInstanceId: instanceValue?.ToString(),
				// Explicit causal back-reference: the entry that triggered the Reaction
				// whose body emitted this tell, and that Reaction's name. Set by
				// ExecuteCausation around this PerformCmd; null when the tell is not
				// emitted from a Causation body. This is the durable causal identity of
				// the utterance — the anchor of tell-native observability.
				CausalEventId: SymbolTable.CurrentCausationCausalEventId,
				ReactionName: SymbolTable.CurrentCausationReactionName,
				Check: SymbolTable.CurrentCausationCheck,
				Values: CollectWithValues(WithArgs),
				AddresseeCoordinates: instanceValue == null ? null : coordinates);
		}

		internal override void Execute(ExecutionOutput output)
		{
			// The actor may only address what it declared it addresses, on BOTH paths.
			// Replay satisfies this by construction -- it applies entries in order, so the
			// declaration that preceded an utterance is in effect when the utterance is
			// re-applied, and a later withdrawal has not happened yet. Checking it here is
			// therefore free, and it turns a permissive skip into an invariant: a journal
			// that fails it has been corrupted or edited by hand, and silence would be worse.
			RequireDeclaredAddressee();

			// Replay short-circuit: mark the dedup entry so live executes after recovery
			// are no-ops, and retain the full envelope for a possible red-black takeover
			// re-delivery — but do NOT enqueue it to PendingTells: the transport must not
			// see ghost messages from rehydration. The retained envelope is delivered only
			// if a takeover (UnlockAndRunAlive, primary) finds the tell still pending.
			// An utterance the actor already made is a no-op here exactly as it is on the
			// live path below, so replay registers the same utterances the live run did.
			if (SymbolTable.RecoveringState)
			{
				object[] coordinatesReplay = ResolveAddresseeCoordinates();
				RequireCompleteCoordinates(coordinatesReplay);
				object instanceValueReplay = InstanceOf(coordinatesReplay);
				if (OnceExpression != null)
				{
					string onceIdReplay = ResolveOnceIdentity();
					if (SymbolTable.IsExplicitTellApplied(onceIdReplay)) return;
					SymbolTable.MarkExplicitTellApplied(onceIdReplay);
					SymbolTable.NoteExplicitActUtterance(onceIdReplay);
					RegisterTellEntryForElision(onceIdReplay);
					RegisterTellRecoveryInfo(onceIdReplay, Addressee, instanceValueReplay);
					SymbolTable.RegisterReissueEnvelope(onceIdReplay, BuildEnvelope(onceIdReplay, instanceValueReplay, coordinatesReplay));
				}
				else
				{
					long hashReplay = ComputeContentHash(MessageName, Addressee, instanceValueReplay, ResolveWithArgValues());
					if (SymbolTable.IsImplicitTellApplied(hashReplay)) return;
					string envelopeIdReplay = FormatContentHash(hashReplay);
					SymbolTable.MarkImplicitTellApplied(hashReplay);
					SymbolTable.NoteImplicitActUtterance(envelopeIdReplay, hashReplay);
					RegisterTellEntryForElision(envelopeIdReplay);
					RegisterTellRecoveryInfo(envelopeIdReplay, Addressee, instanceValueReplay);
					SymbolTable.RegisterReissueEnvelope(envelopeIdReplay, BuildEnvelope(envelopeIdReplay, instanceValueReplay, coordinatesReplay));
				}
				return;
			}

			EnsureTransportConfigured();

			object[] coordinates = ResolveAddresseeCoordinates();
			RequireCompleteCoordinates(coordinates);
			object instanceValue = InstanceOf(coordinates);

			// Explicit branch — developer wrote `once <expr>`. Identity IS the value the
			// expression evaluates to for THIS event (a captured @parameter varies per
			// event; a literal is constant).
			if (OnceExpression != null)
			{
				string onceId = ResolveOnceIdentity();
				if (SymbolTable.IsExplicitTellApplied(onceId)) return;

				TellEnvelope envelopeOnce = BuildEnvelope(onceId, instanceValue, coordinates);

				SymbolTable.MarkExplicitTellApplied(onceId);
				SymbolTable.NoteExplicitActUtterance(onceId);
				SymbolTable.EnqueuePendingTell(envelopeOnce);
				RegisterTellEntryForElision(onceId);
				return;
			}

			// Default branch — content-hash identity over the values.
			long hash = ComputeContentHash(MessageName, Addressee, instanceValue, ResolveWithArgValues());
			if (SymbolTable.IsImplicitTellApplied(hash)) return;

			string envelopeId = FormatContentHash(hash);
			TellEnvelope envelope = BuildEnvelope(envelopeId, instanceValue, coordinates);

			SymbolTable.MarkImplicitTellApplied(hash);
			SymbolTable.NoteImplicitActUtterance(envelopeId, hash);
			SymbolTable.EnqueuePendingTell(envelope);
			RegisterTellEntryForElision(envelopeId);
		}

		// Deterministic 64-bit identity for a content-hashed tell — derived from the
		// message name, addressee, addressee instance, and the ordered `with` values.
		// Returns the same long for the same logical utterance across runs, so distinct
		// events hash distinctly and a true re-utterance hashes identically.
		private static long ComputeContentHash(string messageName, string addressee, object instanceValue, object[] withValues)
		{
			long h = FNV_OFFSET_BASIS;
			h = FoldString(h, messageName);
			h = FoldSeparator(h);
			h = FoldString(h, addressee);
			h = FoldSeparator(h);
			h = FoldValue(h, instanceValue);
			for (int i = 0; i < withValues.Length; i++)
			{
				h = FoldSeparator(h);
				h = FoldValue(h, withValues[i]);
			}
			return h;
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("tell ");
			WriteNamePosition(result, MessageNameExpression, databaseType);
			if (WithArgs.Length > 0)
			{
				result.Append(" with ");
				for (int i = 0; i < WithArgs.Length; i++)
				{
					if (i > 0) result.Append(", ");
					WithArgs[i].write(result, databaseType);
				}
			}
			result.Append(" to ");
			WriteNamePosition(result, AddresseeExpression, databaseType);
			if (AddresseeCoordinates.Length > 0)
			{
				result.Append("(");
				for (int i = 0; i < AddresseeCoordinates.Length; i++)
				{
					if (i > 0) result.Append(", ");
					AddresseeCoordinates[i].write(result, databaseType);
				}
				result.Append(")");
			}
			if (OnceExpression != null)
			{
				result.Append(" once ");
				OnceExpression.write(result, databaseType);
			}
			result.Append(";");
		}
	}

	// Framework-emitted journal sentence (never user-authored):
	//   delivered '<id>' to <Addressee>[('<instanceId>')];
	// Recorded in A's journal when the transport delivers an acknowledgement from the
	// addressee. `<id>` is the utterance's content identity; `from <Addressee>` names
	// the logical hearer that acknowledged — both things A can truthfully say.
	internal sealed class DeliveredStatement : TellStatement
	{
		internal AstExpression AckIdExpression { get; }
		internal AstExpression FromAddresseeExpression { get; }
		internal AstExpression FromAddresseeInstanceId { get; }

		internal string AckId => AsText(ResolveArgValue(AckIdExpression));
		internal string FromAddressee => ResolveNamePosition(FromAddresseeExpression);

		internal DeliveredStatement(SymbolTable symbolTable, AstExpression ackId, AstExpression fromAddressee, AstExpression fromAddresseeInstanceId)
			: base(symbolTable)
		{
			ArgumentNullException.ThrowIfNull(ackId);
			ArgumentNullException.ThrowIfNull(fromAddressee);

			AckIdExpression = ackId;
			FromAddresseeExpression = fromAddressee;
			FromAddresseeInstanceId = fromAddresseeInstanceId;
		}

		// The id and the role reach the matcher as VALUES read from this invocation's
		// arguments, the way every other act's captures do — not as literals lifted from
		// the sentence's text.
		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
			object fromInstanceValue = EvaluateExpr(FromAddresseeInstanceId);
			patternAst.RegisterDeliveredStatement(AckId, FromAddressee, fromInstanceValue, position++);
		}

		// ReferencesSolver walks the AST through the visitor: an Id it never sees is never
		// marked a parameter and fails at execution as an undefined variable.
		internal override void Visit(ASTVisitor v)
		{
			base.Visit(v);
			AckIdExpression.Visit(v);
			FromAddresseeExpression.Visit(v);
			FromAddresseeInstanceId?.Visit(v);
		}

		internal override void Execute(ExecutionOutput output)
		{
			// Replay path: rebuild ack dedup state and re-emit pair elision if the live
			// HandleAckEnvelope call was interrupted between writing the ack entry and
			// emitting the elision marker. Idempotent.
			if (SymbolTable.RecoveringState)
			{
				SymbolTable.MarkTellEnvelopeIdAcked(AckId);

				if (Program == null) return;
				long ackEntryId = Program.EntryId;
				if (ackEntryId <= 0) return;

				if (SymbolTable.TryLookupTellEntryId(AckId, out long tellEntryId)
					&& SymbolTable.IsSingleTellEntry(tellEntryId)
					&& SymbolTable.ActorHandler != null)
				{
					SymbolTable.ActorHandler.TryEmitTellPairElision(tellEntryId, ackEntryId);
				}
				return;
			}

			// Live path: the framework's own emission, through HandleAckEnvelope. It does
			// here exactly what the replay branch above does, so the two converge on one
			// piece of code — which is what replay re-performing an act is supposed to
			// mean. A script that forges the sentence is still refused: the gate is only
			// raised by the ack handler.
			if (SymbolTable.DeliveredIngestionInProgress)
			{
				string liveAckId = AckId;
				SymbolTable.MarkTellEnvelopeIdAcked(liveAckId);

				long liveAckEntryId = Program?.EntryId ?? 0;
				if (liveAckEntryId > 0
					&& SymbolTable.TryLookupTellEntryId(liveAckId, out long liveTellEntryId)
					&& SymbolTable.IsSingleTellEntry(liveTellEntryId)
					&& SymbolTable.ActorHandler != null)
				{
					// The ack entry is written only after this statement runs, so its marker
					// waits until that write succeeded: a marker naming an entry the journal
					// never received would elide whatever act later takes that EntryId.
					SymbolTable.ActorHandler.DeferTellPairElision(liveTellEntryId, liveAckEntryId);
				}
				return;
			}

			throw new LanguageException("'delivered' is journaled by the ack handler of the transport, not by user code. It cannot be issued from a script (PerformCommand, PerformQuery, or a Reaction's .Causation.Continue(...) body). Remove the 'delivered' statement from the script.");
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("delivered ");
			AckIdExpression.write(result, databaseType);
			result.Append(" to ");
			WriteNamePosition(result, FromAddresseeExpression, databaseType);
			if (FromAddresseeInstanceId != null)
			{
				result.Append("(");
				FromAddresseeInstanceId.write(result, databaseType);
				result.Append(")");
			}
			result.Append(";");
		}
	}

	// Framework-emitted journal sentence (never user-authored):
	//   undelivered @envelopeId to @addressee;
	// ONE canonical text for every verdict this actor will ever journal, with the
	// values as arguments -- so the Action is minted once and each later verdict is
	// an invocation of it, read through its arguments like any other act.
	// The terminal NON-acknowledgement verdict, the failure-side counterpart of
	// `delivered`: together they make the journal self-sufficient about the FATE of
	// every issued tell. It is LOGICAL — A asserts the absence of an acknowledgement
	// from the addressee, a thing A can truthfully say. Which transport testified
	// (and why: dead-letter vs exhausted retries) is provenance for telemetry, never
	// the journal. Recorded by the transport's failure handler / the recovery pass.
	// `tells to <Name>;` -- the actor declaring an addressee it speaks to.
	//
	// It is a DECLARATION in the strict sense: saying it makes it so, because the
	// speaker has authority over the fact. An actor may say whom IT addresses; it may
	// not say who exists, which is why the sentence carries a name and nothing else --
	// no shape, no arity, no types. Those describe the addressee's own structure, and
	// that is not this actor's to assert. Whatever stands between brackets at the
	// point of utterance is handed to the transport as written; the transport is what
	// decides which subject it denotes.
	//
	// It STATES the cast, it does not add to it: `tells to B, C;` says the actor
	// addresses exactly B and C, and `tells to ;` says it addresses no one. Withdrawing
	// an addressee is therefore the same sentence said again without it -- one
	// construct, no inverse to invent, and a reader sees the whole cast at each
	// declaration. The empty form needs no word of its own: an empty list read from a
	// truncated script is a parse error, and an interpolation that produces one is
	// caught loudly at the next utterance, which then addresses a name the actor no
	// longer declares.
	//
	// The tense carries the force: `tell` is the act, `tells` is the standing
	// disposition. Ordinarily written inside an `upgrade`, so it happens once and is
	// dated; a declaration made at runtime is the same sentence in an ordinary
	// command. Either way it lands in the journal, so replay rebuilds the cast and
	// does not depend on host configuration to read the actor's own sentences back.
	internal sealed class TellsToStatement : TellStatement
	{
		internal IReadOnlyList<string> AddresseeNames { get; }

		internal TellsToStatement(SymbolTable symbolTable, IReadOnlyList<string> addresseeNames)
			: base(symbolTable)
		{
			ArgumentNullException.ThrowIfNull(addresseeNames);
			AddresseeNames = addresseeNames;
		}

		// Replay and the live path do the same thing, because the declaration has no
		// effect beyond itself: it records whom this actor addresses.
		internal override void Execute(ExecutionOutput output)
		{
			SymbolTable.StateDeclaredAddressees(AddresseeNames);
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("tells to ");
			for (int i = 0; i < AddresseeNames.Count; i++)
			{
				if (i > 0) result.Append(", ");
				result.Append(AddresseeNames[i]);
			}
			result.Append(";");
		}
	}

	internal sealed class UndeliveredStatement : TellStatement
	{
		internal AstExpression EnvelopeIdExpression { get; }
		internal AstExpression AddresseeExpression { get; }

		internal string EnvelopeId => AsText(ResolveArgValue(EnvelopeIdExpression));
		internal string Addressee => ResolveNamePosition(AddresseeExpression);

		internal UndeliveredStatement(SymbolTable symbolTable, AstExpression envelopeId, AstExpression addressee)
			: base(symbolTable)
		{
			ArgumentNullException.ThrowIfNull(envelopeId);
			ArgumentNullException.ThrowIfNull(addressee);

			EnvelopeIdExpression = envelopeId;
			AddresseeExpression = addressee;
		}

		// Both children must reach the visitor. A statement that hides a child from the
		// visitor hides it from reference resolution too, and the parameters this
		// sentence carries would then never be marked as parameters at all.
		internal override void Visit(ASTVisitor v)
		{
			base.Visit(v);
			EnvelopeIdExpression.Visit(v);
			AddresseeExpression.Visit(v);
		}

		internal override void Execute(ExecutionOutput output)
		{
			// Replay and the framework's own live emission do the same work, so the two
			// paths cannot drift: rebuild the TERMINAL not-acknowledged state so a later
			// recovery pass does not re-query the transport about an envelope whose fate
			// the journal already records. Idempotent.
			if (SymbolTable.RecoveringState || SymbolTable.UndeliveredIngestionInProgress)
			{
				RecordTerminalVerdict();
				return;
			}

			// Live path: never authored by user code — non-acknowledgement verdicts
			// enter the journal exclusively through the transport's failure handler
			// (ActorHandler.HandleTellFailure) or the post-rehydration recovery pass.
			throw new LanguageException("'undelivered' is journaled by the transport's failure handler / recovery pass, not by user code. It cannot be issued from a script (PerformCommand, PerformQuery, or a Reaction's .Causation.Continue(...) body). Remove the statement from the script.");
		}

		// Register the verdict so a Reaction can observe it. The id and the role reach the
		// matcher as VALUES read from this invocation's arguments, the way every other
		// capture does -- which is what lets the origin react to its own utterance having
		// gone unanswered.
		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
			string envelopeId = EnvelopeId;
			string addressee = Addressee;
			if (string.IsNullOrWhiteSpace(envelopeId) || string.IsNullOrWhiteSpace(addressee)) return;
			patternAst.RegisterUndeliveredStatement(envelopeId, addressee, position++);
		}

		// Terminal-fate precedence: delivered wins over not-delivered. The rule lives in
		// the sentence rather than in the caller's lock, so it holds on replay too --
		// a verdict that lost a race with an acknowledgement cannot flip it later.
		private void RecordTerminalVerdict()
		{
			string envelopeId = EnvelopeId;
			if (string.IsNullOrEmpty(envelopeId)) return;
			if (SymbolTable.IsTellEnvelopeIdAcked(envelopeId)) return;
			SymbolTable.MarkTellEnvelopeIdUndelivered(envelopeId);
		}

		internal override void Write(StringBuilder result, int tabs, DatabaseType databaseType)
		{
			if (WasFiltered) return;
			if (tabs > 0) result.Append(GenerateTabs(tabs));
			result.Append("undelivered ");
			EnvelopeIdExpression.write(result, databaseType);
			result.Append(" to ");
			WriteNamePosition(result, AddresseeExpression, databaseType);
			result.Append(";");
		}
	}
}
