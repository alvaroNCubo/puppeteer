using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;
using Choreography.Transport.Brokered;
using Confluent.Kafka;
using Puppeteer;
using Puppeteer.EventSourcing;

namespace Choreography.Transport.Kafka
{
	// Binding of the broker-agnostic IMessageBroker seam to Confluent.Kafka. It
	// lives in an adapter package of its own, so the core (Choreography) assembly
	// takes no dependency on any Kafka client: a host that wants Kafka references
	// this package, and the Confluent.Kafka version it declares is a floor the
	// host may raise. It speaks the Kafka protocol, so the same binding runs
	// against Apache Kafka in a data center and against a Kafka-compatible broker
	// such as Redpanda on a developer box.
	//
	// One shared producer; one consumer per Subscribe. String keys and values;
	// headers are UTF-8 byte pairs. A consumer with no committed offset for its group
	// starts from the earliest retained record, so a fresh instance still observes
	// records produced before it started. Offsets are NOT the library's defaults: the
	// default stores an offset when a record is read, before anyone applied it; see
	// Subscription for how the position is settled after the handler and confirmed
	// on Stop.
	//
	// It also binds the LANE seam (ILanedBroker), where a Kafka partition is the
	// lane. Two Kafka specifics are worth naming, because they are what the
	// lane-addressable contract costs on this client:
	//
	//   * PLACEMENT. A lane produce names TopicPartition explicitly instead of
	//     letting the client's default partitioner hash the key. The consuming side
	//     has to predict the lane from the key, and that partitioner's hash is an
	//     internal detail of one broker — unpredictable from another process, and
	//     unavailable to a producer written against a different medium.
	//   * ASSIGNMENT. A lane subscribe uses Assign(TopicPartition), not
	//     Subscribe(topic): subscribing joins a consumer GROUP, and the group's
	//     rebalance hands out partitions on its own schedule, which is the opposite
	//     of a deterministic share. Assign leaves the group protocol but KEEPS the
	//     GroupId, so committed offsets still travel per (group, partition) the way
	//     they always did — placement changes, offset bookkeeping does not.
	public sealed class KafkaMessageBroker : ILanedBroker, IDisposable
	{
		private readonly KafkaBrokerOptions options;
		private readonly IPuppeteerLogger logger;
		private readonly IProducer<string, string> producer;
		private readonly ConcurrentBag<Subscription> subscriptions = new ConcurrentBag<Subscription>();
		private bool disposed;

		public KafkaMessageBroker(KafkaBrokerOptions options)
			: this(options, new ConsoleLogger())
		{
		}

		public KafkaMessageBroker(KafkaBrokerOptions options, IPuppeteerLogger logger)
		{
			ArgumentNullException.ThrowIfNull(options);
			ArgumentNullException.ThrowIfNull(logger);
			options.Validate();
			this.options = options;
			this.logger = logger;

			producer = new ProducerBuilder<string, string>(BuildProducerConfig(options.BootstrapServers, options.Producer)).Build();
		}

		// Maps the broker-neutral BrokerProducerOptions onto a Confluent.Kafka
		// ProducerConfig. This is the documented compression/batching config path for
		// this adapter: a host passes BrokerProducerOptions and gets the corresponding
		// producer knobs (compression codec, linger, batch size). Extracted as a
		// static, side-effect-free factory so the mapping can be asserted without a
		// live broker. Delivery guarantees (idempotence + acks-all) are the adapter's
		// fixed policy and are not exposed as tunables.
		internal static ProducerConfig BuildProducerConfig(string bootstrapServers, BrokerProducerOptions options)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(bootstrapServers);
			ArgumentNullException.ThrowIfNull(options);

			ProducerConfig config = new ProducerConfig
			{
				BootstrapServers = bootstrapServers,
				// At-least-once: the journal owns dedup (tell id), so a duplicate
				// produce is harmless and we favour not losing a record.
				EnableIdempotence = true,
				Acks = Acks.All,
				CompressionType = MapCompression(options.Compression)
			};

			// Batching widens the window compression collapses repeated prefixes over.
			// Leave the client default when the host did not set the knob.
			if (options.Linger.HasValue)
			{
				config.LingerMs = options.Linger.Value.TotalMilliseconds;
			}

			if (options.BatchSizeBytes.HasValue)
			{
				config.BatchSize = options.BatchSizeBytes.Value;
			}

			return config;
		}

		private static CompressionType MapCompression(BrokerCompression compression)
		{
			return compression switch
			{
				BrokerCompression.None => CompressionType.None,
				BrokerCompression.Gzip => CompressionType.Gzip,
				BrokerCompression.Snappy => CompressionType.Snappy,
				BrokerCompression.Lz4 => CompressionType.Lz4,
				BrokerCompression.Zstd => CompressionType.Zstd,
				_ => throw new ArgumentOutOfRangeException(nameof(compression), compression, "Unsupported broker compression codec for the Confluent.Kafka producer.")
			};
		}

