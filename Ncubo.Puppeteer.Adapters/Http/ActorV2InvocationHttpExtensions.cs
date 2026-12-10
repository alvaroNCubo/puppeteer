using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Puppeteer;
using Puppeteer.EventSourcing.Interpreter.Formatters;

namespace Ncubo.Puppeteer.Adapters.Http
{
    /// <summary>
    /// ASP.NET Core ergonomics for the V2 local perform surface
    /// (<see cref="ActorV2Invocation"/>). Turns a controller endpoint into a
    /// ValueTask-first one-liner with no manual <c>Content(...)</c> wrap:
    ///
    /// <code>
    /// public ValueTask&lt;IActionResult&gt; PendingDeliveriesFor(string id)
    ///     =&gt; Courier.Actor.Using("print deliveries[@id] 'view';")
    ///         .WithParameters(p =&gt; { p["id", typeof(string)] = id; })
    ///         .PerformQueryAsJson();
    /// </code>
    ///
    /// <para>
    /// <b>Why these live outside core.</b> <see cref="IActionResult"/> and the
    /// MVC result types belong to the host, not to the WASM-hostable core
    /// (Paper 10 'criatura' split). They ship in the Ncubo.Puppeteer.Adapters
    /// assembly, which is the only place that intentionally depends on the
    /// ASP.NET Core shared framework for MVC.
    /// </para>
    ///
    /// <para>
    /// <b>ValueTask-first, allocation-light.</b> The V2 local perform surface
    /// (<see cref="ActorV2Invocation.PerformQuery"/> /
    /// <see cref="ActorV2Invocation.PerformCommand"/> /
    /// <see cref="ActorV2Invocation.PerformCheckThenCommand"/>) is
    /// <em>synchronous</em>. Each helper runs it inline and wraps the result
    /// once in a completed <see cref="ValueTask{TResult}"/> — the caller never
    /// wraps, and no state machine is allocated. (The distributed
    /// <c>Task&lt;string&gt;</c> plane on StageManagerV2 is a separate surface and is
    /// out of scope here.)
    /// </para>
    ///
    /// <para>
    /// <b>Formatter policy (JSON vs the facade).</b> The <c>...AsJson</c>
    /// helpers force the JSON formatter for the duration of the perform, so
    /// they emit JSON <em>regardless</em> of any ambient formatter or facade
    /// default (e.g. a TOON "para IA" facade). Use <c>...AsFormatted(formatter)</c>
    /// when you want a specific formatter (the facade seam) to govern the wire
    /// output and content type.
    /// </para>
    /// </summary>
    public static class ActorV2InvocationHttpExtensions
    {
        private const string JsonMediaType = "application/json";

        // A single JSON prototype is safe to push across concurrent requests:
        // the ExecutionOutput pool installs a per-Output copy via
        // CreateNew()/Reset() (see ExecutionOutput.Rent → InstallFormatter), so
        // the prototype instance is never mutated during rendering. This mirrors
        // how PerformanceV2 reuses one formatterPrototype instance for all calls.
        private static readonly IOutputFormatter JsonPrototype = new JsonFormatter();

        // ── Query ──────────────────────────────────────────────────────────

        /// <summary>
        /// Run the query and return its JSON as
        /// <c>ValueTask&lt;IActionResult&gt;</c> (a <see cref="ContentResult"/>
        /// with <c>application/json</c>). Forces JSON regardless of the facade
        /// default.
        /// </summary>
        /// <param name="invocation">The prepared V2 query invocation.</param>
        /// <param name="statusCode">Success status (default 200).</param>
        public static ValueTask<IActionResult> PerformQueryAsJson(
            this ActorV2Invocation invocation,
            int statusCode = StatusCodes.Status200OK)
        {
            string body;
            using (FormatterContext.Push(JsonPrototype))
            {
                body = invocation.PerformQuery();
            }
            return Completed(JsonContent(body, statusCode));
        }

