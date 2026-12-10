using System;
using System.Collections.Generic;
using Choreography.Input;
using Puppeteer;

namespace Choreography.Transport.Brokered
{
	// A tell as the receiver sees it off the wire: the correlation needed to ack,
	// the message name (the sender's vocabulary), the addressee, plus the ordered
	// payload VALUES. The parameter names/types and any command template never
	// travel — the receiver already holds the command shape; only the values cross.
	// The host maps the message name to the command it owns and applies these values
	// to it. The directive is the receiver's: A asserted a fact, B decides what to do.
	public readonly record struct ReceivedTell(
		string Id,
		string MessageName,
		string Addressee,
		string AddresseeInstanceId,
		string Arguments,
		string Check,
		// W3C trace context extracted off the wire (ephemeral observability). When
		// present, the receiver opens its uptake span as a CHILD of this remote trace
		// so the sender's and receiver's work share ONE distributed trace. Null when
		// the sender injected none (tracing off). Never journaled.
		string TraceParent = null,
		string TraceState = null,
		// The key the tell was produced under. On a laned topic it is the hearer's
		// canonical actor key, resolved from the sentence's coordinates through the
		// hearer's Formation, so a receiving ensemble routes with GetOrCreate(key)
		// and lands on the actor its own Index would address. Otherwise it is the
		// addressee instance as the sender rendered it. Null for a role-only tell.
		string AddresseeKey = null);

	// Receiver (B) side of a broker tell conversation: consumes the tell topic
	// through an IInputSource, acks each tell on "<topic>.acks" as soon as it is
	// HEARD, so the origin can close the loop, and then hands it to the host's
	// handler. The ack says the utterance arrived, never that the hearer applied it
	// (see Handle). This is the automation of the hand-written drain-and-ack bridge
	// the early Tell tests carried inline.
	//
	// Reconciled with the input seam: the receiver no longer calls
	// IMessageBroker.Subscribe directly — it reads from an IInputSource (the same
	// medium-agnostic seam Dispatch.ConsumeFrom uses), so the Tell receiver and the
	// Dispatch/Saga consume are now siblings over one input abstraction. The default
	// constructor still takes (broker, topic) and wraps it in a BrokerInputSource,
	// so existing hosts are unchanged; an overload accepts any IInputSource. The ack
	// is a PRODUCE (Tell's output side), so the broker reference is retained only for
	// acking, not for consuming.
	//
	// The handler is the host's: it maps the message (by topic, or its own tag) to
	// the command it already holds and applies the carried arguments to that
	// command's shape (reusing the Parameters pool — e.g. via WithParameters).
	//
	// Two acknowledgements, to two parties, and they must not be confused. The ack
	// to the ORIGIN is "it arrived", sent before the handler runs. The settlement
	// with the MEDIUM happens after the handler returns (the input seam settles a
	// signal once its callback returned), so on a medium that remembers a position
	// a receiver that dies while applying a tell is offered it again -- the origin
	// already heard it arrived and will not resend it; the medium is what keeps it.
	// The receiver's own Check guards the double-apply such a redelivery can cause.
	//
	// Start may be called once; a second call throws. Stop lets the medium go in
	// the orderly way a handover needs (see IInputSubscription.Stop).
	public sealed class BrokerTellConsumer : IDisposable
	{
		private readonly IMessageBroker broker;
		private readonly IInputSource source;
		private readonly string ackTopic;
		private readonly IPuppeteerLogger logger;

		// Decodes the record value back into the ordered-arguments string the host
		// applies to its command. MUST be the same codec the origin's
		// BrokerTellTransport encoded with, so the payload round-trips A -> B.
		// Defaults to today's behaviour (the wire value is the arguments verbatim).
		private readonly ITellPayloadCodec codec;

		// The instance this receiver is, within its role. A role's topic is shared by
		// every instance listening as that role, so a receiver that names its instance
		// takes only the tells addressed to it. Null: the receiver is the whole role and
		// takes every tell on the topic.
		private readonly string addresseeInstance;
		private readonly object startLock = new object();
		private IInputSubscription subscription;
		private bool disposed;

		// Convenience binding to a broker topic: the receiver draws from a
		// BrokerInputSource over the broker, and acks back onto the same broker.
		public BrokerTellConsumer(IMessageBroker broker, string topic, IPuppeteerLogger logger = null, ITellPayloadCodec payloadCodec = null)
		{
			this.broker = broker ?? throw new ArgumentNullException(nameof(broker));
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			this.ackTopic = BrokerTellWire.AckTopicOf(topic);
			this.logger = logger;
			this.source = new BrokerInputSource(broker, topic);
			this.codec = payloadCodec ?? DefaultTellPayloadCodec.Instance;
		}

		// Binding of one instance of a role: same topic as the role, filtered to the
		// tells whose addressee instance is this one.
		internal BrokerTellConsumer(IMessageBroker broker, string topic, string addresseeInstance, IPuppeteerLogger logger)
			: this(broker, topic, logger)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(addresseeInstance);
			this.addresseeInstance = addresseeInstance;
		}

		// Explicit-seam binding: consume from any IInputSource, ack onto the given
		// broker/topic. Lets a host compose a different input medium (or a decorated
		// source) while keeping Tell's ack-after-commit contract.
		public BrokerTellConsumer(IInputSource source, IMessageBroker ackBroker, string ackTopic, IPuppeteerLogger logger = null, ITellPayloadCodec payloadCodec = null)
		{
			this.source = source ?? throw new ArgumentNullException(nameof(source));
			this.broker = ackBroker ?? throw new ArgumentNullException(nameof(ackBroker));
			ArgumentException.ThrowIfNullOrWhiteSpace(ackTopic);
			this.ackTopic = ackTopic;
			this.logger = logger;
			this.codec = payloadCodec ?? DefaultTellPayloadCodec.Instance;
		}

