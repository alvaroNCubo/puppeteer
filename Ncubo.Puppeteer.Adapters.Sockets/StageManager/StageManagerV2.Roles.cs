using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Theater;
using Puppeteer;

namespace Choreography.StageManager
{
	// Roles on a Stage. Plays declares what the Stage can do, As<TRole>() stages a role on
	// it, and the staged verbs execute through the Stage's perform paths: the Director
	// executes the act, a Cast forwards it (an Eval included, resolved on the Director) and
	// writes the Out/InOut values the Director computed back into the caller's set. So a
	// verb staged here only offers ExecuteAsync(); Execute() is refused, because blocking a
	// caller on a forwarded act is never done.
	//
	// A Stage has no bindings: its format is its own Formatter(...), and Via<TBinding>()
	// is refused on a role staged here.
	public partial class StageManagerV2 : IVerbHost
	{
		private readonly PlayedRoles roles = new PlayedRoles();
		private readonly List<IReactionDefinition> reactsWith = new List<IReactionDefinition>();
		private readonly object rolesLock = new object();

		public StageManagerV2 Plays<TRole>() where TRole : Role, new()
		{
			return Plays(new TRole());
		}

		public StageManagerV2 Plays(params Role[] attach)
		{
			ArgumentNullException.ThrowIfNull(attach);

			roles.Add(StageName, actor.LibraryAssemblies, attach);
			return this;
		}

		public IReadOnlyList<Role> Roles => roles.All;

		// This Stage, in the capacity of TRole: a fresh copy of the declared role, staged here.
		public TRole As<TRole>() where TRole : Role
		{
			TRole staged = roles.Fresh<TRole>(StageName);
			staged.Stage(this);
			return staged;
		}

		public StageManagerV2 Reacts(params Reaction<StageManagerV2>[] attach)
		{
			ArgumentNullException.ThrowIfNull(attach);

			foreach (Reaction<StageManagerV2> definition in attach)
			{
				ArgumentNullException.ThrowIfNull(definition);
				definition.DefineOn(Reactions.DefineReaction(definition.Name));
				lock (rolesLock) reactsWith.Add(definition);
			}
			return this;
		}

		public IReadOnlyList<Reaction<StageManagerV2>> ReactsWith
		{
			get { lock (rolesLock) return reactsWith.OfType<Reaction<StageManagerV2>>().ToArray(); }
		}

		// What this member can recognise in what it can do, as a PerformanceV2 explains it:
		// the verbs of its roles, the Actions its own journal holds that no verb accounts for,
		// and the Seeks of its Reactions.
		public RepertoireExplanation ExplainRepertoire()
		{
			IReactionDefinition[] declared;
			lock (rolesLock) declared = reactsWith.ToArray();
			return RepertoireExplainer.Explain(StageName, actor.Handler, actor.Reactions, Roles, declared);
		}

		private string StageName => $"Stage '{Id}'";

		string IVerbHost.HostName => StageName;

		string IVerbHost.MediaType => formatterPrototype == null ? PerformanceV2.DefaultFormatter.MediaType : formatterPrototype.MediaType;

		string IVerbHost.Execute(Verb verb, Parameters supplied, RentedParameter rented)
		{
			ArgumentNullException.ThrowIfNull(verb);

			throw new LanguageException(
				$"Verb '{verb.Describe()}' is staged on {StageName}, which forwards the act to its Director when it is a Cast. Call ExecuteAsync() instead of Execute().");
		}

		Task<string> IVerbHost.ExecuteAsync(Verb verb, Parameters supplied, RentedParameter rented, CancellationToken ct)
		{
			ArgumentNullException.ThrowIfNull(verb);
			if (rented != null && !Leases(rented))
				throw new ArgumentException($"The lease does not belong to {StageName}.", nameof(rented));

			Parameters arguments = rented != null ? rented.Parameters : supplied;

			switch (verb.Kind)
			{
				case VerbKind.Query:
					// A query runs on the member it is asked of, against its own state.
					try
					{
						return Task.FromResult(arguments != null
							? PerformQry(verb.Body, arguments)
							: Using(verb.Body).PerformQuery());
					}
					catch (Exception e)
					{
						return Task.FromException<string>(e);
					}

				case VerbKind.CheckThenCommand:
					return arguments != null
						? PerformCheckThenCommand(verb.Check, verb.Body, arguments, DateTime.Now, DefaultIp, DefaultUser, ct)
						: PerformCheckThenCommand(verb.Check, verb.Body, DateTime.Now, DefaultIp, DefaultUser, ct);

				default:
					return arguments != null
						? PerformCmd(verb.Body, arguments, DateTime.Now, DefaultIp, DefaultUser, ct)
						: PerformCmd(verb.Body, ct);
			}
		}
	}

	public static class StageReactionExpectations
	{
		// The verb a Seek of a Stage's reaction is meant to recognise, named through the
		// compiler (see PerformanceReactionExpectations).
		public static void Expects<TRole>(this Reaction<StageManagerV2> reaction, string seek, Func<TRole, Verb> verb) where TRole : Role, new()
		{
			ArgumentNullException.ThrowIfNull(reaction);
			reaction.Expect(seek, verb);
		}
	}
}
