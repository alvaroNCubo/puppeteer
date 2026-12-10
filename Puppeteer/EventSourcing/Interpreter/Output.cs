using Puppeteer.EventSourcing.Interpreter.Formatters;
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace Puppeteer.EventSourcing.Interpreter
{
	/// <summary>
	/// Shim around an <see cref="IOutputFormatter"/> that preserves the legacy
	/// Output API the interpreter and reflection-Expression code paths bind
	/// to. All byte-emission lives in the formatter; this class only:
	/// holds the sink, EWI accumulator, and the active formatter instance;
	/// delegates each method to the formatter; preserves the legacy
	/// "{}" → "" collapse in <see cref="ToString"/>; and gates everything on
	/// <see cref="writeOutput"/> (the no-output / rehydrating mode).
	///
	/// <para>
	/// The 25+ typed <c>Append(ReadOnlySpan&lt;char&gt;, T)</c> overloads MUST
	/// keep their exact signatures: <c>OutputStatementBase</c> caches them by
	/// reflection at type-load time and the compiled Expression tree binds
	/// directly to them.
	/// </para>
	/// </summary>
	internal class Output
	{
		private readonly bool writeOutput = true;
		private StringBuilder sink;
		private IOutputFormatter formatter;
		private List<Tuple<string, string>> ewis;
		private RentedOutput capture;

		private static readonly IOutputFormatter DefaultPrototype = new JsonFormatter();

		private Output(bool withOutput)
		{
			this.writeOutput = withOutput;

			if (writeOutput)
			{
				sink = new StringBuilder();
				ewis = new List<Tuple<string, string>>();
				formatter = new JsonFormatter();
				formatter.BeginDocument(sink);
			}
		}

		/// <summary>
		/// Install the matching formatter for the given prototype, reusing
		/// the existing instance if the type already matches (Reset) or
		/// swapping to a fresh instance via prototype.CreateNew(). Always
		/// re-initializes the sink with formatter.BeginDocument. Called by
		/// the ExecutionOutput pool on Rent.
		/// </summary>
		internal void InstallFormatter(IOutputFormatter prototype)
		{
			if (!writeOutput) return;
			var actualPrototype = prototype ?? DefaultPrototype;
			if (formatter == null || formatter.GetType() != actualPrototype.GetType())
			{
				formatter = actualPrototype.CreateNew();
			}
			else
			{
				formatter.Reset();
			}
			sink.Clear();
			formatter.BeginDocument(sink);
			ewis.Clear();
		}

		// Per-thread pool. The previous shared ConcurrentStack<Output> design
		// looked thread-safe at the collection level (atomic TryPop/Push) but
		// leaked Output instances across threads — a parallel PerformQuery
		// sweep on one thread could corrupt an Output's StringBuilder via
		// concurrent Clear+Append on the same instance, and the corrupted
		// instance would survive in the static pool to poison later (even
		// sequential) tests. The two FlakyInCI tests (ActorV2 thread-safety
		// + Saga joint history) both reproduced the same bug from this root.
		// A ThreadLocal stack keeps the per-call allocation savings without
		// any cross-thread sharing of the rented instance.
		private class OutputPool
		{
			private readonly ThreadLocal<Stack<Output>> _objects = new ThreadLocal<Stack<Output>>(() => new Stack<Output>());
			private readonly bool _withOutput;
			private readonly int _maxPoolSize;

			internal OutputPool(bool withOutput, int maxPoolSize = ActorHandler.MAX_NORMAL_LOAD_POOL_SIZE)
			{
				if (maxPoolSize <= 0) throw new LanguageException($"{nameof(OutputPool)} maxPoolSize {maxPoolSize} must be greater than 0.");

				_withOutput = withOutput;
				_maxPoolSize = maxPoolSize;
			}

			internal Output Rent()
			{
				var stack = _objects.Value;
				if (stack.Count > 0) return stack.Pop();
				return new Output(withOutput: _withOutput);
			}

			internal void Return(Output item)
			{
				ArgumentNullException.ThrowIfNull(item);
				var stack = _objects.Value;
				if (stack.Count < _maxPoolSize)
				{
					item.Clear();
					stack.Push(item);
				}
			}
		}

		private static readonly OutputPool _withOutputPool = new OutputPool(withOutput: true);
		private static readonly OutputPool _withoutOutputPool = new OutputPool(withOutput: false);

		internal static Output RentWithOutput()
		{
			var result = _withOutputPool.Rent();
			// Install the active formatter (if any) — mirrors ExecutionOutputPool.Rent.
			// The compiled-mode path (Program.ExecuteExpression) rents an Output
			// directly (no ExecutionOutput wrapper), so without this call the
			// FormatterContext push from StageManagerV2.PerformQry / PerformCmd would not
			// reach the renderer and output would always fall back to default JSON.
			result.InstallFormatter(Formatters.FormatterContext.Active);
			return result;
		}

		internal static Output RentWithoutOutput()
		{
			var result = _withoutOutputPool.Rent();
			result.InstallFormatter(Formatters.FormatterContext.Active);
			return result;
		}

		internal static void Return(Output rentedOutput)
		{
			if (rentedOutput.writeOutput)
			{
				_withOutputPool.Return(rentedOutput);
			}
			else
			{
				_withoutOutputPool.Return(rentedOutput);
			}
		}

		// ── Document lifecycle ─────────────────────────────────────────────

		internal void Clear()
		{
			forEachTurns = 0;
			if (writeOutput)
			{
				formatter.Reset();
				sink.Clear();
				formatter.BeginDocument(sink);
				ewis.Clear();
			}
		}

		internal void Finish()
		{
			if (writeOutput)
			{
				// EWIs go inside the document, before EndDocument.
				if (ewis.Count > 0)
				{
					formatter.BeginEwis();
					foreach (var ewi in ewis)
					{
						formatter.Ewi(ewi.Item1, ewi.Item2);
					}
					formatter.EndEwis();
				}
				formatter.EndDocument();
			}
		}

		// ── Turn ledger (the act's iteration budget) ───────────────────────
		//
		// An Output is rented per execution and returned when it ends, so it is
		// the one object whose lifetime IS the act's — which is what a budget
		// spanning every loop of the act needs. The count is charged once per
		// loop, against the size of the sequence snapshot the loop will walk,
		// so nesting accumulates (an inner loop charges again on each opening)
		// and a turn itself costs nothing to police. ForEachRuntime owns the
		// policy; this only keeps the tally.

		private long forEachTurns;

		internal long ForEachTurns => forEachTurns;

		internal void AddForEachTurns(long turns)
		{
			if (turns < 0) throw new LanguageException($"{nameof(AddForEachTurns)} cannot charge a negative number of turns ({turns}).");
			forEachTurns += turns;
		}

		// ── Collection (foreach-block) ─────────────────────────────────────

		internal void OpenForEach(string alias)
		{
			ArgumentNullException.ThrowIfNull(alias);
			if (writeOutput) formatter.BeginCollection(alias.AsSpan());
		}

		internal void CloseForEach(string alias)
		{
			if (writeOutput) formatter.EndCollection(alias.AsSpan());
		}

		internal void BeginForEachMoveNext()
		{
			if (writeOutput) formatter.BeginCollectionItem();
		}

		internal void EndForEachMoveNext()
		{
			if (writeOutput) formatter.EndCollectionItem();
		}

		// ── Document introspection ─────────────────────────────────────────

		internal bool IsWriting => writeOutput;

		internal StringBuilder Outputs => sink;

		internal bool IsEmpty() => writeOutput && formatter.IsDocumentEmpty;

		// ── EWIs (held in Output; formatter renders them) ──────────────────

		internal bool HasEWIS()
		{
			return this.writeOutput && ewis.Count > 0;
		}

		// True iff any accumulated EWI is of a blocking severity (Error/Warning).
		// Information is rendered as "Message" (see EWI.Execute) and is advisory —
		// it never conditions a check/`when:` guard. Mirrors EWI.IsBlocking at the
		// rendered-tag level.
		internal bool HasBlockingEWI()
		{
			if (!writeOutput) return false;
			foreach (var ewi in ewis)
			{
				if (ewi.Item1 == "Error" || ewi.Item1 == "Warning") return true;
			}
			return false;
		}

		internal void AddEWI(string type, string value)
		{
			if (writeOutput) ewis.Add(new Tuple<string, string>(type, value));
		}

		// ── Typed Append overloads (preserve EXACT signatures for the ──────
		// ── reflection cache in OutputStatementBase). ──────────────────────

		internal void Append(ReadOnlySpan<char> alias, bool value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, string value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, int value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, double value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, long value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, DateTime value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, decimal value)
		{
			if (writeOutput) formatter.Field(alias, value);
		}

		internal void Append(ReadOnlySpan<char> alias, object values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, object[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<object> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<object> values) => AppendPrivate(alias, values);

		internal void Append(string alias, object[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<object> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<object> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<object> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, int[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<int> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<int> values) => AppendPrivate(alias, values);

		internal void Append(string alias, int[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<int> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<int> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<int> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, double[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<double> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<double> values) => AppendPrivate(alias, values);

		internal void Append(string alias, double[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<double> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<double> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<double> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, decimal[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<decimal> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<decimal> values) => AppendPrivate(alias, values);

		internal void Append(string alias, decimal[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<decimal> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<decimal> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<decimal> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, bool[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<bool> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<bool> values) => AppendPrivate(alias, values);

		internal void Append(string alias, bool[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<bool> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<bool> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<bool> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, string[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<string> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<string> values) => AppendPrivate(alias, values);

		internal void Append(string alias, string[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<string> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<string> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<string> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		internal void Append(ReadOnlySpan<char> alias, DateTime[] values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, List<DateTime> values) => AppendPrivate(alias, values);
		internal void Append(ReadOnlySpan<char> alias, IEnumerable<DateTime> values) => AppendPrivate(alias, values);

		internal void Append(string alias, DateTime[] values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, List<DateTime> values) => AppendPrivate(alias.AsSpan(), values);
		internal void Append(string alias, IEnumerable<DateTime> values) => AppendPrivate(alias.AsSpan(), values);

		private void AppendPrivate(ReadOnlySpan<char> alias, IEnumerable<DateTime> values)
		{
			if (writeOutput) formatter.Field(alias, values);
		}

		// ── Single-char Append (legacy public API) ─────────────────────────

		internal void Append(string alias, char text)
		{
			if (writeOutput) formatter.Field(alias.AsSpan(), text);
		}

		// ── Raw splice (JSON-only escape hatch used by EvalStatement V1) ───
		//
		// Slice of a string into the sink. Used by EvalStatement.cs:46 to
		// strip the wrapping "{}" of a JSON sub-document and embed its
		// fields at the parent's cursor. Phase 4 will gate this off for
		// non-JSON formatters (V2 grammar already rejects eval-as-statement,
		// so by construction this is never reached under V2 + non-JSON
		// formatter pairing).

		internal void Append(string stream, int startIndex, int count)
		{
			if (writeOutput) formatter.RawSplice(stream, startIndex, count);
		}

		// ── Materialize — the document as a string, or into a rented buffer ──
		//
		// The compiled body and the interpreter both end by materializing the
		// document. With a capture installed the document is copied into the
		// caller's pooled buffer instead of becoming a string, and the returned
		// string is empty. The capture is installed and released by whoever
		// rented this Output, around one execution; Clear does not touch it
		// because the compiled body starts by clearing.

		internal void InstallCapture(RentedOutput target)
		{
			ArgumentNullException.ThrowIfNull(target);
			if (capture != null) throw new LanguageException("An Output already captures into another document.");
			capture = target;
		}

		internal void ReleaseCapture()
		{
			capture = null;
		}

		internal string Materialize()
		{
			if (capture == null) return ToString();

			if (!writeOutput)
			{
				capture.FillEmpty();
			}
			else
			{
				bool collapses = formatter.CollapseEmptyToString && sink.Length == 2 && sink[0] == '{' && sink[1] == '}';
				capture.Fill(sink, collapses ? 0 : sink.Length);
			}
			return string.Empty;
		}

		// ── ToString — preserve legacy "{}" → "" collapse ──────────────────

		public override string ToString()
		{
			if (!writeOutput) return "";
			var result = sink.ToString();
			if (formatter.CollapseEmptyToString && result == "{}") return "";
			return result;
		}
	}
}