		// Register the host's receiver. What it does with the tell -- apply it, refuse
		// it at a check, throw -- is the hearer's business alone and never reaches the
		// origin, so the handler reports nothing back.
		public void OnReceive(Action<ReceivedTell> handle)
		{
			ArgumentNullException.ThrowIfNull(handle);
			if (disposed) throw new ObjectDisposedException(nameof(BrokerTellConsumer));
			lock (startLock)
			{
				if (subscription != null)
					throw new InvalidOperationException("BrokerTellConsumer already started.");
				subscription = source.Start(signal => Handle(signal, handle));
			}
		}

		// The acknowledgement says the utterance ARRIVED, not that the hearer applied it.
		// A `tell` is a directed assertive: the sender reports something it lived, and an
		// assertive is satisfied by being HEARD. Whether the hearer then applies it,
		// refuses it at its own check, or throws, belongs to the hearer and its journal --
		// tying the origin's commitment to it made the sender's record hostage to another
		// actor's domain rules, and left an utterance the hearer merely declined pending
		// forever, indistinguishable from one that never arrived.
		//
		// So the ack goes first and unconditionally. What the origin still learns is the
		// other half: a transport that could NOT deliver reports it, which is the one
		// thing the origin can act on.
		private void Handle(InputSignal signal, Action<ReceivedTell> handle)
		{
			if (!IsTell(signal)) return;
			ReceivedTell received = ToReceived(signal);

			// A tell addressed to another instance of the role is not this receiver's:
			// it is neither acknowledged (the ack says the addressee heard it) nor applied.
			if (!IsAddressedHere(received))
			{
				logger?.Debug($"[BrokerTellConsumer] tell '{received.Id}' on '{source.SourceName}' is addressed to instance '{received.AddresseeInstanceId}', not '{addresseeInstance}'; ignored.");
				return;
			}

			Ack(received);

			try
			{
				handle(received);
			}
			catch (Exception ex)
			{
				// The hearer's failure is the hearer's. It is reported here because this is
				// where it surfaces, and goes no further.
				logger?.Error($"[BrokerTellConsumer] handler threw for tell '{received.Id}' on '{source.SourceName}'", ex);
			}
		}

		private void Ack(ReceivedTell received)
		{
			Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal)
			{
				[BrokerTellWire.HeaderKind] = BrokerTellWire.KindAck,
				[BrokerTellWire.HeaderTellId] = received.Id,
				[BrokerTellWire.HeaderAddressee] = received.Addressee,
				[BrokerTellWire.HeaderAddresseeInstance] = received.AddresseeInstanceId
			};

			try
			{
				// Key by tell id so acks for one envelope stay ordered. Value empty —
				// the ack is carried entirely by headers.
				broker.ProduceAsync(ackTopic, received.Id, headers, string.Empty).GetAwaiter().GetResult();
			}
			catch (Exception ex)
			{
				// A lost ack only delays settlement: the origin stays pending and
				// resolves on the next recovery citation. Never fatal here.
				logger?.Error($"[BrokerTellConsumer] failed to emit ack for tell '{received.Id}' to '{ackTopic}'", ex);
			}
		}

		private bool IsAddressedHere(ReceivedTell received)
		{
			if (addresseeInstance == null) return true;
			return string.Equals(received.AddresseeInstanceId, addresseeInstance, StringComparison.Ordinal);
		}

		private static bool IsTell(InputSignal signal)
		{
			return signal.Headers != null
				&& signal.Headers.TryGetValue(BrokerTellWire.HeaderKind, out string kind)
				&& kind == BrokerTellWire.KindTell;
		}

		private ReceivedTell ToReceived(InputSignal signal)
		{
			IReadOnlyDictionary<string, string> h = signal.Headers;
			return new ReceivedTell(
				Id: Header(h, BrokerTellWire.HeaderTellId),
				MessageName: Header(h, BrokerTellWire.HeaderMessage),
				Addressee: Header(h, BrokerTellWire.HeaderAddressee),
				AddresseeInstanceId: Header(h, BrokerTellWire.HeaderAddresseeInstance),
				Arguments: codec.Decode(signal.Value),
				Check: Header(h, BrokerTellWire.HeaderCheck),
				TraceParent: Header(h, BrokerTellWire.HeaderTraceParent),
				TraceState: Header(h, BrokerTellWire.HeaderTraceState),
				AddresseeKey: Header(h, BrokerTellWire.HeaderAddresseeKey) ?? signal.Key);
		}

		private static string Header(IReadOnlyDictionary<string, string> headers, string key)
		{
			return headers != null && headers.TryGetValue(key, out string value) ? value : null;
		}

		// Let the medium go in the orderly way: no further tell is taken, the one being
		// handled finishes, and the medium confirms the position. Throws when it
		// cannot confirm it, so a handover can stop rather than hand the successor an
		// older position; call again to retry.
		public void Stop()
		{
			if (disposed) throw new ObjectDisposedException(nameof(BrokerTellConsumer));
			IInputSubscription bound;
			lock (startLock) { bound = subscription; }
			bound?.Stop();
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			subscription?.Dispose();
			subscription = null;
		}
	}
}
