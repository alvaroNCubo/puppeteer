using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Puppeteer;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // Somewhere a failed perform is reported: an APM, an e-mail, a chat channel. A sink
    // is called off the request, on a background reader, so a slow or failing sink
    // neither delays the answer nor replaces the exception the caller receives.
    public interface IPerformErrorSink
    {
        ValueTask NotifyAsync(PerformError error, Exception exception, CancellationToken cancellationToken);
    }

    // The environments a sink reports in. A sink registered without InEnvironments
    // reports in every environment; filtering at registration means a sink that was not
    // registered for an environment never runs there, so no sink can forget to check.
    public sealed class PerformErrorSinkRegistration
    {
        private string[] environmentNames = Array.Empty<string>();

        internal Type SinkType { get; }

        internal PerformErrorSinkRegistration(Type sinkType)
        {
            ArgumentNullException.ThrowIfNull(sinkType);
            SinkType = sinkType;
        }

        public PerformErrorSinkRegistration InEnvironments(params string[] environmentNames)
        {
            ArgumentNullException.ThrowIfNull(environmentNames);
            if (environmentNames.Length == 0) throw new ArgumentException("Name at least one environment.", nameof(environmentNames));
            foreach (string environmentName in environmentNames)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(environmentName, nameof(environmentNames));
            }

            this.environmentNames = environmentNames;
            return this;
        }

        internal bool ReportsIn(string environmentName)
        {
            ArgumentNullException.ThrowIfNull(environmentName);
            return environmentNames.Length == 0
                || environmentNames.Any(name => string.Equals(name, environmentName, StringComparison.OrdinalIgnoreCase));
        }
    }

    // Receives ExecutionFailed on the caller's thread and hands each failure to the
    // sinks of the current environment from one background reader.
    internal sealed class PerformErrorRelay
    {
        // Bounded so a storm of failures cannot grow memory without limit; past the bound
        // a failure is dropped from the notifications (it still reached its caller) and
        // the drop is logged.
        private const int Capacity = 1024;

        private readonly IReadOnlyList<IPerformErrorSink> sinks;
        private readonly ILogger<PerformErrorRelay> logger;
        private readonly Channel<(PerformError Error, Exception Exception)> pending;

        public PerformErrorRelay(IServiceProvider services, IEnumerable<PerformErrorSinkRegistration> registrations,
            IHostEnvironment environment, ILogger<PerformErrorRelay> logger)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(registrations);
            ArgumentNullException.ThrowIfNull(environment);
            ArgumentNullException.ThrowIfNull(logger);

            this.logger = logger;
            this.sinks = registrations
                .Where(registration => registration.ReportsIn(environment.EnvironmentName))
                .Select(registration => registration.SinkType)
                .Distinct()
                .Select(sinkType => (IPerformErrorSink)services.GetService(sinkType))
                .ToList();
            this.pending = Channel.CreateBounded<(PerformError, Exception)>(new BoundedChannelOptions(Capacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true
            });
        }

        internal void Enqueue(PerformError error, Exception exception)
        {
            ArgumentNullException.ThrowIfNull(error);
            ArgumentNullException.ThrowIfNull(exception);

            if (sinks.Count == 0) return;
            if (!pending.Writer.TryWrite((error, exception)))
            {
                logger.LogWarning("A failed perform on actor {Actor} was not notified: {Capacity} notifications are already pending.", error.ActorName, Capacity);
            }
        }

        internal async Task RunAsync(CancellationToken stoppingToken)
        {
            await foreach ((PerformError error, Exception exception) in pending.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                foreach (IPerformErrorSink sink in sinks)
                {
                    try
                    {
                        await sink.NotifyAsync(error, exception, stoppingToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception sinkFailure)
                    {
                        logger.LogError(sinkFailure, "Sink {Sink} failed to notify a failed perform on actor {Actor}.", sink.GetType().Name, error.ActorName);
                    }
                }
            }
        }
    }

    internal sealed class PerformErrorRelayService : BackgroundService
    {
        private readonly PerformErrorRelay relay;

        public PerformErrorRelayService(PerformErrorRelay relay)
        {
            ArgumentNullException.ThrowIfNull(relay);
            this.relay = relay;
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return relay.RunAsync(stoppingToken);
        }
    }
}
