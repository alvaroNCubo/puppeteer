using System;
using System.Collections.Generic;

namespace Puppeteer.Tell
{
	// Which transport carries an utterance to whom. It is the third table of the same
	// family and the one above the other two: TellBindingTable picks a topic inside a
	// broker and TellPeerTable picks a peer inside a Stage transport, while this picks
	// the TRANSPORT itself.
	//
	// It exists because an actor's hearers are not all equally far away. A peer in the
	// same process and a peer on another machine are both just names in the sentence,
	// and paying a broker round-trip to reach the first is paying for distance that is
	// not there. The sentence stays the same either way: the DSL says WHO, deployment
	// says how far.
	//
	// Two granularities, most specific first, then an optional default:
	//   (addressee, instance) -> transport
	//   (addressee)           -> transport
	//   default               -> transport
	// Resolution throws when nothing matches, so a hearer nobody routed fails loudly
	// rather than being carried by whichever transport happened to be first.
	public sealed class TellTransportTable
	{
		private readonly Dictionary<string, ITransport> byAddressee = new Dictionary<string, ITransport>(StringComparer.Ordinal);
		private readonly Dictionary<string, ITransport> byAddresseeAndInstance = new Dictionary<string, ITransport>(StringComparer.Ordinal);
		private ITransport fallback;

		// Every utterance addressed to <addressee> travels on this transport.
		public TellTransportTable Route(string addressee, ITransport transport)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentNullException.ThrowIfNull(transport);
			byAddressee[addressee] = transport;
			return this;
		}

		// One named instance travels on its own transport. Takes precedence over the
		// addressee-only route, which is what lets one replica of a role live in this
		// process while the others do not.
		public TellTransportTable Route(string addressee, string instanceId, ITransport transport)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
			ArgumentNullException.ThrowIfNull(transport);
			byAddresseeAndInstance[Key(addressee, instanceId)] = transport;
			return this;
		}

		// Everyone this table does not name travels here.
		public TellTransportTable RouteEveryoneElse(ITransport transport)
		{
			ArgumentNullException.ThrowIfNull(transport);
			fallback = transport;
			return this;
		}

		public ITransport Resolve(string addressee, string instanceId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);

			if (!string.IsNullOrWhiteSpace(instanceId)
				&& byAddresseeAndInstance.TryGetValue(Key(addressee, instanceId), out ITransport byPair))
			{
				return byPair;
			}

			if (byAddressee.TryGetValue(addressee, out ITransport byRole)) return byRole;
			if (fallback != null) return fallback;

			throw new LanguageException(
				$"No transport is routed for addressee '{addressee}'"
				+ (string.IsNullOrWhiteSpace(instanceId) ? string.Empty : $" instance '{instanceId}'")
				+ ". Route it before the actor utters, or route everyone else with RouteEveryoneElse(...).");
		}

		// Every distinct transport this table can hand an utterance to. The routed
		// transport wires the actor's handlers into each of them, so an acknowledgement
		// reaches the actor whichever one carried the utterance.
		internal IReadOnlyCollection<ITransport> DistinctTransports()
		{
			HashSet<ITransport> all = new HashSet<ITransport>();
			foreach (ITransport t in byAddressee.Values) all.Add(t);
			foreach (ITransport t in byAddresseeAndInstance.Values) all.Add(t);
			if (fallback != null) all.Add(fallback);
			return all;
		}

		private static string Key(string addressee, string instanceId) => addressee + "\u0000" + instanceId;
	}
}
