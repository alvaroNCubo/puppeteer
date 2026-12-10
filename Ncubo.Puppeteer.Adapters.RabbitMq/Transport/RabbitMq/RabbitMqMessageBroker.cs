using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;
using Choreography.Transport.Brokered;
using Puppeteer;
using Puppeteer.EventSourcing;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;

namespace Choreography.Transport.RabbitMq
{
	// ILanedBroker over RabbitMQ (AMQP 0-9-1, classic queues): the same broker seam
	// the Kafka binding offers, so a host chooses its medium by configuration and
	// the tell, Dispatch and lane code above it does not change. Light enough for a
	// development loop on one machine and for small deployments; see
	// RabbitMqTopology for how topics, lanes and consumer groups land on
	// exchanges and queues.
	//
	// What carries over from the seam unchanged:
	//
	//   * ORDER. Each subscription consumes with a prefetch of ONE: the next record
	//     is not delivered before the handler returned for the previous one.
	//   * SETTLING. A record is acknowledged only once its handler RETURNED. A
	//     record whose handler threw is given back (nack with requeue) after a
	//     pause, and a requeued record goes back to the head of its queue: it is
	//     offered again, never passed.
	//   * ONE ACTIVE CONSUMER PER LANE. Every queue is single-active-consumer, so
	//     the broker itself serves a (group, lane) to one consumer at a time. A
	//     waiting consumer is activated as soon as the active one cancels, which
	//     can overlap the outgoing record in hand with the successor's next one:
	//     an exact handover still binds the successor after Stop returned.
	//   * THE ORDERLY STOP. Stop cancels the consumer, lets the record in hand
	//     finish, and closes the channel in order -- the broker processes a
	//     channel's frames in order, so its acknowledgements are all applied
	//     before it confirms the close.
	//
	// What differs from Kafka, because RabbitMQ is not a log, and is part of the
	// contract rather than hidden:
	//
	//   * A NEW consumer group sees nothing published before its queues existed.
	//     Within one group -- a red-black handover -- the queues persist, so the
	//     successor receives everything the outgoing node left, including what
	//     arrived while nobody consumed.
	//   * A record routed to NO queue would be dropped by the broker. It is
	//     published mandatory with publisher confirmations instead, so the produce
	//     FAILS: an honest non-delivery rather than a silent loss. Bind the
	//     consumers -- or declare their queues -- before producing.
	//   * The position is per message, not per commit interval. A node that dies
	//     without stopping redelivers at most the one record it had in hand; and a
	//     Stop whose close cannot be confirmed cannot be retried into a
	//     confirmation (the acknowledgements belonged to the lost channel): that
	//     one record is redelivered to the next consumer. At least once, never
	//     lost.
	public sealed class RabbitMqMessageBroker : ILanedBroker, IAsyncDisposable, IDisposable
	{
		private readonly RabbitMqBrokerOptions options;
		private readonly IPuppeteerLogger logger;
		private readonly IConnection connection;

		// Publishing goes through one confirm-tracking channel, one record at a
		// time: a channel is not to be shared by concurrent publishers.
		private readonly SemaphoreSlim publishGate = new SemaphoreSlim(1, 1);
		private IChannel publishChannel;

		private readonly ConcurrentDictionary<string, bool> declaredExchanges =
			new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
		private readonly ConcurrentBag<RabbitMqSubscription> subscriptions = new ConcurrentBag<RabbitMqSubscription>();
		private volatile bool disposed;

		public RabbitMqMessageBroker(RabbitMqBrokerOptions options)
			: this(options, new ConsoleLogger())
		{
		}

		public RabbitMqMessageBroker(RabbitMqBrokerOptions options, IPuppeteerLogger logger)
		{
			ArgumentNullException.ThrowIfNull(options);
			ArgumentNullException.ThrowIfNull(logger);
			options.Validate();
			this.options = options;
			this.logger = logger;

			ConnectionFactory factory = new ConnectionFactory
			{
				Uri = options.Endpoint,
				ClientProvidedName = $"puppeteer:{options.ConsumerGroup}",
				// One delivery at a time per channel: what keeps a subscription's order.
				ConsumerDispatchConcurrency = 1
			};
			connection = factory.CreateConnectionAsync().GetAwaiter().GetResult();
			publishChannel = OpenPublishChannelAsync().GetAwaiter().GetResult();
		}

