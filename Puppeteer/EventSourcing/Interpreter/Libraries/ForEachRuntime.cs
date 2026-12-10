using System;
using System.Collections;
using System.Collections.Generic;

namespace Puppeteer.EventSourcing.Interpreter.Libraries
{
	// The runtime half of 'foreach': it turns whatever the repertoire returned
	// into the fixed, finite sequence the loop walks.
	//
	// Two properties of an act depend on this and on nothing else:
	//
	//   * the set a loop iterates is decided when the loop OPENS. The body may
	//     hand the same collection back to the repertoire and have it grow or
	//     shrink; what the loop walks is what was there at the opening, so the
	//     act's extent is not rewritten while the act runs and no enumerator
	//     invalidation can reach it.
	//   * the act TERMINATES. Nothing in a sequence's type says how long it
	//     enumerates -- an ICollection may answer Count and still produce
	//     elements without end -- so finitude cannot be asked of the type and
	//     is enforced here, by counting, against a budget that belongs to the
	//     whole act. A command runs under the write lock, so an act that never
	//     ends is not one slow act: it is a subject that performs nothing ever
	//     again.
	//
	// The budget is charged ONCE per loop, for the size of the snapshot taken,
	// which is why a turn costs nothing to police and why nested loops still
	// accumulate: an inner loop charges again every time it opens.
	//
	// Replay never refuses. An act admitted when it was performed is part of the
	// record, and a record that cannot be re-read is not a record; a budget
	// lowered later must not make a journal unreplayable.
	internal static class ForEachRuntime
	{
		// The default budget is derived, not chosen: at the measured cost of a
		// turn, this is the count beyond which the engine alone would hold the
		// write lock long enough for every caller queued behind it to read the
		// subject as hung. See the iteration-cost benchmark in the test suite.
		internal const long DEFAULT_MAX_TURNS_PER_ACT = 1_000_000;

		// The budget in force while the subject is rebuilding itself from its
		// own record.
		internal const long UNLIMITED = 0;

		internal static long TurnLimitOf(SymbolTable symbolTable)
		{
			if (symbolTable == null) return DEFAULT_MAX_TURNS_PER_ACT;
			if (symbolTable.RecoveringState) return UNLIMITED;
			return symbolTable.MaxForEachTurnsPerAct;
		}

		// The element type as the VALUE knows it. The static type of the
		// expression is not always available (a late-bound receiver says only
		// 'object'), and the enumerator alone cannot answer for a source whose
		// enumerator is a compiler-generated state machine: those carry no
		// generic argument at all, and reading one off them is an index error,
		// not an element type.
		internal static Type ElementTypeOf(object source)
		{
			ArgumentNullException.ThrowIfNull(source);

			Type sourceType = source.GetType();
			if (sourceType.IsArray) return sourceType.GetElementType();

			foreach (Type implemented in sourceType.GetInterfaces())
			{
				if (implemented.IsGenericType && implemented.GetGenericTypeDefinition() == typeof(IEnumerable<>))
				{
					return implemented.GetGenericArguments()[0];
				}
			}

			// A source that carries no IEnumerable<T> may still hand out a typed
			// enumerator -- an untyped collection backed by a typed one. The
			// enumerator's generic argument names the element there; where it has
			// none, the element is known only as object.
			IEnumerator enumerator = ((IEnumerable)source).GetEnumerator();
			Type[] enumeratorArguments = enumerator.GetType().GenericTypeArguments;
			return enumeratorArguments.Length > 0 ? enumeratorArguments[0] : typeof(object);
		}

		// Typed snapshot: taken when the expression's static type names its
		// element, which is the compiled path's normal case.
		internal static List<T> Snapshot<T>(IEnumerable<T> source, Output ledger, SymbolTable symbolTable, string collection)
		{
			if (source == null) throw new LanguageException("The value of the 'foreach' expression is neither a List nor an IEnumerable.");
			ArgumentNullException.ThrowIfNull(ledger);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(collection);

			long limit = TurnLimitOf(symbolTable);
			long allowance = AllowanceOf(ledger, limit);

			List<T> snapshot = new List<T>(CapacityFor(source as ICollection<T>, allowance, limit, ledger, collection));
			foreach (T element in source)
			{
				if (snapshot.Count >= allowance) throw Refusal(collection, limit, ledger.ForEachTurns);
				snapshot.Add(element);
			}

			ledger.AddForEachTurns(snapshot.Count);
			return snapshot;
		}

		// Untyped snapshot: taken when only the value can say what it is -- an
		// untyped collection, or a receiver resolved at run time.
		internal static List<object> Snapshot(object source, Output ledger, SymbolTable symbolTable, string collection)
		{
			if (!(source is IEnumerable enumerable)) throw new LanguageException("The value of the 'foreach' expression is neither a List nor an IEnumerable.");
			ArgumentNullException.ThrowIfNull(ledger);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(collection);

			long limit = TurnLimitOf(symbolTable);
			long allowance = AllowanceOf(ledger, limit);

			List<object> snapshot = new List<object>(CapacityFor(source as ICollection, allowance, limit, ledger, collection));
			foreach (object element in enumerable)
			{
				if (snapshot.Count >= allowance) throw Refusal(collection, limit, ledger.ForEachTurns);
				snapshot.Add(element);
			}

			ledger.AddForEachTurns(snapshot.Count);
			return snapshot;
		}

		private static long AllowanceOf(Output ledger, long limit)
		{
			if (limit == UNLIMITED) return long.MaxValue;
			long left = limit - ledger.ForEachTurns;
			return left > 0 ? left : 0;
		}

		// A declared count is worth a fast refusal and a right-sized list, and
		// nothing more: it is what the collection SAYS, and the copy below still
		// counts what it actually yields.
		private static int CapacityFor(ICollection counted, long allowance, long limit, Output ledger, string collection)
		{
			if (counted == null) return 0;
			if (counted.Count > allowance) throw Refusal(collection, limit, ledger.ForEachTurns);
			return counted.Count;
		}

		private static int CapacityFor<T>(ICollection<T> counted, long allowance, long limit, Output ledger, string collection)
		{
			if (counted == null) return 0;
			if (counted.Count > allowance) throw Refusal(collection, limit, ledger.ForEachTurns);
			return counted.Count;
		}

		// The refusal is the ONLY signal: there is no warning ahead of it to go
		// looking for. So it carries what the author needs to tell one oversized
		// loop from an act that had already spent its budget on earlier ones.
		private static LanguageException Refusal(string collection, long limit, long alreadySpent)
		{
			return new LanguageException(
				$"The 'foreach' over '{collection}' exceeds the budget of {limit} turns for one act ({alreadySpent} already spent by earlier loops in this act). " +
				$"An act holds the subject while it runs, so its extent is bounded; raise {nameof(Actor)}.{nameof(Actor.MaxForEachTurnsPerAct)} if the act is meant to walk a longer sequence.");
		}
	}
}
