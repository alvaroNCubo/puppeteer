using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;

namespace Choreography.Transport.Brokered
{
	// A medium that offers several ORDERED, INDEPENDENTLY ADDRESSABLE channels per
	// topic — and, crucially, lets a producer and a consumer name one BY ORDINAL
	// instead of being given one by the broker.
	//
	// It is a SEPARATE interface rather than a widening of IMessageBroker for two
	// reasons. A medium with no lanes stays honestly typed instead of throwing from
	// three methods it cannot implement; and every broker a host already provides
	// keeps compiling untouched.
	//
	// The seam names the PROPERTY, never one broker's word for it. Kafka's
	// partitions are lanes reached with Assign(TopicPartition). A RabbitMQ
	// consistent-hash exchange fanning into a queue per shard is lanes; so is one
	// stream of a super-stream. What the seam requires of all of them is the same
	// short list: records placed in a lane keep their relative order, a lane can be
	// named by ordinal, and the count is stable for the lifetime of the topic.
	//
	// Placement is the CALLER'S, not the medium's. A broker that hashes the record
	// key with its own internal function would place records somewhere the ensemble
	// cannot predict, so it could never decide which lanes to consume — which is the
	// whole point. ProduceToLaneAsync therefore says the lane outright, and the key
	// travels on as what it always was: the actor segment of the route.
	public interface ILanedBroker : IMessageBroker
	{
		// How many lanes the topic offers. Read once at binding time to fail loudly
		// when a LaneMap declares a different count than the medium actually has —
		// a map with more lanes than the medium would strand every actor above the
		// last real lane.
		int LaneCount(string topic);

		// Produce a record to a NAMED lane. The key is still the actor segment; it
		// no longer decides placement.
		Task ProduceToLaneAsync(string topic, Lane lane, string key,
			IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default);

		// Subscribe to ONE lane. Same contract as Subscribe otherwise: delivery from
		// the subscription point onward, one record at a time, a record settled once
		// its handler returned, and a subscription that Stops by confirming the
		// lane's position (see IInputSubscription). Each lane is its own
		// subscription, so one lane can be let go while the others keep flowing.
		IInputSubscription SubscribeToLane(string topic, Lane lane, Action<BrokerRecord> onRecord);
	}
}