		internal IConnection Connection => connection;
		internal RabbitMqBrokerOptions Options => options;
		internal IPuppeteerLogger Logger => logger;

		// The lane count this broker declares on every topic. A topic declared by
		// another process with a different count makes this throw rather than
		// answer: the two would place records on lanes the other does not read.
		public int LaneCount(string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ThrowIfDisposed();
			EnsureExchangeAsync(topic, CancellationToken.None).GetAwaiter().GetResult();
			return options.LaneCount;
		}

		public Task ProduceAsync(string topic, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
			=> PublishAsync(topic, Lane.Unassigned, key, headers, value, cancellationToken);

		public Task ProduceToLaneAsync(string topic, Lane lane, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken = default)
		{
			if (!lane.IsAssigned)
				throw new ArgumentException("Produce to a named lane, or use ProduceAsync for an unlaned record.", nameof(lane));
			if (lane.Ordinal >= options.LaneCount)
				throw new ArgumentOutOfRangeException(nameof(lane), $"This broker declares {options.LaneCount} lane(s); lane {lane.Ordinal} does not exist.");
			return PublishAsync(topic, lane, key, headers, value, cancellationToken);
		}

		private async Task PublishAsync(string topic, Lane lane, string key, IReadOnlyDictionary<string, string> headers, string value, CancellationToken cancellationToken)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(value);
			ThrowIfDisposed();

			await EnsureExchangeAsync(topic, cancellationToken).ConfigureAwait(false);

			BasicProperties properties = new BasicProperties
			{
				Persistent = true,
				Headers = WireHeaders(key, headers)
			};
			string routingKey = RabbitMqTopology.RoutingKey(lane);
			ReadOnlyMemory<byte> body = Encoding.UTF8.GetBytes(value);

			await publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				await publishChannel.BasicPublishAsync(RabbitMqTopology.ExchangeName(topic), routingKey, mandatory: true,
					basicProperties: properties, body: body, cancellationToken: cancellationToken).ConfigureAwait(false);
			}
			catch (PublishException ex) when (ex.IsReturn)
			{
				throw new InvalidOperationException(
					$"No queue is bound to '{topic}' for '{routingKey}': no consumer group has declared one, and the broker would " +
					"have dropped the record. Bind the consumers, or declare their queues, before producing.", ex);
			}
			finally
			{
				publishGate.Release();
			}
		}

		public IInputSubscription Subscribe(string topic, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			ThrowIfDisposed();
			return Track(RabbitMqSubscription.Open(this, topic, Lane.Unassigned, onRecord));
		}

		public IInputSubscription SubscribeToLane(string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ArgumentNullException.ThrowIfNull(onRecord);
			if (!lane.IsAssigned)
				throw new ArgumentException("Subscribe to a named lane, or use Subscribe for the whole topic.", nameof(lane));
			if (lane.Ordinal >= options.LaneCount)
				throw new ArgumentOutOfRangeException(nameof(lane), $"This broker declares {options.LaneCount} lane(s); lane {lane.Ordinal} does not exist.");
			ThrowIfDisposed();
			return Track(RabbitMqSubscription.Open(this, topic, lane, onRecord));
		}

		// Declare this group's queue for the whole topic WITHOUT consuming from it,
		// so records produced before the consumers start are kept for them. A
		// deployment step, for when producers may run first.
		public void DeclareQueue(string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ThrowIfDisposed();
			DeclareQueuesAsync(topic, new[] { Lane.Unassigned }).GetAwaiter().GetResult();
		}