		public async Task ProduceAsync(string topic, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(value);
			if (disposed) throw new ObjectDisposedException(nameof(KafkaMessageBroker));

			// A delivery failure faults the task; BrokerTellTransport translates
			// that into a non-delivery verdict through its failure handler.
			await producer.ProduceAsync(topic, BuildMessage(key, headers, value), cancellationToken).ConfigureAwait(false);
		}

		public async Task ProduceToLaneAsync(string topic, Lane lane, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(value);
			if (!lane.IsAssigned)
				throw new ArgumentException("Produce to a named lane, or use ProduceAsync to let the client place the record.", nameof(lane));
			if (disposed) throw new ObjectDisposedException(nameof(KafkaMessageBroker));

			TopicPartition destination = new TopicPartition(topic, new Partition(lane.Ordinal));
			await producer.ProduceAsync(destination, BuildMessage(key, headers, value), cancellationToken).ConfigureAwait(false);
		}

		// How many partitions the topic has, read from cluster metadata through the
		// producer's own handle (no second connection). The lane map is checked
		// against this at binding time: a map that declares more lanes than the topic
		// has would fold some actors onto a partition that does not exist.
		public int LaneCount(string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			if (disposed) throw new ObjectDisposedException(nameof(KafkaMessageBroker));

			using IAdminClient admin = new DependentAdminClientBuilder(producer.Handle).Build();
			Metadata metadata = admin.GetMetadata(topic, TimeSpan.FromSeconds(10));
			foreach (TopicMetadata topicMetadata in metadata.Topics)
			{
				if (string.Equals(topicMetadata.Topic, topic, StringComparison.Ordinal))
					return topicMetadata.Partitions.Count;
			}
			throw new InvalidOperationException($"Topic '{topic}' is not known to the cluster; its lane count cannot be read.");
		}

		private static Message<string, string> BuildMessage(string key, IReadOnlyDictionary<string, string> headers, string value)
		{
			Message<string, string> message = new Message<string, string>
			{
				Key = key,
				Value = value
			};

			if (headers != null && headers.Count > 0)
			{
				Headers wireHeaders = new Headers();
				foreach (KeyValuePair<string, string> header in headers)
				{
					wireHeaders.Add(header.Key, header.Value == null ? null : Encoding.UTF8.GetBytes(header.Value));
				}
				message.Headers = wireHeaders;
			}

			return message;
		}

		public IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			if (disposed) throw new ObjectDisposedException(nameof(KafkaMessageBroker));

