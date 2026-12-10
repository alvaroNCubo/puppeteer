using System;
using Choreography.Ensemble;
using Choreography.Theater;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Puppeteer;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // Host wiring for perform failures:
    //
    //     builder.Services.AddPuppeteerHttp(o => o.GenericMessage = "We could not complete the operation.");
    //     builder.Services.AddExceptionHandler<DomainExceptionHandler>();
    //     builder.Services.AddPerformErrorSink<ApmSink>().InEnvironments(Environments.Production);
    //     builder.Services.AddPerformErrorSink<ConsoleSink>().InEnvironments(Environments.Development, "QA");
    //
    //     var app = builder.Build();
    //     app.UseExceptionHandler();
    //     app.ObservePerformErrors(Courier.Actor);      // a Performance, or an EnsemblePerformance
    //
    // How much a failed perform exposes comes from the environment, not from the build
    // configuration: the same Release binary is quiet in Production and detailed in QA.
    public static class PuppeteerHttpServiceCollectionExtensions
    {
        public static IServiceCollection AddPuppeteerHttp(this IServiceCollection services)
        {
            return services.AddPuppeteerHttp(_ => { });
        }

        public static IServiceCollection AddPuppeteerHttp(this IServiceCollection services, Action<PuppeteerHttpOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.AddProblemDetails();
            services.AddOptions<PuppeteerHttpOptions>().Configure(configure).ValidateOnStart();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<PuppeteerHttpOptions>, PuppeteerHttpOptionsValidation>());
            return services;
        }

        public static PerformErrorSinkRegistration AddPerformErrorSink<TSink>(this IServiceCollection services)
            where TSink : class, IPerformErrorSink
        {
            ArgumentNullException.ThrowIfNull(services);

            services.TryAddSingleton<TSink>();
            services.TryAddSingleton<PerformErrorRelay>();
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PerformErrorRelayService>());

            PerformErrorSinkRegistration registration = new PerformErrorSinkRegistration(typeof(TSink));
            services.AddSingleton(registration);
            return registration;
        }

        // Reports every failed perform of these actors to the registered sinks. An actor
        // that is not observed reports to none, however many sinks are registered.
        public static IHost ObservePerformErrors(this IHost host, params PerformanceV2[] performances)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(performances);

            PerformErrorRelay relay = RelayOf(host);
            foreach (PerformanceV2 performance in performances)
            {
                ArgumentNullException.ThrowIfNull(performance, nameof(performances));
                performance.Actor.ExecutionFailed += relay.Enqueue;
            }
            return host;
        }

        // Every performer of the ensemble, the ones that exist and the ones it creates later.
        public static IHost ObservePerformErrors<T>(this IHost host, EnsemblePerformance<T> ensemble)
            where T : Performance
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(ensemble);

            ensemble.OnExecutionFailed(RelayOf(host).Enqueue);
            return host;
        }

        public static IHost ObservePerformErrors(this IHost host, params ActorV2[] actors)
        {
            ArgumentNullException.ThrowIfNull(host);
            ArgumentNullException.ThrowIfNull(actors);

            PerformErrorRelay relay = RelayOf(host);
            foreach (ActorV2 actor in actors)
            {
                ArgumentNullException.ThrowIfNull(actor, nameof(actors));
                actor.ExecutionFailed += relay.Enqueue;
            }
            return host;
        }

        private static PerformErrorRelay RelayOf(IHost host)
        {
            PerformErrorRelay relay = host.Services.GetService<PerformErrorRelay>();
            if (relay == null) throw new LanguageException($"No {nameof(IPerformErrorSink)} is registered. Register one with services.AddPerformErrorSink<TSink>() before observing actors.");
            return relay;
        }
    }
}
