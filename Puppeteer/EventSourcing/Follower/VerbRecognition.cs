using System;
using System.Collections.Generic;

namespace Puppeteer.EventSourcing.Follower
{
	// What a Seek recognises in one verb body, decided by the same matcher that decides it
	// for the journal. The body is matched against the Seek's OnMatch patterns with a probe
	// invocation in which every parameter carries a value that names it, so each $-capture
	// can be traced back to the parameter it reads. Nothing runs: the body is parsed and
	// resolved, never executed, and the probe lives in a symbol table of its own seeded with
	// the types of the actor's memory, so no Reaction is touched.
	internal sealed class VerbRecognition
	{
		internal static readonly VerbRecognition NotAdmitted = new VerbRecognition(false, Array.Empty<CaptureBinding>(), null);

		internal VerbRecognition(bool admitted, IReadOnlyList<CaptureBinding> captures, string refusal)
		{
			ArgumentNullException.ThrowIfNull(captures);

			Admitted = admitted;
			Captures = captures;
			Refusal = refusal;
		}

		internal bool Admitted { get; }

		internal IReadOnlyList<CaptureBinding> Captures { get; }

		// Why the matcher could not decide (for instance, a capture over a value the body
		// computes, which the static matcher only knows by its type). Null when it decided.
		internal string Refusal { get; }

		internal static VerbRecognition Refused(string refusal)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(refusal);
			return new VerbRecognition(false, Array.Empty<CaptureBinding>(), refusal);
		}

		// Gives every probe parameter a value that identifies it, and returns the way back
		// from value to name. A type with no value distinct enough to identify a parameter
		// (bool, an enum, a domain type) keeps its default and is left out of the map, so a
		// capture over it reports the value rather than a parameter.
		internal static Dictionary<object, string> FillProbe(Parameters probe)
		{
			ArgumentNullException.ThrowIfNull(probe);

			Dictionary<object, string> names = new Dictionary<object, string>();
			int ordinal = 0;
			foreach (Parameter parameter in new List<Parameter>(probe))
			{
				if (Parameters.IsSystemNow(parameter) || parameter.ParameterModifier == Parameter.Out) continue;

				ordinal++;
				object value = ProbeValue(parameter.ParameterType, parameter.Name, ordinal);
				if (value == null) continue;

				probe[parameter.Name, parameter.ParameterType] = value;
				names[value] = parameter.Name;
			}
			return names;
		}

		private static object ProbeValue(Type type, string name, int ordinal)
		{
			const long Base = 7_000_000;
			if (type == typeof(string)) return "<" + name + ">";
			if (type == typeof(int)) return (int)(Base + ordinal);
			if (type == typeof(long)) return Base + ordinal;
			if (type == typeof(short)) return (short)(7_000 + ordinal);
			if (type == typeof(decimal)) return (decimal)(Base + ordinal);
			if (type == typeof(double)) return (double)(Base + ordinal);
			if (type == typeof(DateTime)) return new DateTime(2000, 1, 1).AddTicks(Base + ordinal);
			return null;
		}
	}

	// One $-capture of a recognised verb: the parameter whose probe value it captured, or,
	// when the position holds anything else (a literal, a value no probe identifies), the
	// value itself with no parameter.
	internal readonly record struct CaptureBinding(string Capture, string Parameter, object Value);
}
