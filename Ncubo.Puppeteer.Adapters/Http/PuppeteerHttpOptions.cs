using System;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // How much of a failed perform an HTTP answer exposes.
    public enum ErrorExposure
    {
        // Development -> Unhandled, Production -> Quiet, any other environment -> Detailed.
        FromEnvironment,

        // The answer the user sees (status and business or generic message) and a traceId.
        Quiet,

        // The same answer plus the technical detail (exception type and message, the
        // journal entry and the faulting DSL line) as ProblemDetails extensions, so QA
        // checks what the user sees and also what happened.
        Detailed,

        // Not handled at all: the exception goes on to the host's developer exception page.
        Unhandled
    }

    public sealed class PuppeteerHttpOptions
    {
        public string GenericMessage { get; set; } = "The operation could not be completed.";

        public ErrorExposure Exposure { get; set; } = ErrorExposure.FromEnvironment;

        // Detailed or Unhandled in Production is refused at startup unless this is set.
        public bool AllowExposureInProduction { get; set; }

        internal ErrorExposure ExposureIn(IHostEnvironment environment)
        {
            ArgumentNullException.ThrowIfNull(environment);

            if (Exposure != ErrorExposure.FromEnvironment) return Exposure;
            if (environment.IsDevelopment()) return ErrorExposure.Unhandled;
            if (environment.IsProduction()) return ErrorExposure.Quiet;
            return ErrorExposure.Detailed;
        }
    }

    internal sealed class PuppeteerHttpOptionsValidation : IValidateOptions<PuppeteerHttpOptions>
    {
        private readonly IHostEnvironment environment;

        public PuppeteerHttpOptionsValidation(IHostEnvironment environment)
        {
            ArgumentNullException.ThrowIfNull(environment);
            this.environment = environment;
        }

        public ValidateOptionsResult Validate(string name, PuppeteerHttpOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (string.IsNullOrWhiteSpace(options.GenericMessage))
            {
                return ValidateOptionsResult.Fail($"{nameof(PuppeteerHttpOptions.GenericMessage)} must not be empty: it is what the user reads when a perform fails.");
            }
            if (environment.IsProduction()
                && options.ExposureIn(environment) != ErrorExposure.Quiet
                && !options.AllowExposureInProduction)
            {
                return ValidateOptionsResult.Fail($"Exposure {options.Exposure} in Production would show the technical detail of a failure to its users. Use Quiet, or set {nameof(PuppeteerHttpOptions.AllowExposureInProduction)} on purpose.");
            }
            return ValidateOptionsResult.Success;
        }
    }
}
