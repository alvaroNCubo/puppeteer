using System;
using Choreography.Transport.Brokered;

namespace Choreography.Transport.Kafka
{
	// What a KafkaMessageBroker needs to know about the deployment it runs in.
	public sealed class KafkaBrokerOptions
	{
		// The cluster to bootstrap from, e.g. "broker-1:9092,broker-2:9092". Any
		// broker that speaks the Kafka protocol serves (Apache Kafka, Redpanda).
		// Security settings, when the cluster needs them, belong to the
		// deployment's configuration, never to code.
		public string BootstrapServers { get; set; }

		// The consumer group this process belongs to. It is the IDENTITY of the
		// logical consumer: the outgoing and the incoming node of a red-black
		// handover MUST use the same group, because committed offsets are kept per
		// (group, partition). A different group is a different consumer that reads
		// the whole log on its own -- another service reading the same topic.
		public string ConsumerGroup { get; set; }

		// Compression and batching of the producer. Delivery guarantees
		// (idempotence, acks from all replicas) are the binding's fixed policy.
		public BrokerProducerOptions Producer { get; set; } = BrokerProducerOptions.Default;

		// How long a record whose handler threw waits before it is offered again.
		public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromMilliseconds(500);

		// How long an orderly Stop waits for the record being handled to finish.
		public TimeSpan InFlightGrace { get; set; } = TimeSpan.FromSeconds(30);

		internal void Validate()
		{
			if (string.IsNullOrWhiteSpace(BootstrapServers)) throw new ArgumentException("BootstrapServers is required.", nameof(BootstrapServers));
			if (string.IsNullOrWhiteSpace(ConsumerGroup)) throw new ArgumentException("ConsumerGroup is required.", nameof(ConsumerGroup));
			if (Producer == null) throw new ArgumentNullException(nameof(Producer));
			if (RetryBackoff < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(RetryBackoff));
			if (InFlightGrace <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(InFlightGrace));
		}
	}
}
