using System;
using System.Collections.Generic;
using Choreography.StageManager;

namespace Choreography.Transport.StageManager
{
	// Binds the logical addressee a sentence names to the peer a Stage channel
	// reaches. It is the peer-to-peer counterpart of TellBindingTable, and it exists
	// for the same reason: the DSL says WHO, deployment says WHERE, and the sentence
	// never learns the second. A peer that moves keeps its name and changes only what
	// this table says about it.
	//
	// Two granularities, most specific first:
	//   (addressee, instance) -> peer   a named instance of a role
	//   (addressee)           -> peer   every instance of a role on one peer
	// Resolution throws when nothing matches, so a misconfigured deployment fails
	// loudly rather than dropping an utterance.
	public sealed class TellPeerTable
	{
		private readonly Dictionary<string, PerformerId> byAddressee = new Dictionary<string, PerformerId>(StringComparer.Ordinal);
		private readonly Dictionary<string, PerformerId> byAddresseeAndInstance = new Dictionary<string, PerformerId>(StringComparer.Ordinal);

		// Every utterance addressed to <addressee>, whatever instance it names, reaches
		// this peer.
		public TellPeerTable Bind(string addressee, PerformerId peer)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			byAddressee[addressee] = peer;
			return this;
		}

		// One named instance of <addressee> reaches this peer. Takes precedence over the
		// addressee-only binding.
		public TellPeerTable Bind(string addressee, string instanceId, PerformerId peer)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);
			ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
			byAddresseeAndInstance[Key(addressee, instanceId)] = peer;
			return this;
		}

		public PerformerId Resolve(string addressee, string instanceId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);

			if (!string.IsNullOrWhiteSpace(instanceId)
				&& byAddresseeAndInstance.TryGetValue(Key(addressee, instanceId), out PerformerId byPair))
			{
				return byPair;
			}

			if (byAddressee.TryGetValue(addressee, out PerformerId byRole)) return byRole;

			throw new InvalidOperationException(
				$"No peer is bound for addressee '{addressee}'"
				+ (string.IsNullOrWhiteSpace(instanceId) ? string.Empty : $" instance '{instanceId}'")
				+ ". Bind it before the actor utters, or the deployment cannot reach whom the sentence names.");
		}

		public bool CanResolve(string addressee, string instanceId)
		{
			if (string.IsNullOrWhiteSpace(addressee)) return false;
			if (!string.IsNullOrWhiteSpace(instanceId) && byAddresseeAndInstance.ContainsKey(Key(addressee, instanceId))) return true;
			return byAddressee.ContainsKey(addressee);
		}

		private static string Key(string addressee, string instanceId) => addressee + "\u0000" + instanceId;
	}
}
