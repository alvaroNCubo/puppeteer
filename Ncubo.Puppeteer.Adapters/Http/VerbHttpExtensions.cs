using System;
using Choreography.Theater;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Ncubo.Puppeteer.Adapters.Http
{
    // ASP.NET Core results for the assembled verbs of a Role. The verb already knows
    // its kind (query, command, check-then-command) and the face it is staged on, so
    // the endpoint only states which verb it performs:
    //
    //     public IActionResult Pending() => Courier.As<Dispatcher>().Pending.ExecuteAsResult();
    //
    //     public IActionResult Assign(string id, decimal weight)
    //         => Courier.As<Dispatcher>().Assign
    //             .WithParameters(p => { p["id", typeof(string)] = id; p["weight", typeof(decimal)] = weight; })
    //             .ExecuteAsResult();
    //
    // The body is the verb's output in the face's format, labelled with that format's
    // media type. A check that refuses the command is the Author's business answer and
    // is returned like any other output (200, the EWI in the body). An exception is
    // not caught here: it reaches the host's exception handling unwrapped (see
    // PerformExceptionHandler).
    //
    // A local perform is synchronous, so the result is a plain IActionResult: no Task
    // and no state machine per request.
    public static class VerbHttpExtensions
    {
        public static IActionResult ExecuteAsResult(this VerbInvocation invocation)
        {
            string output = invocation.Execute();
            return Content(output, invocation.MediaType);
        }

        // A verb without parameters.
        public static IActionResult ExecuteAsResult(this Verb verb)
        {
            ArgumentNullException.ThrowIfNull(verb);

            string output = verb.Execute();
            return Content(output, verb.MediaType);
        }

        // A verb that printed nothing answers 204: an empty body is not a document of
        // its media type.
        private static IActionResult Content(string output, string mediaType)
        {
            if (string.IsNullOrEmpty(output)) return new NoContentResult();
            return new ContentResult { Content = output, ContentType = mediaType, StatusCode = StatusCodes.Status200OK };
        }
    }
}
