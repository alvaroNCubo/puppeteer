using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;

namespace Choreography.Transport.Brokered
{
	// SAME-PROCESS IMessageBroker for tests and single-process harnesses of the
	// full tell -> broker -> receiver -> ack flow without a live broker. Records
	// produced to a topic are retained and delivered synchronously, in order, to
	// every subscriber of that topic.
	//
	// It does NOT cross the process boundary — sender and receiver must be in the
	// same process. For two separately-launched processes on one dev box use
	// LoopbackBroker (TCP loopback, RAM-only). It does not reorder, and adds no
	// latency. It is NOT a model of broker durability.
	//
	// Two ways to build it, matching the two kinds of medium the input seam knows:
	//
	//   * WITHOUT a consumer group it has no memory of positions: every subscriber
	//     is offered the whole retained log from the start, a subscriber that throws
	//     is logged and passed, and Stop is a plain unsubscribe. This is the
	//     deterministic loopback the E2E tests have always used.
	//   * WITH a consumer group it remembers, for that group, how far each stream was
	//     consumed -- the way a broker's committed offsets do. A subscription starts
	//     at the committed position, not at the beginning. A record whose handler
	//     returned is settled; one whose handler threw is NOT, and it is not passed:
	//     delivery stays on it and offers it again at the next activity on the
	//     stream, as a broker that seeks back to an unsettled record would. Stop
	//     commits the settled prefix, and a subscription disposed without Stop
	//     commits nothing -- the next one is offered again whatever was settled
	//     since the last commit, which is what a crash does to a real consumer.
	//     One broker instance holds ONE group; a handover is modelled by the
	//     successor subscribing to the same instance after the outgoing
	//     subscription has stopped.
	//
	// It also models LANES (ILanedBroker), because a lane is an addressing property
	// rather than a durability one, and the placement route deserves to be exercised
	// without a cluster. The model is deliberately literal: a record carries the
	// lane it was produced to, a lane subscriber sees only its own lane, and a
	// whole-topic subscriber sees everything -- the way a consumer group spanning
	// every partition does. A record produced through the unlaned ProduceAsync
	// carries Lane.Unassigned and therefore reaches NO lane subscriber: pretending it
	// landed on lane 0 would be a placement the caller never declared. With a
	// consumer group, the position is remembered per STREAM -- the whole topic, or
	// one lane of it -- as a broker remembers an offset per partition.
	//
	// Either way a subscription is delivered strictly one record after another,
	// in log order, and a record produced while a handler of the same subscription
	// is running is delivered after that handler returns, not inside it.
	public sealed class InProcessBroker : ILanedBroker
	{
		private sealed class TopicState
		{
			internal readonly List<BrokerRecord> Retained = new List<BrokerRecord>();
			internal readonly List<Subscription> Subscribers = new List<Subscription>();
			internal readonly object Gate = new object();
			// Group mode: per stream, the index in Retained of the first record the
			// group has not committed. Key -1 is the whole topic; a lane is its ordinal.
			internal readonly Dictionary<int, int> Committed = new Dictionary<int, int>();
		}

		private const int WholeTopic = -1;

		private readonly ConcurrentDictionary<string, TopicState> topics =
			new ConcurrentDictionary<string, TopicState>(StringComparer.Ordinal);

		// Null = no memory of positions.
		private readonly string consumerGroup;

		// The number of lanes EVERY topic of this broker offers.
		private readonly int laneCount;

		// Test seam: the next N commits fail, as a broker that cannot be reached
		// while a subscription is being stopped.
		private int commitsToFail;

		public InProcessBroker()
		{
			laneCount = 1;
			consumerGroup = null;
		}

		public InProcessBroker(string consumerGroup)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
			laneCount = 1;
			this.consumerGroup = consumerGroup;
		}

		public InProcessBroker(int laneCount)
		{
			if (laneCount < 1)
				throw new ArgumentOutOfRangeException(nameof(laneCount), "A medium offers at least one lane.");
			this.laneCount = laneCount;
			consumerGroup = null;
		}

		public InProcessBroker(int laneCount, string consumerGroup)
		{
			if (laneCount < 1)
				throw new ArgumentOutOfRangeException(nameof(laneCount), "A medium offers at least one lane.");
			ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
			this.laneCount = laneCount;
			this.consumerGroup = consumerGroup;
		}

		private bool RemembersPositions => consumerGroup != null;

		private TopicState StateOf(string topic) => topics.GetOrAdd(topic, _ => new TopicState());

		internal void FailNextCommits(int count)
		{
			if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
			Interlocked.Exchange(ref commitsToFail, count);
		}

		public int LaneCount(string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			return laneCount;
		}

