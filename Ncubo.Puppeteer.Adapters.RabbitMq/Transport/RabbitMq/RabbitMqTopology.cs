using System;
using System.Collections.Generic;
using System.Globalization;
using Choreography.Ensemble;

namespace Choreography.Transport.RabbitMq
{
	// How the broker seam's concepts land on AMQP objects.
	//
	// RabbitMQ is not a log: a queue holds what was routed to it, and an
	// acknowledged message is gone. So a topic cannot be "a log every group
	// reads at its own offset" the way it is on Kafka. Instead:
	//
	//   topic                 -> a durable TOPIC exchange named after it
	//   lane k                -> the routing key "lane.k"; an unlaned record goes
	//                            out with "unlaned"
	//   (group, whole topic)  -> a durable queue "{topic}.{group}" bound with "#"
	//                            (every record, laned or not)
	//   (group, lane k)       -> a durable queue "{topic}.{group}.lane.k" bound with
	//                            "lane.k" (that lane only; an unlaned record never
	//                            reaches it)
	//
	// The QUEUE is where a group's position lives: what is in it has not been
	// settled yet. Every queue is declared single-active-consumer, so the broker
	// itself guarantees what the seam asks for -- one active consumer per
	// (group, lane) -- even if two nodes of the same group bind it at once.
	//
	// The lane count is agreed through a MARKER queue "{topic}~lane-count",
	// declared with x-max-length = the lane count and never bound, so it never
	// holds a record. The broker ignores custom arguments when an exchange is
	// declared again, but it refuses to declare a queue again with a different
	// x-max-length: that refusal is what makes two processes that disagree about
	// the lane count fail loudly.
	internal static class RabbitMqTopology
	{
		internal const string KeyHeader = "x-puppeteer-key";

		private const string UnlanedRoutingKey = "unlaned";
		private const string LanePrefix = "lane.";

		internal static string ExchangeName(string topic) => topic;

		internal static string RoutingKey(Lane lane)
			=> lane.IsAssigned ? LanePrefix + lane.Ordinal.ToString(CultureInfo.InvariantCulture) : UnlanedRoutingKey;

		internal static string BindingKey(Lane lane)
			=> lane.IsAssigned ? RoutingKey(lane) : "#";

		internal static string QueueName(string topic, string group, Lane lane)
			=> lane.IsAssigned
				? $"{topic}.{group}.{LanePrefix}{lane.Ordinal.ToString(CultureInfo.InvariantCulture)}"
				: $"{topic}.{group}";

		// The lane a record travelled on, read back from its routing key.
		internal static Lane LaneOf(string routingKey)
		{
			if (routingKey != null
				&& routingKey.StartsWith(LanePrefix, StringComparison.Ordinal)
				&& int.TryParse(routingKey.AsSpan(LanePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int ordinal))
			{
				return Lane.Of(ordinal);
			}
			return Lane.Unassigned;
		}

		internal static string LaneCountMarker(string topic) => topic + "~lane-count";

		internal static IDictionary<string, object> LaneCountMarkerArguments(int laneCount)
			=> new Dictionary<string, object>
			{
				["x-max-length"] = laneCount,
				["x-queue-type"] = "classic"
			};

		internal static IDictionary<string, object> QueueArguments()
			=> new Dictionary<string, object>
			{
				["x-single-active-consumer"] = true,
				["x-queue-type"] = "classic"
			};
	}
}
