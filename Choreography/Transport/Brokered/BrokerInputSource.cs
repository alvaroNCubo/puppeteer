using System;
using System.Collections.Generic;
using Choreography.Ensemble;
using Choreography.Input;

namespace Choreography.Transport.Brokered
{
	// Models a broker topic AS an InputSource — the input seam's broker adapter.
	// This is what lets Kafka, the InProcessBroker, and the LoopbackBroker stop
	// being special-cased inside the consume-processing: each is an IMessageBroker,
	// and ONE adapter turns any IMessageBroker subscription into the medium-agnostic
	// IInputSource the consume side (Dispatch / Saga) reads from.
	//
	//   KafkaMessageBroker    ─┐
	//   InProcessBroker        ├─►  BrokerInputSource (IInputSource)  ─►  Dispatch.ConsumeFrom
	//   LoopbackBroker        ─┘
	//
	// The MEDIUM (which broker, which topic) is fixed here, in the SOURCE; the
	// consume-processing never names it. Subscribe's retained-log replay (the
	// behaviour InProcessBroker and the LoopbackBroker hub both implement, and that
	// Kafka's earliest-offset group gives) flows straight through, so a late-bound
	// consumer still observes records produced before it joined.
	//
	// A BrokerRecord maps to an InputSignal field-for-field. The signal Id defaults
	// to the record Key (the broker's per-instance ordering key); a host whose
	// records carry a distinct correlation id in a header should supply an idFrom
	// selector so idempotency keys on that instead.
	//
	// OverLanes narrows the medium to a SHARE of a laned topic: the source binds one
	// subscription per owned lane instead of one per topic, so two instances reading
	// the same topic with disjoint ownership never see each other's records. That is
	// the medium half of a staged handover. It is a narrowing of the SOURCE only —
	// the signal that comes out is the same shape, and the routing above it does not
	// learn that lanes exist.
	public sealed class BrokerInputSource : IInputSource
	{
		private readonly IMessageBroker broker;
		private readonly string topic;
		private readonly Func<BrokerRecord, string> idFrom;
		// null = the whole topic (the unlaned source, unchanged).
		private readonly LaneOwnership ownership;
		private readonly object startLock = new object();
		private bool started;

		// broker  — any IMessageBroker (Kafka in prod; InProc/Loopback in dev/test).
		// topic   — the topic this source draws from. Also the SourceName.
		// idFrom  — optional: derive the idempotency id from a record (e.g. read a
		//           correlation header). Defaults to the record Key.
		public BrokerInputSource(IMessageBroker broker, string topic, Func<BrokerRecord, string> idFrom = null)
		{
			this.broker = broker ?? throw new ArgumentNullException(nameof(broker));
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			this.topic = topic;
			this.idFrom = idFrom ?? (r => r.Key);
			this.ownership = null;
		}

		private BrokerInputSource(ILanedBroker broker, string topic, LaneOwnership ownership, Func<BrokerRecord, string> idFrom)
		{
			this.broker = broker;
			this.topic = topic;
			this.ownership = ownership;
			this.idFrom = idFrom ?? (r => r.Key);
		}

		// Draw from the lanes this instance OWNS rather than from the whole topic.
		// The ownership carries the LaneMap with it, so the lane count the map
		// declares can be checked against the count the medium actually offers —
		// see Start.
		public static BrokerInputSource OverLanes(ILanedBroker broker, string topic, LaneOwnership ownership, Func<BrokerRecord, string> idFrom = null)
		{
			ArgumentNullException.ThrowIfNull(broker);
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(ownership);
			return new BrokerInputSource(broker, topic, ownership, idFrom);
		}

		// The topic, plus the owned lanes when the source is a share of one. Purely
		// diagnostic — but on a laned topic the lanes are half of what identifies
		// this consumer, so a trace that named only the topic would not tell two
		// instances apart.
		public string SourceName
		{
			get
			{
				if (ownership == null) return topic;
				List<string> ordinals = new List<string>(ownership.Owned.Count);
				foreach (Lane lane in ownership.Owned) ordinals.Add(lane.ToString());
				return $"{topic}[{string.Join(",", ordinals)}]";
			}
		}

		public IInputSubscription Start(Action<InputSignal> onSignal)
		{
			ArgumentNullException.ThrowIfNull(onSignal);
			lock (startLock)
			{
				if (started)
					throw new InvalidOperationException($"BrokerInputSource for topic '{topic}' already started. Bind a source once; share the broker for multiple topics.");
				started = true;
			}

			if (ownership == null)
			{
				return broker.Subscribe(topic, record => onSignal(ToSignal(record)));
			}

			ILanedBroker laned = (ILanedBroker)broker;

			// Fail loudly on a map that does not describe this medium. A map with
			// MORE lanes than the topic has would fold some actors onto a lane that
			// does not exist, and those actors would never be consumed by anyone —
			// a silence that looks exactly like an idle system.
			int mediumLanes = laned.LaneCount(topic);
			if (mediumLanes != ownership.Map.LaneCount)
				throw new InvalidOperationException(
					$"Topic '{topic}' offers {mediumLanes} lane(s) but the lane map declares {ownership.Map.LaneCount}. "
					+ "The map must describe the medium it places records on.");

			List<IInputSubscription> subscriptions = new List<IInputSubscription>(ownership.Owned.Count);
			try
			{
				foreach (Lane lane in ownership.Owned)
				{
					subscriptions.Add(laned.SubscribeToLane(topic, lane, record => onSignal(ToSignal(record))));
				}
			}
			catch
			{
				// A partial binding is worse than none: it would consume a subset of
				// the share and look healthy. Unwind what did bind, then surface.
				foreach (IInputSubscription bound in subscriptions)
				{
					try { bound.Dispose(); } catch { }
				}
				throw;
			}

			return new LaneSubscriptions(topic, subscriptions);
		}

		private InputSignal ToSignal(BrokerRecord record)
		{
			string id = idFrom(record);
			return new InputSignal(id, record.Key, record.Headers, record.Value);
		}

		// One subscription over the per-lane ones, so a share of a topic is stopped
		// the same way a whole one is. Stop lets EVERY lane go in the orderly way and
		// throws if any of them could not confirm its position; a lane already
		// confirmed is not confirmed again, so a retry only retries the ones that
		// failed.
		private sealed class LaneSubscriptions : IInputSubscription
		{
			private readonly string topic;
			private readonly List<IInputSubscription> subscriptions;
			private bool disposed;

			internal LaneSubscriptions(string topic, List<IInputSubscription> subscriptions)
			{
				this.topic = topic;
				this.subscriptions = subscriptions;
			}

			public void Stop()
			{
				List<Exception> failures = null;
				foreach (IInputSubscription subscription in subscriptions)
				{
					try
					{
						subscription.Stop();
					}
					catch (Exception ex)
					{
						(failures ??= new List<Exception>()).Add(ex);
					}
				}

				if (failures != null)
					throw new InvalidOperationException(
						$"{failures.Count} lane(s) of '{topic}' could not confirm their position; call Stop again to retry.",
						new AggregateException(failures));
			}

			public void Dispose()
			{
				if (disposed) return;
				disposed = true;
				foreach (IInputSubscription subscription in subscriptions)
				{
					try { subscription.Dispose(); } catch { }
				}
			}
		}
	}
}
