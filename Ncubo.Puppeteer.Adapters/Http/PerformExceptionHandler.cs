using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Puppeteer;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // Turns a failed perform into the HTTP answer, once for the whole host instead of a
    // try/catch per endpoint. The Author derives from it, answers its own domain
    // exceptions and registers it with the host:
    //
    //     public sealed class DomainExceptionHandler : PerformExceptionHandler
    //     {
    //         protected override PerformResponse OnDomainError(DomainError error, Exception exception) => exception switch
    //         {
    //             StockNotAvailableException => PerformResponse.Message(422, "Stock is not available."),
    //             _ => PerformResponse.Generic(500)
    //         };
    //     }
    //
    //     builder.Services.AddPuppeteerHttp();
    //     builder.Services.AddExceptionHandler<DomainExceptionHandler>();
    //     app.UseExceptionHandler();
    //
    // A domain exception the Author expects to answer with a business message is a
    // guard that belongs in the check, where it becomes an EWI the client reads in a
    // 200. OnDomainError is for the domain failures nobody anticipated.
    //
    // Fixed answers the Author does not override: an actor that stopped serving answers
    // 503 (the host recovers it, the request may be retried later), and an exception
    // that did not come from a perform is left to the next handler.
    public abstract class PerformExceptionHandler : IExceptionHandler
    {
        protected abstract PerformResponse OnDomainError(DomainError error, Exception exception);

        // The script is the server's own constant, so an authoring error is never the
        // requester's fault.
        protected virtual PerformResponse OnLanguageError(LanguageError error, LanguageException exception)
        {
            return PerformResponse.Generic(StatusCodes.Status500InternalServerError);
        }

        public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            ArgumentNullException.ThrowIfNull(exception);

            if (httpContext.Response.HasStarted) return false;

            IServiceProvider services = httpContext.RequestServices;
            PuppeteerHttpOptions options = services.GetRequiredService<IOptions<PuppeteerHttpOptions>>().Value;
            ErrorExposure exposure = options.ExposureIn(services.GetRequiredService<IHostEnvironment>());
            if (exposure == ErrorExposure.Unhandled) return false;

            PerformError error = null;
            PerformResponse response;
            if (exception is ActorStoppedException)
            {
                response = PerformResponse.Generic(StatusCodes.Status503ServiceUnavailable);
            }
            else if (PerformError.TryFind(exception, out error))
            {
                response = error is LanguageError languageError
                    ? OnLanguageError(languageError, (LanguageException)exception)
                    : OnDomainError((DomainError)error, exception);
                if (response == null) throw new LanguageException($"{GetType().Name} answered no {nameof(PerformResponse)} for {exception.GetType().Name}.");
            }
            else
            {
                return false;
            }

            ProblemDetails details = new ProblemDetails
            {
                Status = response.StatusCode,
                Title = response.BusinessMessage.Length > 0 ? response.BusinessMessage : options.GenericMessage
            };
            details.Extensions["traceId"] = Activity.Current?.Id ?? httpContext.TraceIdentifier;
            if (exposure == ErrorExposure.Detailed) AddTechnicalDetail(details, error, exception);

            httpContext.Response.StatusCode = response.StatusCode;
            IProblemDetailsService problems = services.GetService<IProblemDetailsService>();
            if (problems != null && await problems.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = details,
                Exception = exception
            }).ConfigureAwait(false))
            {
                return true;
            }
            await httpContext.Response.WriteAsJsonAsync(details, cancellationToken).ConfigureAwait(false);
            return true;
        }

        private static void AddTechnicalDetail(ProblemDetails details, PerformError error, Exception exception)
        {
            details.Extensions["exception"] = exception.GetType().FullName;
            details.Extensions["message"] = exception.Message;
            if (error == null) return;

            details.Extensions["error"] = error.GetType().Name;
            if (error.ActorName.Length > 0) details.Extensions["actor"] = error.ActorName;
            if (error is DomainError domain && domain.Journaled)
            {
                details.Extensions["entryId"] = domain.EntryId;
                details.Extensions["occurredAt"] = domain.OccurredAt;
                details.Extensions["commandErrorLine"] = domain.CommandErrorLine;
            }
        }
    }
}
