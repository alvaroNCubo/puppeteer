using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer;
using Puppeteer.EventSourcing.Interpreter.Formatters;

namespace Choreography.Theater
{
	// Roles and bindings of a Performance. Plays declares what this performance can do;
	// Binds declares the ways it can exteriorise it; As<TRole>() stages a role on
	// this performance so its verbs execute here, and Role<TSelf>.Via<TBinding>()
	// restages it on the face a binding realises.
	public partial class PerformanceV2 : IVerbHost
	{
		private readonly PlayedRoles roles = new PlayedRoles();
		private readonly List<Binding> bindings = new List<Binding>();
		private readonly Dictionary<Binding, PerformanceV2> faces = new Dictionary<Binding, PerformanceV2>();
		private readonly object stagingLock = new object();
		private readonly List<IReactionDefinition> reactsWith = new List<IReactionDefinition>();

		public PerformanceV2 Plays<TRole>() where TRole : Role, new()
		{
			return Plays(new TRole());
		}

		// Every domain a role knows must be one this performance loads: a role selects verbs
		// over repertoires the actor already has, it never brings a repertoire of its own.
		public PerformanceV2 Plays(params Role[] attach)
		{
			ArgumentNullException.ThrowIfNull(attach);

			roles.Add(HostName, actorV2.Handler.LibraryAssemblies, attach);
			return this;
		}

		public PerformanceV2 Reacts<TReaction>() where TReaction : Reaction<PerformanceV2>, new()
		{
			return Reacts(new TReaction());
		}

		// Installs each definition as a Reaction of this face, through the same
		// DefineReaction an on-the-fly reaction uses. The definition is kept so the
		// explanation of this performance can read what each Seek is meant to recognise.
		public PerformanceV2 Reacts(params Reaction<PerformanceV2>[] attach)
		{
			ArgumentNullException.ThrowIfNull(attach);

			foreach (Reaction<PerformanceV2> definition in attach) ArgumentNullException.ThrowIfNull(definition);
			Install(attach);
			return this;
		}

		public IReadOnlyList<Reaction<PerformanceV2>> ReactsWith
		{
			get { lock (stagingLock) return reactsWith.OfType<Reaction<PerformanceV2>>().ToArray(); }
		}

		// Installs definitions written for any host. A repertoire manifest explains the
		// reactions a Stage declares through a scratch Performance; the definition itself
		// only drives Reactions.DefineReaction, so the host type does not matter there.
		internal void Install(IEnumerable<IReactionDefinition> definitions)
		{
			ArgumentNullException.ThrowIfNull(definitions);

			foreach (IReactionDefinition definition in definitions)
			{
				ArgumentNullException.ThrowIfNull(definition);
				definition.DefineOn(Reactions.DefineReaction(definition.Name));
				lock (stagingLock) reactsWith.Add(definition);
			}
		}

		internal IReadOnlyList<IReactionDefinition> Definitions
		{
			get { lock (stagingLock) return reactsWith.ToArray(); }
		}

		public PerformanceV2 Binds<TBinding>() where TBinding : Binding, new()
		{
			return Binds(new TBinding());
		}

		public PerformanceV2 Binds(params Binding[] attach)
		{
			ArgumentNullException.ThrowIfNull(attach);

			foreach (Binding binding in attach)
			{
				ArgumentNullException.ThrowIfNull(binding);
				lock (stagingLock)
				{
					if (bindings.Any(b => b.GetType() == binding.GetType()))
					{
						throw new LanguageException($"Performance '{Name}' already has a binding of type '{binding.Name}'. Via<TBinding>() selects by type, so each type is registered once.");
					}
					bindings.Add(binding);
				}
			}
			return this;
		}

		public IReadOnlyList<Role> Roles => roles.All;

		public IReadOnlyList<Binding> Bindings
		{
			get { lock (stagingLock) return bindings.ToArray(); }
		}

		// This performance, in the capacity of TRole: a fresh copy of the role staged here.
		// The role must be declared, on its own or as a facet of a composed role. The copy is
		// made from the declared role's concrete type, so asking for a base type of a
		// hierarchy dispatches the derived role's overrides.
		public TRole As<TRole>() where TRole : Role
		{
			TRole staged = roles.Fresh<TRole>(HostName);
			staged.Stage(this, this);
			return staged;
		}

		string IVerbHost.HostName => HostName;

		private string HostName => $"Performance '{Name}'";

		string IVerbHost.Execute(Verb verb, Parameters supplied, RentedParameter rented)
		{
			ArgumentNullException.ThrowIfNull(verb);

			// The fluent Using(...) path does not install the face's formatter by itself; the
			// scope below is what makes each face render in the format its binding configured.
			using (PushFormatter())
			{
				ActorV2Invocation invocation = verb.Kind == VerbKind.CheckThenCommand
					? Using(verb.Check, verb.Body)
					: Using(verb.Body);

				if (rented != null) invocation = invocation.WithParameters(rented, _ => { });
				else if (supplied != null) invocation = invocation.WithParameters(supplied);

				switch (verb.Kind)
				{
					case VerbKind.Query: return invocation.PerformQuery();
					case VerbKind.CheckThenCommand: return invocation.PerformCheckThenCommand();
					default: return invocation.PerformCommand();
				}
			}
		}

		// A Performance acts on its own actor and journal, so the act is complete when this
		// returns: the task is already completed, faulted if the act failed.
		Task<string> IVerbHost.ExecuteAsync(Verb verb, Parameters supplied, RentedParameter rented, CancellationToken ct)
		{
			ArgumentNullException.ThrowIfNull(verb);
			if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);

			try
			{
				return Task.FromResult(((IVerbHost)this).Execute(verb, supplied, rented));
			}
			catch (Exception e)
			{
				return Task.FromException<string>(e);
			}
		}

		// The face a registered binding realises over this performance, created once.
		internal PerformanceV2 Face<TBinding>() where TBinding : Binding
		{
			lock (stagingLock)
			{
				Binding binding = bindings.OfType<TBinding>().FirstOrDefault();
				if (binding == null)
				{
					throw new LanguageException($"Performance '{Name}' has no binding '{typeof(TBinding).Name}'. Declare it with Binds<{typeof(TBinding).Name}>() or Binds(...).");
				}

				if (!faces.TryGetValue(binding, out PerformanceV2 face))
				{
					face = binding.Realize(this);
					faces.Add(binding, face);
				}
				return face;
			}
		}

		internal IDisposable PushFormatter()
		{
			return FormatterContext.Push(formatterPrototype);
		}

		// The media type of what this face renders: its formatter's, or JSON's when it
		// keeps the default.
		internal string MediaType => formatterPrototype == null ? DefaultFormatter.MediaType : formatterPrototype.MediaType;

		string IVerbHost.MediaType => MediaType;

		internal static readonly IOutputFormatter DefaultFormatter = new JsonFormatter();
	}
}
