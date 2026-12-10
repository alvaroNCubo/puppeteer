using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Choreography.StageManager;
using Choreography.Transport.Brokered;
using Puppeteer;
using Puppeteer.EventSourcing.Interpreter;
using Puppeteer.Tell;

namespace Choreography.Transport.StageManager
{
	// Makes every Stage transport -- Iroh, SimpleX, HTTPS, MQTT, in-memory -- usable as
	// a transport for the Tell primitive. Without it the two planes were disjoint: a
	// tell could only travel over a broker, so two peers with no broker between them
	// could not say anything to each other at all.
	//
	// It does NOT establish channels. Deciding who is connected to whom is the Stage's
	// business and it already does it (casting, handshake, resume); this rides the
	// channels it is handed. What it owns is the part the Stage has no opinion about:
	// which logical addressee a sentence names, which peer that is, and what becomes of
	// an utterance that was sent and never answered.
	//
	// The three things the Tell plane needs from a transport, and where each comes from:
	//
	//   delivery   -> IStageManagerChannel.SendAsync
	//   the ack    -> the peer's TellUtteranceAck, read off IStageManagerChannel.Receive
	//   the FAILURE-> IStageManagerChannel.OnDisconnected
	//
	// That last one is why this adapter closes a hole rather than only filling a gap. A
	// tell whose channel dropped before it was acknowledged used to stay pending with
	// nothing able to conclude anything about it, because only a broker ever reported a
	// failure. A dropped channel IS the report, and it needs no timeout to produce: the
	// transport knows the moment it happens.
	public sealed class StageManagerTellTransport : ITransport, IDisposable
	{
		private readonly PerformerId localId;
		private readonly TellPeerTable peers;
		private readonly ITellPayloadCodec codec;
		private readonly IPuppeteerLogger logger;

		private readonly ConcurrentDictionary<PerformerId, IStageManagerChannel> channels = new ConcurrentDictionary<PerformerId, IStageManagerChannel>();
		private readonly ConcurrentDictionary<string, PendingUtterance> pending = new ConcurrentDictionary<string, PendingUtterance>();
		private readonly ConcurrentDictionary<string, TellFate> fates = new ConcurrentDictionary<string, TellFate>(StringComparer.Ordinal);
		private readonly CancellationTokenSource pumps = new CancellationTokenSource();

		private Action<AckEnvelope> ackHandler;
		private Action<TellFailure> failureHandler;
		private Action<ReceivedTell> receiveHandler;
		private readonly object handlerLock = new object();
		private bool disposed;

		private readonly record struct PendingUtterance(PerformerId Peer, string Addressee);

		public StageManagerTellTransport(
			PerformerId localId,
			TellPeerTable peers,
			string witnessName = "stage",
			ITellPayloadCodec payloadCodec = null,
			IPuppeteerLogger logger = null)
		{
			ArgumentNullException.ThrowIfNull(peers);
			ArgumentException.ThrowIfNullOrWhiteSpace(witnessName);

			this.localId = localId;
			this.peers = peers;
			this.codec = payloadCodec ?? DefaultTellPayloadCodec.Instance;
			this.logger = logger;
			WitnessName = witnessName;
		}

		public string WitnessName { get; }

		// Hand the adapter a channel the Stage already established. Both directions ride
		// it: utterances out, acknowledgements back, and utterances the peer sends here.
		public void UseChannel(IStageManagerChannel channel)
		{
			ArgumentNullException.ThrowIfNull(channel);
			if (disposed) throw new ObjectDisposedException(nameof(StageManagerTellTransport));

			channels[channel.RemotePerformerId] = channel;
			channel.OnDisconnected += OnChannelLost;
			_ = Task.Run(() => Pump(channel));
		}

		// The hearer's side. What it does with a tell -- apply it, refuse it, throw -- is
		// its own business and never travels back: the acknowledgement is emitted here,
		// on arrival, because a tell is an assertive and an assertive is satisfied by
		// being heard.
		public void OnReceive(Action<ReceivedTell> handle)
		{
			ArgumentNullException.ThrowIfNull(handle);
			lock (handlerLock) { receiveHandler = handle; }
		}

		public Task SendAsync(TellEnvelope envelope, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (disposed) throw new ObjectDisposedException(nameof(StageManagerTellTransport));

			PerformerId peer = peers.Resolve(envelope.Addressee, envelope.AddresseeInstanceId);
			if (!channels.TryGetValue(peer, out IStageManagerChannel channel) || !channel.IsConnected)
			{
				// Not reachable right now. This is exactly the verdict the origin is
				// entitled to, and the only one: it could not be delivered.
				ReportFailure(envelope.Id, envelope.Addressee, "no connected channel to the peer bound for this addressee");
				return Task.CompletedTask;
			}

			TellUtterance message = new TellUtterance(
				localId,
				envelope.Id,
				envelope.MessageName,
				envelope.Addressee,
				envelope.AddresseeInstanceId,
				codec.Encode(envelope.Values),
				envelope.Check,
				envelope.TraceParent);

			pending[envelope.Id] = new PendingUtterance(peer, envelope.Addressee);
			fates[envelope.Id] = TellFate.InFlight;

			return SendAndWatch(channel, message, envelope);
		}