        /// <summary>
        /// Run the query and return its output under an explicit
        /// <paramref name="formatter"/> (the facade seam — e.g. a TOON formatter
        /// for AI consumers). The content type is derived from the formatter.
        /// </summary>
        public static ValueTask<IActionResult> PerformQueryAsFormatted(
            this ActorV2Invocation invocation,
            IOutputFormatter formatter)
        {
            if (formatter == null) throw new ArgumentNullException(nameof(formatter));
            string body;
            using (FormatterContext.Push(formatter))
            {
                body = invocation.PerformQuery();
            }
            return Completed(FormattedContent(body, formatter, StatusCodes.Status200OK));
        }

        // Same query as PerformQueryAsJson, but the document never becomes a string: it is
        // copied into a pooled buffer while the read lock is held and written to the response
        // as UTF-8 after the lock is released (RentedOutputResult). Use it for large
        // documents, whose string would land on the large object heap on every call.
        public static ValueTask<IActionResult> PerformQueryAsRentedJson(
            this ActorV2Invocation invocation,
            int statusCode = StatusCodes.Status200OK)
        {
            RentedOutput document;
            using (FormatterContext.Push(JsonPrototype))
            {
                document = invocation.PerformQueryRented();
            }
            return Completed(new RentedOutputResult(document, JsonMediaType, statusCode));
        }

        // PerformQueryAsFormatted with the document held in a pooled buffer, as in
        // PerformQueryAsRentedJson.
        public static ValueTask<IActionResult> PerformQueryAsRentedFormatted(
            this ActorV2Invocation invocation,
            IOutputFormatter formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            RentedOutput document;
            using (FormatterContext.Push(formatter))
            {
                document = invocation.PerformQueryRented();
            }
            return Completed(new RentedOutputResult(document, formatter.MediaType, StatusCodes.Status200OK));
        }

        // ── Command ────────────────────────────────────────────────────────

        /// <summary>
        /// Run the command and return its JSON as
        /// <c>ValueTask&lt;IActionResult&gt;</c> (<c>application/json</c>).
        /// Forces JSON regardless of the facade default.
        /// </summary>
        public static ValueTask<IActionResult> PerformCommandAsJson(
            this ActorV2Invocation invocation,
            int statusCode = StatusCodes.Status200OK)
        {
            string body;
            using (FormatterContext.Push(JsonPrototype))
            {
                body = invocation.PerformCommand();
            }
            return Completed(JsonContent(body, statusCode));
        }

        /// <summary>
        /// Run the command and return its output under an explicit
        /// <paramref name="formatter"/> (the facade seam). Content type derived
        /// from the formatter.
        /// </summary>
        public static ValueTask<IActionResult> PerformCommandAsFormatted(
            this ActorV2Invocation invocation,
            IOutputFormatter formatter)
        {
            if (formatter == null) throw new ArgumentNullException(nameof(formatter));
            string body;
            using (FormatterContext.Push(formatter))
            {
                body = invocation.PerformCommand();
            }
            return Completed(FormattedContent(body, formatter, StatusCodes.Status200OK));
        }

        // ── Check-then-command ───────────────────────────────────────────────

        // Run the guarded command and return its JSON. A check that refuses the command
        // is a business answer the Author wrote for the caller (its EWI plus whatever the
        // check printed), not a failure of the server: it travels with the same status
        // as an accepted command, and the client reads the EWI in the body.
        public static ValueTask<IActionResult> PerformCheckThenCommandAsJson(
            this ActorV2Invocation invocation,
            int statusCode = StatusCodes.Status200OK)
        {
            string body;
            using (FormatterContext.Push(JsonPrototype))
            {
                body = invocation.PerformCheckThenCommand();
            }
            return Completed(JsonContent(body, statusCode));
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        private static ValueTask<IActionResult> Completed(IActionResult result)
            => new ValueTask<IActionResult>(result);

        private static ContentResult JsonContent(string body, int statusCode)
            => new ContentResult { Content = body, ContentType = JsonMediaType, StatusCode = statusCode };

        private static ContentResult FormattedContent(string body, IOutputFormatter formatter, int statusCode)
            => new ContentResult { Content = body, ContentType = formatter.MediaType, StatusCode = statusCode };
    }
}
