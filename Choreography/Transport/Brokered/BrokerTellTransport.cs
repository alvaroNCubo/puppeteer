using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Puppeteer.Tell;

namespace Choreography.Transport.Brokered
{
	// Broker binding of the Tell primitive: a Puppeteer.Tell.ITransport that
	// delivers a tell envelope as a broker record and closes the round-trip via
	// an ack topic. It is the origin (A) side of the conversation:
	//
	//   * SendAsync produces the ordered payload values to the destination topic
	//     resolved from the (addressee, message) binding table. The tell id,
	//     message, addressee, and check travel as headers; the value is exactly the
	//     serialized payload. The transport route is never on the wire.
	//   * It subscribes (lazily, per destination topic) to "<topic>.acks" and,
	//     when the receiver reports success there, invokes the registered ack
	//     handler so the origin journals `delivered '<id>' to <Addressee>(<id>)`.
	//   * A failure record on the ack topic — or a produce that faults — invokes the
	//     registered failure handler so the origin journals the LOGICAL non-delivery
	//     verdict (`unacknowledged by <Addressee>`). This transport's WitnessName is
	//     carried as telemetry only; the journal never names it.
	//
	// Correlation belongs to the journal; delivery belongs to the transport.
	// This type keeps an in-process map of issued ids to their last observed
	// fate so GetFateAsync can answer a recovery citation within the lifetime of
	// the process. A durable, replay-from-offset fate store is a later
	// iteration; after a process restart the map is empty and GetFateAsync
	// honestly answers InFlight (the journal then leaves the tell pending).
	public sealed class BrokerTellTransport : ITransport, IDisposable
	{
		private readonly IMessageBroker broker;
		private readonly TellBindingTable bindings;

		// Decides the byte shape of the record value. Defaults to today's behaviour
		// (ArgumentsAsString); a host may slot in a denser codec — the receiver's
		// BrokerTellConsumer MUST be wired with the same codec so the payload
		// round-trips A -> B. The transport stays payload-shape-agnostic either way.
		private readonly ITellPayloadCodec codec;

		private readonly object handlerLock = new object();
		private Action<AckEnvelope> ackHandler;
		private Action<TellFailure> failureHandler;

		private readonly ConcurrentDictionary<string, TellFate> fates =
			new ConcurrentDictionary<string, TellFate>(StringComparer.Ordinal);

		// Ack topics we have already wired a subscription for, so SendAsync only
		// subscribes once per destination topic.
		private readonly ConcurrentDictionary<string, IDisposable> ackSubscriptions =
			new ConcurrentDictionary<string, IDisposable>(StringComparer.Ordinal);

		private bool disposed;

		// Placement is not an argument here: it is declared per topic in the binding
		// table (TellBindingTable.Bind(addressee, topic, lanes)), because one transport
		// carries several roles over several topics and each laned topic folds the
		// address space of ITS hearer.
		public BrokerTellTransport(IMessageBroker broker, TellBindingTable bindings, string witnessName = null, ITellPayloadCodec payloadCodec = null)
		{
			this.broker = broker ?? throw new ArgumentNullException(nameof(broker));
			this.bindings = bindings ?? throw new ArgumentNullException(nameof(bindings));
			this.WitnessName = string.IsNullOrWhiteSpace(witnessName) ? "broker" : witnessName;
			this.codec = payloadCodec ?? DefaultTellPayloadCodec.Instance;
		}

		// Stable telemetry label for this transport. It rides on failure records and
		// is logged by the origin, but is NEVER journaled — the non-delivery verdict
		// the journal records is logical (it names the addressee, not the transport).
		public string WitnessName { get; }

		public Task SendAsync(TellEnvelope envelope, CancellationToken cancellationToken = default)
		{
			if (disposed) throw new ObjectDisposedException(nameof(BrokerTellTransport));
			cancellationToken.ThrowIfCancellationRequested();

			string topic = bindings.Resolve(envelope.Addressee, envelope.MessageName);
			// Placement is resolved before anything is marked in flight: a sentence the
			// deployment cannot place (wrong arity, wrong type, no instance on a laned
			// topic) fails here, loudly, exactly as an unbound addressee does.
			bool laned = bindings.TryGetLanes(topic, out LaneMap lanes);
			Lane lane = Lane.Unassigned;
			string recordKey;
			if (laned)
			{
				recordKey = PlaceOnLane(envelope, topic, lanes, out lane);
			}
			else
			{
				RequireNoCoordinates(envelope, topic);
				recordKey = envelope.AddresseeInstanceId;
			}
			EnsureAckSubscription(topic);

			Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				[BrokerTellWire.HeaderKind] = BrokerTellWire.KindTell,
				[BrokerTellWire.HeaderTellId] = envelope.Id,
				[BrokerTellWire.HeaderMessage] = envelope.MessageName,
				[BrokerTellWire.HeaderAddressee] = envelope.Addressee,
				[BrokerTellWire.HeaderAddresseeInstance] = envelope.AddresseeInstanceId,
				[BrokerTellWire.HeaderAddresseeKey] = recordKey,
				[BrokerTellWire.HeaderCheck] = envelope.Check,
				[BrokerTellWire.HeaderReaction] = envelope.ReactionName,
				[BrokerTellWire.HeaderCausalEvent] = envelope.CausalEventId
			};

