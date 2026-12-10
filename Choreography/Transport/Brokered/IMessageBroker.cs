using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;

namespace Choreography.Transport.Brokered
{
	// Minimal seam over a message broker. The Tell transport and its
	// receiver speak only this interface, so the end-to-end flow can be
	// exercised against an in-process loopback (InProcessBroker) without a
	// live broker, and against a real cluster (KafkaMessageBroker) in
	// production. Durability, partitioning, retry, and offset management live
	// behind the implementation; none of it leaks into the transport.
	//
	// A record carries a partition key (drives per-instance ordering), a set of
	// string headers (the tell correlation metadata), and a UTF-8 string value
	// (the rendered command text). Headers — not the value — carry correlation
	// so the value stays exactly the payload a receiver consumes.
	public interface IMessageBroker
	{
		// Produce a record to a topic. Completes when the broker has accepted
		// the record. A delivery failure surfaces as a faulted task — the
		// transport translates that into a non-delivery verdict.
		Task ProduceAsync(string topic, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default);

		// Subscribe a handler to every record that lands on a topic from the
		// subscription point onward, and return the subscription that lets it go
		// (see IInputSubscription: Stop confirms the position, Dispose does not).
		//
		// Records of one topic are delivered one after the other: the next is not
		// delivered until the handler returned for the previous one. A record whose
		// handler RETURNED is settled -- a broker that remembers a position may
		// advance it past that record. A record whose handler THREW is not settled,
		// and a broker that can offer it again must, rather than advance past it.
		// A broker with no memory of positions settles nothing, and its Stop is a
		// plain unsubscribe. Either way, a handler that throws never tears the
		// subscription down: the broker logs it and goes on.
		IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord);
	}

	// Immutable record as seen by a subscriber. Topic is included so a single
	// handler can serve more than one subscription if a host wires it that way.
	//
	// Lane is the ordered channel the record travelled on, when the medium has
	// channels at all (see ILanedBroker). It is an init-property rather than a
	// positional member on purpose: a medium without lanes leaves it at
	// Lane.Unassigned, and every existing four-argument construction keeps
	// compiling. It reports where the record CAME FROM; it never decides where one
	// goes — that is the producer's call.
	public readonly record struct BrokerRecord(
		string Topic,
		string Key,
		IReadOnlyDictionary<string, string> Headers,
		string Value)
	{
		public Lane Lane { get; init; } = Lane.Unassigned;
	}
}
