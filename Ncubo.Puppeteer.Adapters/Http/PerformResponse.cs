using System;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // What a PerformExceptionHandler answers for a failed perform: a status code and,
    // optionally, a business message written for the end user. It never takes the
    // exception, so the natural path cannot put an exception's text in front of the
    // user; the technical detail is added only by the exposure level (see ErrorExposure).
    public sealed class PerformResponse
    {
        public int StatusCode { get; }

        // Empty for a generic answer: the handler then uses PuppeteerHttpOptions.GenericMessage.
        public string BusinessMessage { get; }

        private PerformResponse(int statusCode, string businessMessage)
        {
            if (statusCode < 400 || statusCode > 599) throw new ArgumentOutOfRangeException(nameof(statusCode), statusCode, "A failed perform answers with a 4xx or 5xx status.");
            ArgumentNullException.ThrowIfNull(businessMessage);

            StatusCode = statusCode;
            BusinessMessage = businessMessage;
        }

        public static PerformResponse Message(int statusCode, string businessMessage)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(businessMessage);
            return new PerformResponse(statusCode, businessMessage);
        }

        public static PerformResponse Generic(int statusCode)
        {
            return new PerformResponse(statusCode, string.Empty);
        }
    }
}
