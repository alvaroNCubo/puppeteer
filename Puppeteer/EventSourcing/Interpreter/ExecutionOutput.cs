using Puppeteer.EventSourcing.Interpreter.Formatters;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Puppeteer.EventSourcing.Interpreter
{
	internal class ExecutionOutput
	{
		private readonly Output printBuffer;
		private readonly bool writeOutput;

		private ExecutionOutput(bool withOutput)
		{
			writeOutput = withOutput;
			printBuffer = withOutput ? Output.RentWithOutput() : Output.RentWithoutOutput();
		}

		internal Output PrintBuffer => printBuffer;

		// The act's iteration budget is tallied on the print buffer.
		internal Output TurnLedger => printBuffer;

		internal bool IsWriting => writeOutput;

		internal void Clear()
		{
			printBuffer.Clear();
		}

		/// <summary>
		/// Install the formatter on the inner Output. Called by the
		/// pool's Rent path; propagates the active <see cref="FormatterContext"/>
		/// down to byte-emission level.
		/// </summary>
		internal void InstallFormatter(IOutputFormatter prototype)
		{
			printBuffer.InstallFormatter(prototype);
		}

		internal void Finish()
		{
			printBuffer.Finish();
		}

		internal string GetPrintJson() => printBuffer.ToString();

		internal bool HasEWIS() => printBuffer.HasEWIS();

		// True iff the check emitted an EWI that conditions the command (Error/Warning).
		internal bool HasBlockingEWI() => printBuffer.HasBlockingEWI();

		public override string ToString() => GetPrintJson();

		internal void OpenForEach(string variableName)
		{
			printBuffer.OpenForEach(variableName);
		}

		internal void BeginForEachMoveNext()
		{
			printBuffer.BeginForEachMoveNext();
		}

		internal void EndForEachMoveNext()
		{
			printBuffer.EndForEachMoveNext();
		}

		internal void CloseForEach(string variableName)
		{
			printBuffer.CloseForEach(variableName);
		}

		// Per-thread pool. The previous shared ConcurrentStack<ExecutionOutput>
		// design had a fatal double-return bug compounded by cross-thread
		// sharing:
		//   * Return() pushed the ExecutionOutput to one pool while ALSO
		//     pushing its inner printBuffer to the OutputPool
		//     (Output.Return) — so the same Output instance was tracked by
		//     two pools at once. A later Rent from either pool could hand
		//     out an Output already aliased to a still-live ExecutionOutput,
		//     producing concurrent StringBuilder mutation from two callers.
		// The fix is two-fold: keep the inner Outputs as the private property
		// of their owning ExecutionOutput (no separate Output.Return), and
		// thread-local the pool so renters never inherit state another thread
		// is still using.
		private class ExecutionOutputPool
		{
			private readonly ThreadLocal<Stack<ExecutionOutput>> _objects = new ThreadLocal<Stack<ExecutionOutput>>(() => new Stack<ExecutionOutput>());
			private readonly bool _withOutput;
			private readonly int _maxPoolSize;

			internal ExecutionOutputPool(bool withOutput, int maxPoolSize = ActorHandler.MAX_NORMAL_LOAD_POOL_SIZE)
			{
				if (maxPoolSize <= 0) throw new LanguageException($"{nameof(ExecutionOutputPool)} maxPoolSize must be greater than 0.");
				_withOutput = withOutput;
				_maxPoolSize = maxPoolSize;
			}

			internal ExecutionOutput Rent()
			{
				var stack = _objects.Value;
				ExecutionOutput item = stack.Count > 0
					? stack.Pop()
					: new ExecutionOutput(withOutput: _withOutput);
				// Install the active formatter (if any) on the inner Outputs
				// before handing the ExecutionOutput out. FormatterContext.Active
				// is null when no Push has happened on this thread → defaults
				// to JsonFormatter inside InstallFormatter.
				item.InstallFormatter(FormatterContext.Active);
				return item;
			}

			internal void Return(ExecutionOutput item)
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

		private static readonly ExecutionOutputPool _withOutputPool = new ExecutionOutputPool(withOutput: true);
		private static readonly ExecutionOutputPool _withoutOutputPool = new ExecutionOutputPool(withOutput: false);

		internal static ExecutionOutput RentWithOutput()
		{
			return _withOutputPool.Rent();
		}

		internal static ExecutionOutput RentWithoutOutput()
		{
			return _withoutOutputPool.Rent();
		}

		internal static void Return(ExecutionOutput rentedOutput)
		{
			ArgumentNullException.ThrowIfNull(rentedOutput);

			// NOTE: do NOT call Output.Return(rentedOutput.printBuffer) here.
			// The inner Outputs are property-of the ExecutionOutput; they
			// stay attached for its whole lifecycle. Clear() (invoked inside
			// the pool's Return) resets both. Returning them to OutputPool
			// in addition created a double-ownership window that races under
			// parallel PerformQuery.

			if (rentedOutput.writeOutput)
			{
				_withOutputPool.Return(rentedOutput);
			}
			else
			{
				_withoutOutputPool.Return(rentedOutput);
			}
		}
	}
}
