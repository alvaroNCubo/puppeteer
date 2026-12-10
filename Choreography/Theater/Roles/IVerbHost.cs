using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer;

namespace Choreography.Theater
{
	// Where the verbs of a staged role execute. A PerformanceV2 face runs them on its own
	// actor, synchronously. A Stage runs them through its perform paths: the Director
	// executes, a Cast forwards the act to the Director and reads the Out/InOut values back,
	// so only the asynchronous form is offered there.
	//
	// Exactly one of supplied and rented is non-null, or neither for a verb without
	// parameters.
	internal interface IVerbHost
	{
		string HostName { get; }

		string MediaType { get; }

		string Execute(Verb verb, Parameters supplied, RentedParameter rented);

		Task<string> ExecuteAsync(Verb verb, Parameters supplied, RentedParameter rented, CancellationToken ct);
	}

	// Installs a declared Reaction whatever host type it was written for: the definition
	// is host-agnostic (it drives Reactions.DefineReaction), only Reacts<T>() is typed.
	internal interface IReactionDefinition
	{
		string Name { get; }

		IReadOnlyList<VerbExpectation> Expectations { get; }

		void DefineOn(Puppeteer.EventSourcing.Follower.ReactionModeBuilder reaction);
	}
}
