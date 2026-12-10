using System;
using System.Collections.Generic;
using System.Reflection;
using Puppeteer;

namespace Choreography.Theater
{
	// A Role declares what a subject can do: the domains it knows and the verbs it
	// assembles over them. It carries no transport, no output target and no formatter;
	// those belong to the Binding a Performance stages the role through.
	//
	// A concrete role is a class. Each Verb is a public property initialised with
	// Verb.Define(...), and each composed role is a public property holding an instance
	// of another Role. Property initialisers run before the base constructor, so this
	// constructor already finds both and binds every verb to the name of its property.
	// The compiler therefore resolves `staged.SomeVerb`; no verb is ever named by string.
	//
	// The same class plays two parts. The instance registered with Plays is the
	// declaration and is never staged. The instances As<TRole>() and Via<TBinding>()
	// return are copies staged on one Performance face, and only those can execute.
	public abstract class Role
	{
		private readonly HashSet<Assembly> domains = new HashSet<Assembly>();
		private readonly List<Verb> verbs = new List<Verb>();
		private readonly List<Role> composes = new List<Role>();

		protected Role(params Assembly[] domains)
		{
			ArgumentNullException.ThrowIfNull(domains);

			Name = GetType().Name;

			// An override occupies its base slot, so reflection yields it once; a property hidden
			// with `new` yields both declarations under one name, and the most derived one wins.
			Dictionary<string, PropertyInfo> byName = new Dictionary<string, PropertyInfo>(StringComparer.Ordinal);
			foreach (PropertyInfo property in GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
			{
				if (property.GetIndexParameters().Length > 0 || !property.CanRead) continue;
				if (property.PropertyType != typeof(Verb) && !typeof(Role).IsAssignableFrom(property.PropertyType)) continue;

				if (!byName.TryGetValue(property.Name, out PropertyInfo seen) || seen.DeclaringType.IsAssignableFrom(property.DeclaringType))
				{
					byName[property.Name] = property;
				}
			}

			foreach (PropertyInfo property in byName.Values)
			{
				if (property.PropertyType == typeof(Verb))
				{
					Verb verb = (Verb)property.GetValue(this);
					if (verb == null) throw new LanguageException($"Role '{Name}': verb property '{property.Name}' is null. Initialise it with Verb.Define(...).");
					verbs.Add(verb.Bind(this, property.Name));
				}
				else if (typeof(Role).IsAssignableFrom(property.PropertyType))
				{
					Role facet = (Role)property.GetValue(this);
					if (facet == null) throw new LanguageException($"Role '{Name}': composed role property '{property.Name}' is null. Initialise it with a new instance.");
					composes.Add(facet);
				}
			}

			foreach (Assembly domain in domains)
			{
				ArgumentNullException.ThrowIfNull(domain);
				this.domains.Add(domain);
			}
			foreach (Role facet in composes) this.domains.UnionWith(facet.Domains);

			if (this.domains.Count == 0)
			{
				throw new LanguageException($"Role '{Name}' knows no domain. Pass the domain assemblies to the base constructor or compose a role that has them.");
			}
		}

		public string Name { get; }

		public IReadOnlySet<Assembly> Domains => domains;

		public IReadOnlyList<Verb> Verbs => verbs;

		public IReadOnlyList<Role> Composes => composes;

		// This role and, recursively, the roles it composes. As<TRole>() searches these.
		public IEnumerable<Role> Facets
		{
			get
			{
				yield return this;
				foreach (Role facet in composes)
				{
					foreach (Role nested in facet.Facets) yield return nested;
				}
			}
		}

		// The Performance that owns the roles and bindings this staged copy resolves against.
		// Null on a declaration, and on a copy staged on a Stage (which has no bindings).
		public PerformanceV2 Performance { get; private set; }

		// Where the verbs of this staged copy execute: the owning Performance itself, the face
		// a Binding realised, or a Stage. Null on a declaration.
		internal IVerbHost Host { get; private set; }

		public bool IsStaged => Host != null;

		internal void Stage(PerformanceV2 owner, PerformanceV2 face)
		{
			ArgumentNullException.ThrowIfNull(owner);
			ArgumentNullException.ThrowIfNull(face);

			Performance = owner;
			Host = face;
			foreach (Role facet in composes) facet.Stage(owner, face);
		}

		// Staged on a host that is not a Performance: its verbs execute there, and no binding
		// can restage it.
		internal void Stage(IVerbHost host)
		{
			ArgumentNullException.ThrowIfNull(host);

			Host = host;
			foreach (Role facet in composes) facet.Stage(host);
		}

		// A fresh instance of this role's concrete type: the copy As<TRole>() and Via<TBinding>()
		// stage. Built from the runtime type, not from the requested one, so a role reached
		// through a base type still carries the derived class's overrides.
		internal Role Fresh()
		{
			return (Role)Activator.CreateInstance(GetType());
		}

		// Staging needs to instantiate the role again, so every concrete role has a public
		// parameterless constructor. Checked when the role is declared, not on first use.
		internal static void RequireParameterless(Type roleType)
		{
			ArgumentNullException.ThrowIfNull(roleType);
			if (roleType.IsAbstract || roleType.GetConstructor(Type.EmptyTypes) == null)
			{
				throw new LanguageException($"Role '{roleType.Name}' must be concrete and have a public parameterless constructor; staging creates a fresh copy of it.");
			}
		}
	}

	// The self-typed base a concrete role derives from: `class SomeRole : Role<SomeRole>`.
	// The type parameter is what lets Via<TBinding>() return the concrete role, so the
	// chain keeps its verbs visible to the compiler after the binding is chosen. An
	// intermediate level of a hierarchy stays generic: `abstract class Base<TSelf> :
	// Role<TSelf>`, then `sealed class Derived : Base<Derived>`.
	public abstract class Role<TSelf> : Role where TSelf : Role<TSelf>
	{
		protected Role(params Assembly[] domains) : base(domains)
		{
		}

		// The same role, staged on the face the binding realises. A fresh copy, not a
		// mutation: two chains through different bindings share nothing.
		public TSelf Via<TBinding>() where TBinding : Binding
		{
			if (Performance == null)
			{
				if (IsStaged)
				{
					throw new LanguageException($"Role '{Name}' is staged on {Host.HostName}, which has no bindings. Via<{typeof(TBinding).Name}>() restages a role played by a PerformanceV2.");
				}
				throw new LanguageException($"Role '{Name}' is not staged. Start from performance.As<{typeof(TSelf).Name}>() before choosing a binding.");
			}

			PerformanceV2 face = Performance.Face<TBinding>();
			TSelf copy = (TSelf)Fresh();
			copy.Stage(Performance, face);
			return copy;
		}
	}
}
