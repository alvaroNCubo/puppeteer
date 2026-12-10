using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer;

namespace Choreography.Theater
{
	// An assembled verb declared by a Role: a business name, the parameters it requires,
	// the DSL body the actor performs and the kind of act it is. The name lives here, on
	// the role, while the journal keeps only the action's identity; the definition of the
	// parameters is a Parameters instance without values, so the signature and the
	// caller's instance are the same type and cannot drift apart.
	//
	// The role never supplies the argument instance. The caller builds it with the usual
	// Parameters syntax and the verb only verifies it against the definition.
	public sealed class Verb
	{
		private readonly VerbKind kind;
		private readonly Parameters definition;
		private readonly string check;
		private readonly string body;

		internal Verb(VerbKind kind, Parameters definition, string check, string body)
		{
			ArgumentNullException.ThrowIfNull(definition);
			ArgumentNullException.ThrowIfNull(body);

			this.kind = kind;
			this.definition = definition;
			this.check = check;
			this.body = body;
		}

		public static Verb Define(Action<VerbBuilder> define)
		{
			ArgumentNullException.ThrowIfNull(define);

			VerbBuilder builder = new VerbBuilder();
			define(builder);
			return builder.Build();
		}

		// The role that declares this verb, and the name of the property that holds it.
		// Both are set once, by the role's constructor.
		public Role Role { get; private set; }

		public string Name { get; private set; }

		public VerbKind Kind => kind;

		public string Check => check;

		public string Body => body;

		public Parameters Definition => definition;

		// The canonical signature, in the same text the journal writes inside
		// `define action <id> (...)`. Two verbs with the same name are the same verb
		// only if this text matches.
		public string ParametersText => definition.UserParametersAsCanonicalText();

		internal Verb Bind(Role role, string name)
		{
			ArgumentNullException.ThrowIfNull(role);
			ArgumentException.ThrowIfNullOrWhiteSpace(name);
			if (Role != null) throw new LanguageException($"Verb '{Name}' already belongs to role '{Role.Name}'. A Verb instance is declared by exactly one role property.");

			Role = role;
			Name = name;
			return this;
		}

		// Checks a caller-supplied instance against the definition: every declared parameter
		// present with the declared type and modifier, In and InOut carrying a value, and no
		// parameter the definition does not declare. Returns the same instance.
		public Parameters Verify(Parameters supplied)
		{
			ArgumentNullException.ThrowIfNull(supplied);

			foreach (Parameter declared in definition)
			{
				if (Parameters.IsSystemNow(declared)) continue;

				Parameter given = supplied.FirstOrDefault(p => string.Equals(p.Name, declared.Name, StringComparison.OrdinalIgnoreCase));
				if (given == null)
				{
					throw new LanguageException($"Verb '{Describe()}' requires parameter '{declared.Name}'.");
				}
				if (Parameter.SignatureCanonicalType(given.ParameterType) != Parameter.SignatureCanonicalType(declared.ParameterType))
				{
					throw new LanguageException($"Verb '{Describe()}': parameter '{declared.Name}' is declared as {declared.ParameterType.Name} and was supplied as {given.ParameterType.Name}.");
				}
				if (given.ParameterModifier != declared.ParameterModifier)
				{
					throw new LanguageException($"Verb '{Describe()}': parameter '{declared.Name}' is declared {ModifierName(declared.ParameterModifier)} and was supplied {ModifierName(given.ParameterModifier)}.");
				}
				if (declared.ParameterModifier != Parameter.Out && given.IsEmpty)
				{
					throw new LanguageException($"Verb '{Describe()}': parameter '{declared.Name}' has no value.");
				}
			}

			foreach (Parameter given in supplied)
			{
				if (Parameters.IsSystemNow(given)) continue;
				if (!definition.ContainsParameter(given.Name))
				{
					throw new LanguageException($"Verb '{Describe()}' does not declare parameter '{given.Name}'.");
				}
			}

			return supplied;
		}

		// The caller supplies the instance; the verb verifies it and is ready to execute.
		public VerbInvocation WithParameters(Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(configure);

			Parameters supplied = new Parameters();
			configure(supplied);
			return WithParameters(supplied);
		}

		public VerbInvocation WithParameters(Parameters supplied)
		{
			ArgumentNullException.ThrowIfNull(supplied);
			return new VerbInvocation(this, Verify(supplied), rented: null);
		}

		// The pooled form: the caller rents the instance from the actor, configures it here,
		// executes, and reads the Out values from the same lease before disposing it. No copy
		// and no write-back are involved; the script works on the rented instance itself.
		//
		//     using (RentedParameter p = e.Actor.RentedParameters())
		//     {
		//         e.As<Reader>().AddAndRead.WithParameters(p, x => { ... }).Execute();
		//         int total = p["total"].GetValue<int>();
		//     }
		public VerbInvocation WithParameters(RentedParameter rented, Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(rented);
			ArgumentNullException.ThrowIfNull(configure);

			configure(rented.Parameters);
			Verify(rented.Parameters);
			return new VerbInvocation(this, supplied: null, rented);
		}

		// The media type of the output Execute returns (see VerbInvocation.MediaType).
		public string MediaType => Host.MediaType;

		// A verb without parameters executes directly.
		public string Execute()
		{
			RequireNoParameters(nameof(Execute));
			return new VerbInvocation(this, supplied: null, rented: null).Execute();
		}

		public Task<string> ExecuteAsync(CancellationToken ct = default)
		{
			RequireNoParameters(nameof(ExecuteAsync));
			return new VerbInvocation(this, supplied: null, rented: null).ExecuteAsync(ct);
		}

		private void RequireNoParameters(string terminator)
		{
			if (definition.Any(p => !Parameters.IsSystemNow(p)))
			{
				throw new LanguageException($"Verb '{Describe()}' requires parameters ({ParametersText}). Call WithParameters(...) before {terminator}().");
			}
		}

		internal IVerbHost Host
		{
			get
			{
				if (Role == null) throw new LanguageException("This Verb belongs to no role. Declare it as a public property of a class deriving from Role.");
				if (Role.Host == null) throw new LanguageException($"Verb '{Describe()}' is not staged. Reach it through performance.As<{Role.GetType().Name}>() instead of the declared role.");
				return Role.Host;
			}
		}

		internal string Describe()
		{
			return Role == null ? Name ?? "(unbound)" : $"{Role.Name}.{Name}";
		}

		private static string ModifierName(int modifier)
		{
			if (modifier == Parameter.In) return "in";
			if (modifier == Parameter.Out) return "out";
			if (modifier == Parameter.InOut) return "inout";
			if (modifier == Parameter.Eval) return "eval";
			return modifier.ToString();
		}
	}
}
