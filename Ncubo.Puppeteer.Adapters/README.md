# Ncubo.Puppeteer.Adapters

Host-integration adapters for Puppeteer. Keeps host-only concerns (ASP.NET Core,
transport, persistence providers) **out** of the WASM-hostable core (`Puppeteer` /
`Choreography`) so an actor can run as a Paper 10 *criatura*. This is the cornerstone
of that split; today it ships one thing: **ASP.NET Core perform ergonomics**.

## Perform ergonomics (`Http`)

Extension methods on `ActorV2Invocation` that return `ValueTask<IActionResult>`
directly, so a controller endpoint needs no manual `Content(...)` wrap.

**Before** — the caller wraps:

```csharp
public ValueTask<IActionResult> PendingDeliveriesFor(string id)
{
    string result = Courier.Actor.Using("print deliveries[@id] 'view';")
        .WithParameters(p => { p["id", typeof(string)] = id; })
        .PerformQuery();
    return new(Content(result, "application/json"));   // noisy wrap
}
```

**After** — ValueTask-first, no wrap:

```csharp
using Ncubo.Puppeteer.Adapters.Http;

public ValueTask<IActionResult> PendingDeliveriesFor(string id)
    => Courier.Actor.Using("print deliveries[@id] 'view';")
        .WithParameters(p => { p["id", typeof(string)] = id; })
        .PerformQueryAsJson();
```

### Surface

| Method | Returns |
| --- | --- |
| `PerformQueryAsJson(int statusCode = 200)` | `ValueTask<IActionResult>` — query output as `application/json` |
| `PerformCommandAsJson(int statusCode = 200)` | `ValueTask<IActionResult>` — command output as `application/json` |
| `PerformCheckThenCommandAsJson(int statusCode = 200)` | `ValueTask<IActionResult>` — the command's output, or the check's refusal (its EWI) with the same status |
| `VerbInvocation.ExecuteAsResult()` / `Verb.ExecuteAsResult()` | `IActionResult` — an assembled verb's output in its face's media type; 204 when it printed nothing |
| `PerformQueryAsFormatted(IOutputFormatter)` / `PerformCommandAsFormatted(IOutputFormatter)` | `ValueTask<IActionResult>` — honors an explicit formatter (the facade seam) |

### Design decisions

- **ValueTask-first, no allocation.** The local V2 perform surface
  (`ActorV2Invocation.PerformQuery/PerformCommand/PerformCheckThenCommand`) is
  *synchronous*, so each helper runs it inline and wraps the result once in a
  completed `ValueTask` — the caller never wraps and no async state machine is
  allocated. (The distributed `Task<string>` plane on `StageManagerV2` is a separate
  surface, intentionally out of scope for now.)

- **`...AsJson` forces JSON; `...AsFormatted` honors the facade.** `AsJson`
  pushes the JSON formatter for the duration of the perform, so it emits JSON
  **regardless** of any ambient formatter or facade default (e.g. a TOON
  "para IA" facade). When you want a specific formatter to govern the wire and
  the content type, call `...AsFormatted(formatter)`. The content type is the
  formatter's own `IOutputFormatter.MediaType`.

- **A refused check is an answer, not a failure.** The check's output (its EWI
  plus whatever the check printed) is written by the Author for the client, so
  it travels with the same status as an accepted command. It is not an error
  for the server or for an APM, and it raises no `ExecutionFailed`.

## Failed performs (`Http`)

An exception from a perform reaches the caller unwrapped, with its own type.
The host answers it once, not with a try/catch per endpoint:

```csharp
builder.Services.AddPuppeteerHttp(o => o.GenericMessage = "We could not complete the operation.");
builder.Services.AddExceptionHandler<DomainExceptionHandler>();
builder.Services.AddPerformErrorSink<ApmSink>().InEnvironments(Environments.Production);
builder.Services.AddPerformErrorSink<ConsoleSink>().InEnvironments(Environments.Development);

var app = builder.Build();
app.UseExceptionHandler();
app.ObservePerformErrors(Courier.Actor);

public sealed class DomainExceptionHandler : PerformExceptionHandler
{
    protected override PerformResponse OnDomainError(DomainError error, Exception exception) => exception switch
    {
        StockNotAvailableException => PerformResponse.Message(422, "Stock is not available."),
        _ => PerformResponse.Generic(500)
    };
}
```

- **`PerformError`** is information about the failed call, not an exception:
  `LanguageError` (an authoring error, answered 500 by default) or `DomainError`
  (the domain threw; when the act was journaled it carries the `EntryId`,
  `OccurredAt` and `CommandErrorLine` of its Misfire). Both carry the scripts,
  the arguments and the playbill values as text.
- **`PerformResponse`** is a status plus a business message, or the generic
  message. It never takes the exception, so its text cannot reach the user by
  accident.
- **Exposure comes from the environment**, not from `#if DEBUG`: Development
  leaves the exception to the developer exception page, Production answers
  `Quiet` (message and `traceId`), any other environment answers `Detailed`
  (the same answer plus the technical detail). Exposure other than `Quiet` in
  Production fails at startup unless `AllowExposureInProduction` is set.
- **An actor that stopped serving** answers 503 and is not reported per call.
- **Sinks** run off the request, on one background reader, and only in the
  environments they were registered for.
- **Every surface reports**: the fluent invocations, the assembled verbs, and the
  Performance's script entry points (`PerformCmd`, `PerformQry`, `PerformEnact`).
  `ObservePerformErrors(ensemble)` observes every performer of an
  `EnsemblePerformance`, including the ones it creates later
  (`EnsemblePerformance.OnExecutionFailed` without a host).

## Scope

This assembly references `Puppeteer` and `Choreography` (the assembled verbs).
Moving transport (Kestrel, Simplex) and persistence (MySql, SqlServer) out of
core into this layer is later Paper 10 work.
