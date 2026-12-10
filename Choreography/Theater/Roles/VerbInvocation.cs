using System;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer;

namespace Choreography.Theater
{
	// A verified verb, ready to execute where its role is staged. The kind of act comes
	// from the verb, the host from the role, the argument instance from the caller: either
	// an instance of its own (copied into the pool and written back) or a lease rented
	// from the actor (used in place).
	//
	// Execute() runs the act synchronously and is offered only by a host that executes
	// locally (a PerformanceV2 face). ExecuteAsync() is offered by every host: on a Stage
	// the Director executes and a Cast forwards the act and reads its Out/InOut values
	// back; on a PerformanceV2 it returns a task already completed.
	public readonly struct VerbInvocation
	{
		private readonly Verb verb;
		private readonly Parameters supplied;
		private readonly RentedParameter rented;

		internal VerbInvocation(Verb verb, Parameters supplied, RentedParameter rented)
		{
			ArgumentNullException.ThrowIfNull(verb);
			this.verb = verb;
			this.supplied = supplied;
			this.rented = rented;
		}

		// The media type of the output Execute returns: the format of the host the verb's
		// role is staged on.
		public string MediaType => verb.Host.MediaType;

		public string Execute()
		{
			return verb.Host.Execute(verb, supplied, rented);
		}

		public Task<string> ExecuteAsync(CancellationToken ct = default)
		{
			return verb.Host.ExecuteAsync(verb, supplied, rented, ct);
		}
	}
}