		public Task ProduceAsync(string topic, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
			=> Produce(topic, Lane.Unassigned, key, headers, value, cancellationToken);

		public Task ProduceToLaneAsync(string topic, Lane lane, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
		{
			if (!lane.IsAssigned)
				throw new ArgumentException("Produce to a named lane, or use ProduceAsync for a medium with none.", nameof(lane));
			if (lane.Ordinal >= laneCount)
				throw new ArgumentOutOfRangeException(nameof(lane), $"This broker offers {laneCount} lane(s); lane {lane.Ordinal} does not exist.");
			return Produce(topic, lane, key, headers, value, cancellationToken);
		}

		private Task Produce(string topic, Lane lane, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(value);
			cancellationToken.ThrowIfCancellationRequested();

			// Defensive copy: headers are immutable once on the wire.
			IReadOnlyDictionary<string, string> headerSnapshot =
				headers == null
					? new Dictionary<string, string>(0)
					: new Dictionary<string, string>(headers, StringComparer.Ordinal);

			BrokerRecord record = new BrokerRecord(topic, key, headerSnapshot, value) { Lane = lane };

			TopicState state = StateOf(topic);
			Subscription[] subscribers;
			lock (state.Gate)
			{
				state.Retained.Add(record);
				subscribers = state.Subscribers.ToArray();
			}

			foreach (Subscription subscriber in subscribers)
			{
				subscriber.Pump();
			}

			return Task.CompletedTask;
		}

		public IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			return Attach(topic, Lane.Unassigned, onRecord);
		}

		public IInputSubscription SubscribeToLane(string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			if (!lane.IsAssigned)
				throw new ArgumentException("Subscribe to a named lane, or use Subscribe for the whole topic.", nameof(lane));
			if (lane.Ordinal >= laneCount)
				throw new ArgumentOutOfRangeException(nameof(lane), $"This broker offers {laneCount} lane(s); lane {lane.Ordinal} does not exist.");
			return Attach(topic, lane, onRecord);
		}

		private IInputSubscription Attach(string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			TopicState state = StateOf(topic);
			int stream = lane.IsAssigned ? lane.Ordinal : WholeTopic;
			Subscription subscription;
			lock (state.Gate)
			{
				int start = RemembersPositions && state.Committed.TryGetValue(stream, out int committed) ? committed : 0;
				subscription = new Subscription(this, state, onRecord, lane, stream, start);
				state.Subscribers.Add(subscription);
			}

			// Offer what is already retained from the starting position, so a late
			// subscriber still observes records produced before it joined.
			subscription.Pump();
			return subscription;
		}

		private void Commit(TopicState state, int stream, int position)
		{
			if (Interlocked.Decrement(ref commitsToFail) >= 0)
				throw new InvalidOperationException(
					"The position of the consumer group could not be confirmed; the subscription is stopped but its settled records are not committed.");
			Interlocked.Exchange(ref commitsToFail, 0);

			lock (state.Gate)
			{
				if (!state.Committed.TryGetValue(stream, out int current) || position > current)
					state.Committed[stream] = position;
			}
		}

		private sealed class Subscription : IInputSubscription
		{
			private readonly InProcessBroker owner;
			private readonly TopicState state;
			private readonly Action<BrokerRecord> handler;
			// Lane.Unassigned = the whole topic.
			private readonly Lane lane;
			private readonly int stream;

			// Held while a record is being delivered; taking it is how Stop waits for
			// the delivery in progress. Re-entrant, so a handler that produces to its
			// own topic does not wait for itself.
			private readonly object deliveryGate = new object();
			private bool delivering;

			// Index in the topic's retained log of the next record to consider.
			private int cursor;

			private bool unsubscribed;
			private bool committed;

			internal Subscription(InProcessBroker owner, TopicState state, Action<BrokerRecord> handler, Lane lane, int stream, int start)
			{
				this.owner = owner;
				this.state = state;
				this.handler = handler;
				this.lane = lane;
				this.stream = stream;
				this.cursor = start;
			}

			// Deliver whatever is retained beyond the cursor, one record at a time.
			internal void Pump()
			{
				lock (deliveryGate)
				{
					// A record produced by a running handler of this subscription is
					// delivered by the loop below once that handler returns.
					if (delivering) return;
					delivering = true;
					try
					{
						while (true)
						{
							BrokerRecord record;
							lock (state.Gate)
							{
								if (unsubscribed || cursor >= state.Retained.Count) return;
								record = state.Retained[cursor];
							}

							// A lane subscription is a view of its own lane only.
							if (lane.IsAssigned && record.Lane != lane)
							{
								cursor++;
								continue;
							}

							if (Deliver(record))
							{
								cursor++;
							}
							else if (owner.RemembersPositions)
							{
								// Not settled: stay on it. It is offered again at the next
								// activity on the stream, never passed.
								return;
							}
							else
							{
								cursor++;
							}
						}
					}
					finally
					{
						delivering = false;
					}
				}
			}

			private bool Deliver(BrokerRecord record)
			{
				try
				{
					handler(record);
					return true;
				}
				catch (Exception ex)
				{
					// A subscriber that throws must not tear the subscription down.
					System.Diagnostics.Debug.WriteLine($"[InProcessBroker] subscriber threw for topic '{record.Topic}': {ex.Message}");
					return false;
				}
			}

			public void Stop()
			{
				Unsubscribe();

				if (!owner.RemembersPositions || committed) return;

				// Every record of this stream before the cursor was settled: the cursor
				// never moves past one whose handler threw.
				int settled;
				lock (deliveryGate) { settled = cursor; }
				owner.Commit(state, stream, settled);
				committed = true;
			}

			public void Dispose()
			{
				Unsubscribe();
			}

			// Take no further record, and wait for the one being delivered, if any.
			private void Unsubscribe()
			{
				lock (state.Gate)
				{
					if (unsubscribed) return;
					unsubscribed = true;
					state.Subscribers.Remove(this);
				}
				lock (deliveryGate) { }
			}
		}
	}
}
