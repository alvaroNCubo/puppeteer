using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Ensemble;
using Choreography.Input;
using Choreography.Transport.Brokered;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Choreography.Transport.RabbitMq
{
	// One consumer of one (group, stream) queue, on a channel of its own.
	//
	// The channel's prefetch is ONE, and its deliveries are dispatched one after
	// the other, so the subscription takes the next record only once the handler
	// returned for the previous one. The handler's return is what settles the
	// record (ack); a handler that throws leaves it unsettled, and it is given
	// back to the head of the queue after a pause (nack with requeue).
	internal sealed class RabbitMqSubscription : IInputSubscription
	{
		private readonly RabbitMqMessageBroker owner;
		private readonly string topic;
		private readonly Lane lane;
		private readonly Action<BrokerRecord> onRecord;
		private readonly string queue;

		// Held while a record is being handled; taking it is how Stop waits for the
		// record in hand.
		private readonly SemaphoreSlim handling = new SemaphoreSlim(1, 1);

		// Set when the subscription starts to let go. A record delivered after that
		// point is not handled: it is given back, unsettled.
		private readonly CancellationTokenSource stopping = new CancellationTokenSource();

		private readonly object stopGate = new object();
		private IChannel channel;
		private string consumerTag;
		private bool closed;
		private Exception stopFailure;

		private RabbitMqSubscription(RabbitMqMessageBroker owner, string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			this.owner = owner;
			this.topic = topic;
			this.lane = lane;
			this.onRecord = onRecord;
			this.queue = RabbitMqTopology.QueueName(topic, owner.Options.ConsumerGroup, lane);
		}

		internal static RabbitMqSubscription Open(RabbitMqMessageBroker owner, string topic, Lane lane, Action<BrokerRecord> onRecord)
		{
			RabbitMqSubscription subscription = new RabbitMqSubscription(owner, topic, lane, onRecord);
			subscription.StartAsync().GetAwaiter().GetResult();
			return subscription;
		}

		private async Task StartAsync()
		{
			await owner.EnsureExchangeAsync(topic, CancellationToken.None).ConfigureAwait(false);

			channel = await owner.Connection.CreateChannelAsync().ConfigureAwait(false);
			await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false).ConfigureAwait(false);
			await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false,
				arguments: RabbitMqTopology.QueueArguments()).ConfigureAwait(false);
			await channel.QueueBindAsync(queue, RabbitMqTopology.ExchangeName(topic), RabbitMqTopology.BindingKey(lane)).ConfigureAwait(false);

			AsyncEventingBasicConsumer consumer = new AsyncEventingBasicConsumer(channel);
			consumer.ReceivedAsync += OnDeliveryAsync;
			consumerTag = await channel.BasicConsumeAsync(queue, autoAck: false, consumer: consumer).ConfigureAwait(false);
		}

		private async Task OnDeliveryAsync(object sender, BasicDeliverEventArgs delivery)
		{
			await handling.WaitAsync().ConfigureAwait(false);
			try
			{
				if (stopping.IsCancellationRequested)
				{
					// Taken after the stop began: give it back, unsettled, for the next
					// consumer of the group.
					await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true).ConfigureAwait(false);
					return;
				}

				// The body is only valid during this callback: the record copies it.
				BrokerRecord record = ToRecord(delivery);
				bool settled;
				try
				{
					onRecord(record);
					settled = true;
				}
				catch (Exception ex)
				{
					owner.Logger.Error($"[RabbitMqMessageBroker] handler threw for '{queue}'; the record will be offered again: {ex.Message}", ex);
					settled = false;
				}

				if (settled)
				{
					await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false).ConfigureAwait(false);
				}
				else
				{
					// Not settled: give it back to the head of the queue after a pause, so
					// it is offered again instead of passed, without spinning.
					try { await Task.Delay(owner.Options.RetryBackoff, stopping.Token).ConfigureAwait(false); }
					catch (OperationCanceledException) { }
					await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true).ConfigureAwait(false);
				}
			}
			catch (Exception ex)
			{
				// The channel is gone (a Dispose, a lost connection): the broker gives the
				// unacknowledged record back to the group's next consumer.
				owner.Logger.Error($"[RabbitMqMessageBroker] could not settle a record on '{queue}'; the broker will redeliver it: {ex.Message}", ex);
			}
			finally
			{
				handling.Release();
			}
		}

		private BrokerRecord ToRecord(BasicDeliverEventArgs delivery)
		{
			Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.Ordinal);
			string key = null;
			IDictionary<string, object> wire = delivery.BasicProperties?.Headers;
			if (wire != null)
			{
				foreach (KeyValuePair<string, object> header in wire)
				{
					string text = header.Value switch
					{
						null => null,
						byte[] bytes => Encoding.UTF8.GetString(bytes),
						_ => header.Value.ToString()
					};
					if (string.Equals(header.Key, RabbitMqTopology.KeyHeader, StringComparison.Ordinal)) key = text;
					else headers[header.Key] = text;
				}
			}

			return new BrokerRecord(topic, key, headers, Encoding.UTF8.GetString(delivery.Body.Span))
			{
				Lane = RabbitMqTopology.LaneOf(delivery.RoutingKey)
			};
		}

		// The orderly end: take nothing further, let the record in hand finish, then
		// close the channel in order. The broker processes a channel's frames in
		// order, so a confirmed close means every acknowledgement sent on it was
		// applied: the queue now starts exactly after the last record handled.
		public void Stop()
		{
			lock (stopGate)
			{
				if (closed)
				{
					if (stopFailure != null) throw NotConfirmed(stopFailure);
					return;
				}

				stopping.Cancel();
				Exception failure = null;
				try
				{
					channel.BasicCancelAsync(consumerTag).GetAwaiter().GetResult();
				}
				catch (Exception ex)
				{
					failure = ex;
				}

				if (!handling.Wait(owner.Options.InFlightGrace))
					throw new InvalidOperationException(
						$"The record being handled on '{queue}' did not finish within {owner.Options.InFlightGrace.TotalSeconds:0}s; " +
						"the position cannot be confirmed while it runs. Call Stop again once it has finished.");
				handling.Release();

				if (failure == null)
				{
					try
					{
						channel.CloseAsync().GetAwaiter().GetResult();
					}
					catch (Exception ex)
					{
						failure = ex;
					}
				}

				closed = true;
				if (failure != null)
				{
					stopFailure = failure;
					throw NotConfirmed(failure);
				}
			}
		}

		// The end of a process that does not stop in order: the channel is dropped,
		// and the record in hand, if any, goes back to the group's next consumer.
		public void Dispose()
		{
			lock (stopGate)
			{
				if (closed) return;
				closed = true;
				stopping.Cancel();
				try { channel.AbortAsync().GetAwaiter().GetResult(); } catch { }
			}
		}

		private InvalidOperationException NotConfirmed(Exception cause)
			=> new InvalidOperationException(
				$"The position of '{queue}' could not be confirmed: the channel was lost before it closed in order, so an " +
				"acknowledgement may not have reached the broker. The broker redelivers what it did not see acknowledged " +
				"(at most the one record in hand) to the group's next consumer: at least once, never lost. Do not treat " +
				"this handover as exact.",
				cause);
	}
}
