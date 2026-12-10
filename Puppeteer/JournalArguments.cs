using System;
using System.Collections.Generic;
using System.Text;

namespace Puppeteer
{
	// The arguments blob of a command's journal row, serialized in two steps.
	//
	// The blob must hold the values the command RECEIVED when its Program started, because
	// that is exactly what the replay hands to the same Program. Serializing after the Program
	// ran broke that: an InOut slot was journaled with the RESULT the body left in it, so the
	// replay started from the output and applied the body's rewrite a second time. It also
	// meant a value the writer could not serialize failed AFTER the actor had already been
	// mutated, leaving memory ahead of the journal.
	//
	// The command receives the caller's values (a check-then-command restores them before the
	// command), except for Eval slots, whose value is computed from the actor's state under the
	// write lock. So the blob is built BEFORE the write lock, from the caller's values, while
	// requests are still parallel; a command whose arguments cannot be journaled is refused
	// there, before anything runs. Complete() runs under the lock right before the Program and
	// writes only the Eval slots into their positions; a command without Eval pays nothing
	// there but a shape check. Out slots are always the '?' placeholder.
	internal sealed class JournalArguments
	{
		internal static readonly JournalArguments NotJournaled = new JournalArguments();

		private readonly List<Parameter> source;
		private readonly Parameters owner;
		private readonly DatabaseType databaseType;
		private readonly Parameter[] slots;
		private readonly string[] fragments;
		private readonly bool hasEvalSlot;
		private readonly string prepared;
		private string completed;

		private JournalArguments()
		{
			source = new List<Parameter>();
			owner = null;
			slots = Array.Empty<Parameter>();
			fragments = Array.Empty<string>();
			prepared = string.Empty;
		}

		internal JournalArguments(List<Parameter> source, Parameters owner, DatabaseType databaseType)
		{
			ArgumentNullException.ThrowIfNull(source);
			ArgumentNullException.ThrowIfNull(owner);
			if (databaseType < 0) throw new ArgumentOutOfRangeException(nameof(databaseType));

			this.source = source;
			this.owner = owner;
			this.databaseType = databaseType;

			List<Parameter> userSlots = new List<Parameter>(source.Count);
			foreach (Parameter parameter in source)
			{
				if (Parameters.IsSystemNow(parameter)) continue;
				userSlots.Add(parameter);
			}
			slots = userSlots.ToArray();
			fragments = new string[slots.Length];

			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < slots.Length; i++)
			{
				Parameter slot = slots[i];
				if (slot.ParameterModifier == Parameter.Eval)
				{
					hasEvalSlot = true;
					continue;
				}
				sb.Clear();
				owner.WriteArgument(slot, sb, databaseType);
				fragments[i] = sb.ToString();
			}
			if (!hasEvalSlot) prepared = string.Join(',', fragments);
		}

		internal string Value => completed ?? throw new LanguageException("The journal arguments were not completed before the command ran.");

		internal void Complete()
		{
			if (ReferenceEquals(this, NotJournaled)) throw new LanguageException("A command that is journaled requires its prepared journal arguments.");

			if (!SameSlotsAsSource())
			{
				completed = owner.ArgumentsAsString(databaseType);
				return;
			}

			if (!hasEvalSlot)
			{
				completed = prepared;
				return;
			}

			StringBuilder sb = new StringBuilder();
			for (int i = 0; i < slots.Length; i++)
			{
				if (i > 0) sb.Append(',');
				if (slots[i].ParameterModifier == Parameter.Eval) owner.WriteArgument(slots[i], sb, databaseType);
				else sb.Append(fragments[i]);
			}
			completed = sb.ToString();
		}

		// The set may only have gained the system Now slot since preparation; any other change
		// in its shape falls back to serializing the whole set under the lock.
		private bool SameSlotsAsSource()
		{
			int index = 0;
			foreach (Parameter parameter in source)
			{
				if (Parameters.IsSystemNow(parameter)) continue;
				if (index >= slots.Length || !ReferenceEquals(slots[index], parameter)) return false;
				index++;
			}
			return index == slots.Length;
		}
	}
}
