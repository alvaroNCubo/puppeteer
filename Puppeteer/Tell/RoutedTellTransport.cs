using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Puppeteer.Tell
{
	// One transport to the actor, several underneath. The actor still has exactly one
	// transport -- the single-assignment rule is untouched, and no in-flight utterance
	// is ever orphaned by a swap -- while which carrier an utterance actually takes is
	// decided per addressee, which is deployment's business and not the sentence's.
	//
	// The case it answers: a hearer in this very process and a hearer on another
	// machine are both just names in the sentence. Without this they would share one
	// carrier, so reaching the near one would cost a broker round-trip for distance
	// that is not there.
	//
	// It adds no delivery semantics of its own. The acknowledgement, the verdict and
	// the fate all come from whichever transport carried the utterance, and a failure
	// still names that transport as its witness, because the inner transport is the one
	// that builds it.
	public sealed class RoutedTellTransport : ITransport, IDisposable
	{
		private readonly TellTransportTable routes;
		private readonly Dictionary<string, ITransport> carrierByEnvelopeId = new Dictionary<string, ITransport>(StringComparer.Ordinal);
		// One set per handler, because the two are registered one after the other: a
		// single "already wired" mark would let the first pass claim the carrier while
		// the second handler was still null, and the second pass would then skip it.
		private readonly HashSet<ITransport> ackWired = new HashSet<ITransport>();
		private readonly HashSet<ITransport> failureWired = new HashSet<ITransport>();
		private readonly object gate = new object();

		private Action<AckEnvelope> ackHandler;
		private Action<TellFailure> failureHandler;
		private bool disposed;

		public RoutedTellTransport(TellTransportTable routes, string witnessName = "routed")
		{
			ArgumentNullException.ThrowIfNull(routes);
			ArgumentException.ThrowIfNullOrWhiteSpace(witnessName);

			this.routes = routes;
			WitnessName = witnessName;
		}

		// Only a last resort: a failure raised by an inner transport carries THAT
		// transport's witness, because the inner one builds the report.
		public string WitnessName { get; }

		public Task SendAsync(TellEnvelope envelope, CancellationToken cancellationToken = default)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (disposed) throw new ObjectDisposedException(nameof(RoutedTellTransport));

			ITransport carrier = routes.Resolve(envelope.Addressee, envelope.AddresseeInstanceId);

			lock (gate)
			{
				Wire(carrier);
				if (!string.IsNullOrEmpty(envelope.Id)) carrierByEnvelopeId[envelope.Id] = carrier;
			}

			return carrier.SendAsync(envelope, cancellationToken);
		}

		public void RegisterAckHandler(Action<AckEnvelope> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (gate)
			{
				ackHandler = handler;
				WireAll();
			}
		}

		public void RegisterFailureHandler(Action<TellFailure> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (gate)
			{
				failureHandler = handler;
				WireAll();
			}
		}

		// The fate is the carrier's to testify, so it is asked of the one that took the
		// utterance. An envelope this transport never carried is not in flight here and
		// nothing can be said about it.
		public Task<TellFate> GetFateAsync(string envelopeId, CancellationToken cancellationToken = default)
		{
			if (string.IsNullOrWhiteSpace(envelopeId)) return Task.FromResult(TellFate.InFlight);

			ITransport carrier;
			lock (gate)
			{
				if (!carrierByEnvelopeId.TryGetValue(envelopeId, out carrier)) return Task.FromResult(TellFate.InFlight);
			}
			return carrier.GetFateAsync(envelopeId, cancellationToken);
		}

		// The actor's handlers go to every carrier, so an acknowledgement reaches the
		// actor whichever one brought it. Carriers routed after the actor registered are
		// wired when they are first resolved, which is why this is idempotent.
		private void WireAll()
		{
			foreach (ITransport carrier in routes.DistinctTransports()) Wire(carrier);
		}

		private void Wire(ITransport carrier)
		{
			if (ackHandler != null && ackWired.Add(carrier)) carrier.RegisterAckHandler(ackHandler);
			if (failureHandler != null && failureWired.Add(carrier)) carrier.RegisterFailureHandler(failureHandler);
		}

		// Disposing the router does NOT dispose the carriers: it did not build them and
		// another actor may still be using the same instance.
		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			lock (gate)
			{
				carrierByEnvelopeId.Clear();
				ackWired.Clear();
				failureWired.Clear();
			}
		}
	}
}