			// Inject W3C trace context (ephemeral observability) so the receiver
			// re-parents its work onto this trace and the cross-actor tell chain renders
			// as ONE distributed trace. Prefer a context already stamped on the envelope
			// (the uniform carrier); otherwise capture the ambient Activity at send.
			// No active trace -> nothing injected (no header, zero overhead). Never
			// journaled — this rides the wire only.
			string traceParent = envelope.TraceParent;
			string traceState = envelope.TraceState;
			if (traceParent == null)
			{
				Puppeteer.Tell.TraceContext.TryCaptureAmbient(out traceParent, out traceState);
			}
			if (!string.IsNullOrEmpty(traceParent))
			{
				headers[BrokerTellWire.HeaderTraceParent] = traceParent;
				if (!string.IsNullOrEmpty(traceState))
					headers[BrokerTellWire.HeaderTraceState] = traceState;
			}

			fates[envelope.Id] = TellFate.InFlight;

			// The record value is the ordered payload VALUES (serialized in order) —
			// never the parameter names/types nor any command template. The command
			// shape is the receiver's; repeating it on every message would be
			// porosity. The host maps the message name (a header) to the command it
			// already holds and applies these values positionally. The codec decides
			// only the byte shape of that value; the default is ArgumentsAsString.
			string body = codec.Encode(envelope.Values);

			// Key by the addressee instance so all tells to one instance keep their
			// relative order on one ordered channel. On a laned topic the key is the
			// hearer's canonical actor key and the channel is NAMED rather than derived
			// by the medium from that key: the consuming side has to be able to predict
			// it, and only a declared function is predictable from another process.
			Task produce = laned
				? ((ILanedBroker)broker).ProduceToLaneAsync(topic, lane, recordKey, headers, body, cancellationToken)
				: broker.ProduceAsync(topic, recordKey, headers, body, cancellationToken);

			return produce
				.ContinueWith(
					t => OnProduceCompleted(t, envelope),
					CancellationToken.None,
					TaskContinuationOptions.ExecuteSynchronously,
					TaskScheduler.Default);
		}

		// The sentence names its hearer in the hearer's own coordinates
		// (`to Role(a, b)`); the sender never encodes them. Here, where deployment
		// knows the hearer's Formation (the lane map folds over it), they become the
		// hearer's canonical key — the same key its ensemble mints for that address —
		// and the key decides the lane. The instance header keeps the sender's own
		// rendering, which is what the ack echoes: the transport normalises to
		// RESOLVE, never to ANSWER.
		//
		// The coordinates are always coordinates, never a key already encoded by
		// someone: a key handed in as one string would be encoded again and name a
		// different actor.
		private string PlaceOnLane(TellEnvelope envelope, string topic, LaneMap lanes, out Lane lane)
		{
			if (broker is not ILanedBroker)
				throw new InvalidOperationException(
					$"Topic '{topic}' is bound with a lane map, but {broker.GetType().Name} offers no lanes. Placement cannot be declared on a medium that has nowhere to place.");

			IReadOnlyList<object> coordinates = CoordinatesOf(envelope);
			if (coordinates.Count == 0)
				throw new InvalidOperationException(
					$"Tell '{envelope.MessageName}' to {envelope.Addressee} names no instance, but topic '{topic}' is laned "
					+ $"({lanes.Affinity.Description}): a laned topic carries a tell on the lane of the actor it addresses. "
					+ $"Name the actor in the hearer's coordinates: `tell {envelope.MessageName} to {envelope.Addressee}(...)`.");

			Formation formation = lanes.Affinity.Formation;
			object[] values = new object[coordinates.Count];
			for (int i = 0; i < values.Length; i++) values[i] = coordinates[i];

			string key;
			try
			{
				key = formation.KeyOf(values);
			}
			catch (Exception ex) when (ex is InvalidOperationException || ex is ArgumentException)
			{
				throw new InvalidOperationException(
					$"Tell '{envelope.MessageName}' to {envelope.Addressee}({envelope.AddresseeInstanceId}) cannot be placed on topic '{topic}': "
					+ $"the hearer's formation is {formation.Name} (arity {formation.Arity}, lanes {lanes.Affinity.Description}) "
					+ $"and the sentence names {values.Length} coordinate(s). {ex.Message}", ex);
			}

			lane = lanes.LaneOf(key);
			return key;
		}