			Subscription subscription = new Subscription(this, topic, Lane.Unassigned, onRecord);
			subscriptions.Add(subscription);
			subscription.Start();
			return subscription;
		}

		public IInputSubscription SubscribeToLane(string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			if (!lane.IsAssigned)
				throw new ArgumentException("Subscribe to a named lane, or use Subscribe to join the group over the whole topic.", nameof(lane));
			if (disposed) throw new ObjectDisposedException(nameof(KafkaMessageBroker));

			Subscription subscription = new Subscription(this, topic, lane, onRecord);
			subscriptions.Add(subscription);
			subscription.Start();
			return subscription;
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;

			foreach (Subscription subscription in subscriptions)
			{
				subscription.Dispose();
			}

			producer.Flush(TimeSpan.FromSeconds(5));
			producer.Dispose();
		}

		// One consumer and one delivery thread per subscription.
		//
		// The group's committed offset is where a subscriber resumes, so it has to mean
		// "everything before this was APPLIED". The client's default stores an offset
		// the moment Consume returns the record -- before the handler has run -- so a
		// stop, or a crash, could commit past records nobody applied. Here the offset is
		// stored only once the handler has RETURNED (the record is settled), and a
		// record whose handler threw is not passed: the consumer seeks back to it and
		// offers it again after a short pause. Auto-commit stays on, so a crash loses at
		// most one commit interval of settled-but-uncommitted records to redelivery.
		//
		// Stop is the orderly end a red-black handover needs: the loop stops taking
		// records, the record being handled finishes, the stored offsets are committed
		// SYNCHRONOUSLY, and only then is the consumer closed. If that commit cannot be
		// confirmed, Stop throws and the consumer stays open with its stored offsets,
		// so calling Stop again retries the commit. Dispose releases the consumer
		// without committing -- the next subscriber of the group is offered again what
		// was settled since the last commit.
		private sealed class Subscription : IInputSubscription
		{
			private readonly KafkaMessageBroker owner;
			private readonly string topic;
			// Lane.Unassigned = the whole topic through the consumer group.
			private readonly Lane lane;
			private readonly Action<BrokerRecord> onRecord;
			private readonly CancellationTokenSource cts = new CancellationTokenSource();
			private readonly object stopGate = new object();
			private IConsumer<string, string> consumer;
			private Thread loop;
			private bool loopEnded;
			private bool closed;

			internal Subscription(KafkaMessageBroker owner, string topic, Lane lane, Action<BrokerRecord> onRecord)
			{
				this.owner = owner;
				this.topic = topic;
				this.lane = lane;
				this.onRecord = onRecord;
			}

			internal void Start()
			{
				ConsumerConfig consumerConfig = new ConsumerConfig
				{
					BootstrapServers = owner.options.BootstrapServers,
					GroupId = owner.options.ConsumerGroup,
					AutoOffsetReset = AutoOffsetReset.Earliest,
					EnableAutoCommit = true,
					// The loop stores each offset itself, once the record is settled.
					EnableAutoOffsetStore = false
				};

				consumer = new ConsumerBuilder<string, string>(consumerConfig)
					// A partition taken away by a rebalance keeps what was settled on it.
					.SetPartitionsRevokedHandler((c, partitions) => CommitStored(c, rethrow: false))
					.Build();

				// Assign, not Subscribe, for a lane: Subscribe joins the consumer group
				// and lets its rebalance decide which partitions this consumer gets,
				// which is exactly the non-determinism a declared share exists to
				// remove. Assign leaves the group protocol while KEEPING the GroupId
				// above, so committed offsets are still stored per (group, partition).
				if (lane.IsAssigned)
					consumer.Assign(new TopicPartition(topic, new Partition(lane.Ordinal)));
				else
					consumer.Subscribe(topic);

				string label = lane.IsAssigned ? $"kafka-consume:{topic}#{lane}" : $"kafka-consume:{topic}";
				loop = new Thread(Run) { IsBackground = true, Name = label };
				loop.Start();
			}

			private void Run()
			{
				while (!cts.IsCancellationRequested)
				{
					ConsumeResult<string, string> result;
					try
					{
						result = consumer.Consume(cts.Token);
					}
					catch (OperationCanceledException)
					{
						break;
					}
					catch (ConsumeException ex)
					{
						owner.logger.Error($"[KafkaMessageBroker] consume error on '{topic}': {ex.Error.Reason}", ex);
						continue;
					}

					if (result == null || result.Message == null) continue;

					Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal);
					if (result.Message.Headers != null)
					{
						foreach (IHeader header in result.Message.Headers)
						{
							byte[] bytes = header.GetValueBytes();
							headers[header.Key] = bytes == null ? null : Encoding.UTF8.GetString(bytes);
						}
					}

					// Report the partition the record actually came from, so a consumer
					// can tell where it was placed rather than assume it.
					BrokerRecord record = new BrokerRecord(topic, result.Message.Key, headers, result.Message.Value)
					{
						Lane = result.Partition.IsSpecial ? Lane.Unassigned : Lane.Of(result.Partition.Value)
					};
					bool settled;
					try
					{
						onRecord(record);
						settled = true;
					}
					catch (Exception ex)
					{
						owner.logger.Error($"[KafkaMessageBroker] handler threw for '{topic}', offset {result.Offset.Value}; it will be offered again: {ex.Message}", ex);
						settled = false;
					}

					try
					{
						if (settled)
						{
							consumer.StoreOffset(result);
						}
						else
						{
							// Not settled: go back to it, so it is offered again instead of passed.
							consumer.Seek(result.TopicPartitionOffset);
							cts.Token.WaitHandle.WaitOne(owner.options.RetryBackoff);
						}
					}
					catch (KafkaException ex)
					{
						owner.logger.Error($"[KafkaMessageBroker] could not record the position of offset {result.Offset.Value} on '{topic}': {ex.Error.Reason}", ex);
					}
				}
			}

			public void Stop()
			{
				lock (stopGate)
				{
					if (closed) return;
					EndLoop();

					// The loop has ended, so nothing else is using the consumer.
					CommitStored(consumer, rethrow: true);

					try { consumer.Close(); }
					catch (KafkaException ex) { owner.logger.Error($"[KafkaMessageBroker] close after commit failed on '{topic}': {ex.Error.Reason}", ex); }
					consumer.Dispose();
					closed = true;
				}
			}

			public void Dispose()
			{
				lock (stopGate)
				{
					if (closed) return;
					EndLoop();
					// No commit: whatever was settled since the last commit is offered again
					// to the next subscriber of the group.
					consumer.Dispose();
					closed = true;
				}
				cts.Dispose();
			}

			private void EndLoop()
			{
				if (loopEnded) return;
				cts.Cancel();
				if (!loop.Join(owner.options.InFlightGrace))
					throw new InvalidOperationException(
						$"The record being handled on '{topic}' did not finish within {owner.options.InFlightGrace.TotalSeconds:0}s; the position cannot be confirmed while it runs.");
				loopEnded = true;
			}

			private void CommitStored(IConsumer<string, string> target, bool rethrow)
			{
				try
				{
					target.Commit();
				}
				catch (KafkaException ex) when (ex.Error.Code == ErrorCode.Local_NoOffset)
				{
					// Nothing was settled since the last commit: nothing to confirm.
				}
				catch (KafkaException ex)
				{
					owner.logger.Error($"[KafkaMessageBroker] could not commit the settled position on '{topic}': {ex.Error.Reason}", ex);
					if (rethrow)
						throw new InvalidOperationException(
							$"The settled position on '{topic}' could not be committed: {ex.Error.Reason}. The consumer stays open with it; call Stop again to retry.",
							ex);
				}
			}
		}
	}
}
