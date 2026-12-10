using System;
using Puppeteer;

namespace Choreography.Theater
{
	public sealed class VerbBuilder
	{
		private readonly Parameters definition = new Parameters();
		private VerbKind kind = VerbKind.Command;
		private string check;
		private string body;

		internal VerbBuilder()
		{
		}

		// Declares the signature with the same Parameters syntax a caller uses to supply
		// values. Only name, type and modifier survive; the values assigned here are ignored.
		public VerbBuilder Requires(Action<Parameters> declare)
		{
			ArgumentNullException.ThrowIfNull(declare);
			declare(definition);
			return this;
		}

		// Declares the signature as the text the journal writes inside `define action (...)`:
		// `[out|inout ]name:type` entries separated by commas.
		public VerbBuilder Requires(string canonicalDeclarations)
		{
			ArgumentNullException.ThrowIfNull(canonicalDeclarations);

			Parameters declared = new Parameters(Parameters.CanonicalDeclarationsToParametersString(canonicalDeclarations));
			foreach (Parameter parameter in declared)
			{
				definition[parameter.ParameterModifier, parameter.Name, parameter.ParameterType] = Placeholder(parameter);
			}
			return this;
		}

		public VerbBuilder Check(string dsl)
		{
			ArgumentNullException.ThrowIfNull(dsl);
			check = dsl;
			kind = VerbKind.CheckThenCommand;
			return this;
		}

		public VerbBuilder Query()
		{
			if (check != null) throw new LanguageException("A verb with a check is a CheckThenCommand; it cannot also be a Query.");
			kind = VerbKind.Query;
			return this;
		}

		public VerbBuilder Does(string dsl)
		{
			ArgumentNullException.ThrowIfNull(dsl);
			body = dsl;
			return this;
		}

		internal Verb Build()
		{
			if (string.IsNullOrWhiteSpace(body)) throw new LanguageException("A Verb has no body. Call Does(...) with the DSL the actor performs.");
			return new Verb(kind, definition, check, body);
		}

		// The Parameters indexer refuses a null In value for a non-nullable type, so a
		// declaration built from text carries a default of the declared type. It is never read.
		private static object Placeholder(Parameter parameter)
		{
			if (parameter.ParameterModifier == Parameter.Out) return null;
			Type type = parameter.ParameterType;
			if (type == typeof(string)) return string.Empty;
			if (type.IsValueType) return Activator.CreateInstance(type);
			return null;
		}
	}
}