		// A sentence that names its hearer by several coordinates needs a formation to
		// turn them into a key, and only a laned binding declares one. Carrying the
		// sender's rendering instead would hand the hearer an address it cannot read.
		private static void RequireNoCoordinates(TellEnvelope envelope, string topic)
		{
			IReadOnlyList<object> coordinates = envelope.AddresseeCoordinates;
			if (coordinates == null || coordinates.Count <= 1) return;
			throw new InvalidOperationException(
				$"Tell '{envelope.MessageName}' to {envelope.Addressee}({envelope.AddresseeInstanceId}) names {coordinates.Count} coordinates, "
				+ $"but topic '{topic}' is bound without a lane map, so no formation is declared to resolve them to the hearer's key. "
				+ $"Bind {envelope.Addressee} with TellBindingTable.Bind(addressee, topic, lanes).");
		}

		// The hearer's coordinates as the sentence named them. An envelope built
		// outside the DSL may carry only the instance id; that is one coordinate.
		private static IReadOnlyList<object> CoordinatesOf(TellEnvelope envelope)
		{
			if (envelope.AddresseeCoordinates != null && envelope.AddresseeCoordinates.Count > 0)
				return envelope.AddresseeCoordinates;
			if (!string.IsNullOrEmpty(envelope.AddresseeInstanceId))
				return new object[] { envelope.AddresseeInstanceId };
			return Array.Empty<object>();
		}

		private void OnProduceCompleted(Task produce, TellEnvelope envelope)
		{
			if (!produce.IsFaulted) return;

			// The transport gave up on this envelope: record the terminal fate and
			// declare the non-acknowledgement so the origin journals the LOGICAL
			// verdict (by addressee). The transport names itself only as telemetry.
			fates[envelope.Id] = TellFate.Failed;
			string reason = produce.Exception?.GetBaseException().Message;

			Action<TellFailure> handler;
			lock (handlerLock) { handler = failureHandler; }
			handler?.Invoke(new TellFailure(envelope.Id, envelope.Addressee, WitnessName, reason));
		}

		public void RegisterAckHandler(Action<AckEnvelope> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (handlerLock)
			{
				if (ackHandler != null)
					throw new InvalidOperationException("BrokerTellTransport already has an ack handler registered. Each transport instance accepts a single handler — share the instance, do not register twice.");
				ackHandler = handler;
			}
		}

		public void RegisterFailureHandler(Action<TellFailure> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (handlerLock)
			{
				if (failureHandler != null)
					throw new InvalidOperationException("BrokerTellTransport already has a failure handler registered. Each transport instance accepts a single handler — share the instance, do not register twice.");
				failureHandler = handler;
			}
		}

		public Task<TellFate> GetFateAsync(string envelopeId, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			TellFate fate = fates.TryGetValue(envelopeId ?? string.Empty, out TellFate known) ? known : TellFate.InFlight;
			return Task.FromResult(fate);
		}

		private void EnsureAckSubscription(string topic)
		{
			string ackTopic = BrokerTellWire.AckTopicOf(topic);
			ackSubscriptions.GetOrAdd(ackTopic, t => broker.Subscribe(t, OnAckRecord));
		}

		private void OnAckRecord(BrokerRecord record)
		{
			IReadOnlyDictionary<string, string> h = record.Headers;
			if (h == null) return;
			h.TryGetValue(BrokerTellWire.HeaderKind, out string kind);
			h.TryGetValue(BrokerTellWire.HeaderTellId, out string tellId);
			if (string.IsNullOrEmpty(tellId)) return;

			if (kind == BrokerTellWire.KindAck)
			{
				h.TryGetValue(BrokerTellWire.HeaderAddressee, out string addressee);
				h.TryGetValue(BrokerTellWire.HeaderAddresseeInstance, out string instance);
				fates[tellId] = TellFate.Delivered;

				Action<AckEnvelope> handler;
				lock (handlerLock) { handler = ackHandler; }
				handler?.Invoke(new AckEnvelope(tellId, addressee, instance));
			}
			else if (kind == BrokerTellWire.KindFailure)
			{
				h.TryGetValue(BrokerTellWire.HeaderAddressee, out string addressee);
				h.TryGetValue(BrokerTellWire.HeaderWitness, out string witness);
				h.TryGetValue(BrokerTellWire.HeaderReason, out string reason);
				fates[tellId] = TellFate.Failed;

				Action<TellFailure> handler;
				lock (handlerLock) { handler = failureHandler; }
				handler?.Invoke(new TellFailure(tellId, addressee, string.IsNullOrWhiteSpace(witness) ? WitnessName : witness, reason));
			}
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			foreach (IDisposable subscription in ackSubscriptions.Values)
			{
				subscription.Dispose();
			}
			ackSubscriptions.Clear();
		}
	}
}