		private async Task SendAndWatch(IStageManagerChannel channel, TellUtterance message, TellEnvelope envelope)
		{
			try
			{
				await channel.SendAsync(message, pumps.Token).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				logger?.Error($"[StageTellTransport] send failed for tell '{envelope.Id}' to '{envelope.Addressee}'", ex);
				ReportFailure(envelope.Id, envelope.Addressee, "the channel refused the send");
			}
		}

		public void RegisterAckHandler(Action<AckEnvelope> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (handlerLock) { ackHandler = handler; }
		}

		public void RegisterFailureHandler(Action<TellFailure> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (handlerLock) { failureHandler = handler; }
		}

		public Task<TellFate> GetFateAsync(string envelopeId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(envelopeId)) return Task.FromResult(TellFate.InFlight);
			return Task.FromResult(fates.TryGetValue(envelopeId, out TellFate fate) ? fate : TellFate.InFlight);
		}

		private async Task Pump(IStageManagerChannel channel)
		{
			try
			{
				await foreach (StageManagerMessage message in channel.Receive(pumps.Token).ConfigureAwait(false))
				{
					switch (message)
					{
						case TellUtteranceAck ack:
							Settle(ack);
							break;

						case TellUtterance utterance:
							Hear(channel, utterance);
							break;
					}
				}
			}
			catch (OperationCanceledException)
			{
				// Disposal.
			}
			catch (Exception ex)
			{
				logger?.Error($"[StageTellTransport] receive pump for peer '{channel.RemotePerformerId}' ended", ex);
			}
		}

		private void Settle(TellUtteranceAck ack)
		{
			pending.TryRemove(ack.EnvelopeId, out _);
			fates[ack.EnvelopeId] = TellFate.Delivered;

			Action<AckEnvelope> handler;
			lock (handlerLock) { handler = ackHandler; }
			handler?.Invoke(new AckEnvelope(ack.EnvelopeId, ack.Addressee, ack.AddresseeInstanceId));
		}

		private void Hear(IStageManagerChannel channel, TellUtterance utterance)
		{
			// Acknowledge first and unconditionally: it arrived. Whether the hearer then
			// applies it is the hearer's, and stays in the hearer's log.
			_ = AcknowledgeAsync(channel, utterance);

			Action<ReceivedTell> handler;
			lock (handlerLock) { handler = receiveHandler; }
			if (handler == null)
			{
				logger?.Debug($"[StageTellTransport] no receiver registered; dropping tell '{utterance.EnvelopeId}'.");
				return;
			}

			try
			{
				handler(new ReceivedTell(
					utterance.EnvelopeId,
					utterance.MessageName,
					utterance.Addressee,
					utterance.AddresseeInstanceId,
					codec.Decode(utterance.Body),
					string.IsNullOrEmpty(utterance.Check) ? null : utterance.Check,
					string.IsNullOrEmpty(utterance.TraceParent) ? null : utterance.TraceParent,
					null));
			}
			catch (Exception ex)
			{
				logger?.Error($"[StageTellTransport] handler threw for tell '{utterance.EnvelopeId}'", ex);
			}
		}

		private async Task AcknowledgeAsync(IStageManagerChannel channel, TellUtterance utterance)
		{
			try
			{
				await channel.SendAsync(
					new TellUtteranceAck(localId, utterance.EnvelopeId, utterance.Addressee, utterance.AddresseeInstanceId),
					pumps.Token).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				// A lost acknowledgement leaves the origin pending; its own transport will
				// conclude from the channel, not from us.
				logger?.Error($"[StageTellTransport] failed to acknowledge tell '{utterance.EnvelopeId}'", ex);
			}
		}

		// The channel dropped. Every utterance it was still carrying is undelivered, and
		// this is the moment that says so -- no deadline to pick, no count to tune.
		private void OnChannelLost(IStageManagerChannel channel)
		{
			channels.TryRemove(channel.RemotePerformerId, out _);

			foreach (var entry in pending)
			{
				if (!entry.Value.Peer.Equals(channel.RemotePerformerId)) continue;
				if (!pending.TryRemove(entry.Key, out PendingUtterance lost)) continue;
				ReportFailure(entry.Key, lost.Addressee, "the channel to the peer dropped before the utterance was acknowledged");
			}
		}

		private void ReportFailure(string envelopeId, string addressee, string reason)
		{
			pending.TryRemove(envelopeId, out _);
			fates[envelopeId] = TellFate.Failed;

			Action<TellFailure> handler;
			lock (handlerLock) { handler = failureHandler; }
			handler?.Invoke(new TellFailure(envelopeId, addressee, WitnessName, reason));
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			pumps.Cancel();
			foreach (var channel in channels.Values) channel.OnDisconnected -= OnChannelLost;
			channels.Clear();
			pumps.Dispose();
		}
	}
}