		// The same for every lane of the topic, for a group that consumes by lane.
		public void DeclareLaneQueues(string topic)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(topic);
			ThrowIfDisposed();
			Lane[] lanes = new Lane[options.LaneCount];
			for (int ordinal = 0; ordinal < lanes.Length; ordinal++) lanes[ordinal] = Lane.Of(ordinal);
			DeclareQueuesAsync(topic, lanes).GetAwaiter().GetResult();
		}

		private async Task DeclareQueuesAsync(string topic, IEnumerable<Lane> lanes)
		{
			await EnsureExchangeAsync(topic, CancellationToken.None).ConfigureAwait(false);
			await using IChannel channel = await connection.CreateChannelAsync().ConfigureAwait(false);
			foreach (Lane lane in lanes)
			{
				string queue = RabbitMqTopology.QueueName(topic, options.ConsumerGroup, lane);
				await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
					arguments: RabbitMqTopology.QueueArguments()).ConfigureAwait(false);
				await channel.QueueBindAsync(queue, RabbitMqTopology.ExchangeName(topic), RabbitMqTopology.BindingKey(lane)).ConfigureAwait(false);
			}
		}

		// Declare the topic's exchange and its lane-count marker, once per topic. The
		// broker refuses to declare the marker again with a different lane count,
		// which is how a disagreement about the lane count surfaces.
		internal async Task EnsureExchangeAsync(string topic, CancellationToken cancellationToken)
		{
			if (declaredExchanges.ContainsKey(topic)) return;

			await publishGate.WaitAsync(cancellationToken).ConfigureAwait(false);
			try
			{
				if (declaredExchanges.ContainsKey(topic)) return;
				try
				{
					await publishChannel.ExchangeDeclareAsync(RabbitMqTopology.ExchangeName(topic), ExchangeType.Topic,
						durable: true, autoDelete: false, cancellationToken: cancellationToken).ConfigureAwait(false);
				}
				catch (OperationInterruptedException ex)
				{
					// A refused declaration closes the channel; publishing needs a new one.
					publishChannel = await OpenPublishChannelAsync().ConfigureAwait(false);
					throw new InvalidOperationException(
						$"An exchange named '{topic}' already exists and is not a durable topic exchange; it cannot carry this topic.", ex);
				}
				try
				{
					await publishChannel.QueueDeclareAsync(RabbitMqTopology.LaneCountMarker(topic), durable: true, exclusive: false,
						autoDelete: false, arguments: RabbitMqTopology.LaneCountMarkerArguments(options.LaneCount),
						cancellationToken: cancellationToken).ConfigureAwait(false);
				}
				catch (OperationInterruptedException ex)
				{
					publishChannel = await OpenPublishChannelAsync().ConfigureAwait(false);
					throw new InvalidOperationException(
						$"Topic '{topic}' was declared with a different lane count than this broker's ({options.LaneCount}). " +
						"Every process using a topic must agree on its lane count, or records land on lanes the others do not read.", ex);
				}
				declaredExchanges[topic] = true;
			}
			finally
			{
				publishGate.Release();
			}
		}

		private Task<IChannel> OpenPublishChannelAsync()
			=> connection.CreateChannelAsync(new CreateChannelOptions(
				publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));

		private static IDictionary<string, object> WireHeaders(string key, IReadOnlyDictionary<string, string> headers)
		{
			Dictionary<string, object> wire = new Dictionary<string, object>(StringComparer.Ordinal);
			if (headers != null)
			{
				foreach (KeyValuePair<string, string> header in headers)
				{
					wire[header.Key] = header.Value == null ? null : Encoding.UTF8.GetBytes(header.Value);
				}
			}
			// AMQP has no record key; it travels as a reserved header.
			if (key != null) wire[RabbitMqTopology.KeyHeader] = Encoding.UTF8.GetBytes(key);
			return wire;
		}

		private RabbitMqSubscription Track(RabbitMqSubscription subscription)
		{
			subscriptions.Add(subscription);
			return subscription;
		}

		private void ThrowIfDisposed()
		{
			if (disposed) throw new ObjectDisposedException(nameof(RabbitMqMessageBroker));
		}

		// Ending the broker ends its subscriptions WITHOUT the orderly stop: the
		// record each one had in hand is redelivered to the group's next consumer.
		// Call Stop on the subscriptions first for a handover.
		public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

		public async ValueTask DisposeAsync()
		{
			if (disposed) return;
			disposed = true;

			foreach (RabbitMqSubscription subscription in subscriptions)
			{
				try { subscription.Dispose(); } catch { }
			}
			try { await publishChannel.CloseAsync().ConfigureAwait(false); } catch { }
			try { await connection.CloseAsync().ConfigureAwait(false); } catch { }
			connection.Dispose();
			publishGate.Dispose();
		}
	}
}
