using System;
using System.Collections.Generic;

namespace Puppeteer
{
	// The user parameter list of an Action, frozen when the Action enters the command cache: the
	// name, type and modifier of each slot, in binding order, the system Now excluded. It is the
	// half of an Action's identity that the body text does not carry.
	//
	// The journal records an invocation's arguments by position against the parameter list its
	// Define declared, while a live call binds its values by name. Two calls of one body that bind
	// different lists (another count, order, name, type or modifier) therefore cannot share a
	// Define: both run correctly live, but the replay reads one call's arguments against the other
	// call's list, cannot load them and skips the entry. Keying the Action by body AND shape gives
	// each list its own Define, so every invocation is journaled under a list that reads it back.
	//
	// The modifier is compared the way a Define header records it: Out and InOut are distinct, In
	// and Eval both read back as In. A finer distinction would mint a second Action for a shape the
	// replayed Define cannot tell apart from the first.
	internal sealed class ParameterShape
	{
		private readonly string[] names;
		private readonly Type[] types;
		private readonly int[] modifiers;

		internal ParameterShape(Parameters parameters)
		{
			ArgumentNullException.ThrowIfNull(parameters);

			var names = new List<string>();
			var types = new List<Type>();
			var modifiers = new List<int>();
			foreach (Parameter parameter in parameters)
			{
				if (Parameters.IsSystemNow(parameter)) continue;
				names.Add(parameter.Name);
				types.Add(parameter.ParameterType);
				modifiers.Add(HeaderModifier(parameter.ParameterModifier));
			}
			this.names = names.ToArray();
			this.types = types.ToArray();
			this.modifiers = modifiers.ToArray();
		}

		internal int Count => names.Length;

		internal bool Matches(int position, Parameter parameter)
		{
			ArgumentNullException.ThrowIfNull(parameter);
			if (position < 0 || position >= names.Length) throw new LanguageException($"Shape position {position} is out of range.");

			if (!string.Equals(names[position], parameter.Name, StringComparison.OrdinalIgnoreCase)) return false;
			if (modifiers[position] != HeaderModifier(parameter.ParameterModifier)) return false;
			if (types[position] == parameter.ParameterType) return true;
			return string.Equals(Parameters.CanonicalTypeName(types[position]), Parameters.CanonicalTypeName(parameter.ParameterType), StringComparison.Ordinal);
		}

		internal bool SameAs(ParameterShape other)
		{
			ArgumentNullException.ThrowIfNull(other);
			if (other.names.Length != names.Length) return false;
			for (int position = 0; position < names.Length; position++)
			{
				if (!string.Equals(names[position], other.names[position], StringComparison.OrdinalIgnoreCase)) return false;
				if (modifiers[position] != other.modifiers[position]) return false;
				if (types[position] == other.types[position]) continue;
				if (!string.Equals(Parameters.CanonicalTypeName(types[position]), Parameters.CanonicalTypeName(other.types[position]), StringComparison.Ordinal)) return false;
			}
			return true;
		}

		private static int HeaderModifier(int parameterModifier)
		{
			if (parameterModifier == Parameter.Out || parameterModifier == Parameter.InOut) return parameterModifier;
			return Parameter.In;
		}
	}
}
