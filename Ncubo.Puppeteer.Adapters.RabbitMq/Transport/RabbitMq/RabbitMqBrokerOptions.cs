using System;

namespace Choreography.Transport.RabbitMq
{
	// What a RabbitMqMessageBroker needs to know about the deployment it runs in.
	public sealed class RabbitMqBrokerOptions
	{
		// The AMQP endpoint, e.g. amqp://host:5672/vhost. Credentials, when the
		// broker needs them, belong to the deployment's configuration, never to
		// code.
		public Uri Endpoint { get; set; }

		// The consumer group this process belongs to. It is the IDENTITY of the
		// logical consumer: the outgoing and the incoming node of a red-black
		// handover MUST use the same group, because the group's queues are where
		// the position lives. A different group is a different consumer with its
		// own queues -- another service reading the same topic.
		public string ConsumerGroup { get; set; }

		// How many lanes every topic of this broker offers. Declared on the topic
		// (see RabbitMqTopology), so two processes that disagree about it fail loudly instead of
		// placing records on lanes the other one does not read.
		public int LaneCount { get; set; } = 1;

		// How long a record whose handler threw waits before it is offered again.
		public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(500);

		// How long an orderly Stop waits for the record being handled to finish.
		public TimeSpan InFlightGrace { get; set; } = TimeSpan.FromSeconds(30);

		internal void Validate()
		{
			if (Endpoint == null) throw new ArgumentException("Endpoint is required.", nameof(Endpoint));
			if (string.IsNullOrWhiteSpace(ConsumerGroup)) throw new ArgumentException("ConsumerGroup is required.", nameof(ConsumerGroup));
			if (ConsumerGroup.Contains('.'))
				throw new ArgumentException("ConsumerGroup cannot contain '.': it is a segment of the queue names.", nameof(ConsumerGroup));
			if (LaneCount < 1) throw new ArgumentOutOfRangeException(nameof(LaneCount), "A medium offers at least one lane.");
			if (RetryBackoff < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(RetryBackoff));
			if (InFlightGrace <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(InFlightGrace));
		}
	}
}
