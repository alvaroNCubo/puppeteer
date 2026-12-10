using System;
using System.Collections.Generic;
using Choreography.Ensemble;

namespace Choreography.Transport.Brokered
{
	// Runtime binding table that resolves a tell's logical addressing to a physical
	// broker topic. It is the DNS-like indirection that keeps the transport out of
	// the DSL and the journal: the sender says only the logical name (the addressee
	// role, and the message it utters); deployment configuration binds that to a
	// topic. A `tell` therefore reads identically whatever transport the runtime
	// happens to use.
	//
	// Two granularities, most-specific-first:
	//   * (addressee, message) → topic — route a specific message to a specific
	//     hearer onto its own topic.
	//   * (addressee) → topic — route everything a hearer is told onto one topic.
	// A default topic is the last resort. Resolution throws when nothing matches, so
	// a misconfigured deployment fails loudly rather than dropping an utterance.
	//
	// A binding may also declare PLACEMENT: the LaneMap of the topic it binds to. A
	// laned topic is shared out by the identity of the actors it carries, so its
	// producer has to name the lane, and to do that it must know the hearer's
	// Formation — which the LaneMap holds (Affinity -> Formation). That knowledge is
	// deployment's, exactly like the topic, so it is declared here and never in the
	// sentence. It belongs to the TOPIC, not to the transport: one transport carries
	// several roles over several topics, and each laned topic folds one address
	// space. A topic is therefore laned or not, by one map, whichever binding names
	// it; declaring it otherwise in a second binding throws.
	public sealed class TellBindingTable
	{
		private readonly Dictionary<string, string> byAddressee = new Dictionary<string, string>(StringComparer.Ordinal);
		private readonly Dictionary<string, string> byAddresseeAndMessage = new Dictionary<string, string>(StringComparer.Ordinal);
		private readonly Dictionary<string, LaneMap> lanesByTopic = new Dictionary<string, LaneMap>(StringComparer.Ordinal);
		private readonly HashSet<string> unlanedTopics = new HashSet<string>(StringComparer.Ordinal);
		private readonly string defaultTopic;

		public TellBindingTable(string defaultTopic = null)
		{
			this.defaultTopic = string.IsNullOrWhiteSpace(defaultTopic) ? null : defaultTopic;
			if (this.defaultTopic != null) unlanedTopics.Add(this.defaultTopic);
		}

		// Bind every utterance addressed to <addressee> onto <topic>.
		public TellBindingTable Bind(string addressee, string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			DeclareUnlaned(topic);
			byAddressee[addressee] = topic;
			return this;
		}

		// Bind every utterance addressed to <addressee> onto a laned <topic>: the
		// transport names the lane of the addressed actor through <lanes>, built over
		// the hearer's own Formation.
		public TellBindingTable Bind(string addressee, string topic, LaneMap lanes)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(lanes);
			DeclareLaned(topic, lanes);
			byAddressee[addressee] = topic;
			return this;
		}

		// Bind a specific <message> addressed to <addressee> onto <topic>. Takes
		// precedence over the addressee-only binding.
		public TellBindingTable Bind(string addressee, string message, string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(message);
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			DeclareUnlaned(topic);
			byAddresseeAndMessage[Key(addressee, message)] = topic;
			return this;
		}

		// Bind a specific <message> addressed to <addressee> onto a laned <topic>.
		public TellBindingTable Bind(string addressee, string message, string topic, LaneMap lanes)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(message);
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(lanes);
			DeclareLaned(topic, lanes);
			byAddresseeAndMessage[Key(addressee, message)] = topic;
			return this;
		}

		// The placement declared for <topic>: true with its LaneMap when the topic is
		// laned, false when the medium places its records.
		internal bool TryGetLanes(string topic, out LaneMap lanes)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			return lanesByTopic.TryGetValue(topic, out lanes);
		}

		private void DeclareLaned(string topic, LaneMap lanes)
		{
			if (unlanedTopics.Contains(topic))
				throw new InvalidOperationException(
					$"Topic '{topic}' is already bound without lanes. A topic is laned or not for every role it carries: "
					+ "a record its consumers cannot place by identity would land on a lane nobody predicted.");
			if (lanesByTopic.TryGetValue(topic, out LaneMap declared) && !ReferenceEquals(declared, lanes))
				throw new InvalidOperationException(
					$"Topic '{topic}' is already laned by another lane map ({declared.Affinity.Description}, {declared.LaneCount} lane(s)). "
					+ "A laned topic folds ONE address space; bind every role it carries with the same LaneMap, or give each its own topic.");
			lanesByTopic[topic] = lanes;
		}

		private void DeclareUnlaned(string topic)
		{
			if (lanesByTopic.ContainsKey(topic))
				throw new InvalidOperationException(
					$"Topic '{topic}' is already bound with a lane map. A topic is laned or not for every role it carries: "
					+ "bind this role with the same LaneMap, or give it its own topic.");
			unlanedTopics.Add(topic);
		}

		// Resolve the destination topic for an utterance. Most-specific binding wins:
		// (addressee, message) → (addressee) → default. Throws when unresolved.
		public string Resolve(string addressee, string message)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);

			if (!string.IsNullOrWhiteSpace(message)
				&& byAddresseeAndMessage.TryGetValue(Key(addressee, message), out string byPair))
			{
				return byPair;
			}
			if (byAddressee.TryGetValue(addressee, out string byRole))
			{
				return byRole;
			}
			if (defaultTopic != null)
			{
				return defaultTopic;
			}
			throw new InvalidOperationException(
				$"No broker binding for addressee '{addressee}' (message '{message}'). "
				+ "Bind the addressee (and optionally the message) to a topic, or construct the binding table with a default topic.");
		}

		private static string Key(string addressee, string message)
		{
			return addressee + "|" + message;
		}
	}
}
