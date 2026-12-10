using System;

namespace Choreography.Dispatch
{
    // There is deliberately no parallelism setting. A Dispatch applies one message at
    // a time, in the order its source delivered them (see Dispatch); running several
    // handlers of the same actor at once would apply its messages in an order the
    // medium never delivered. Throughput is gained across actors -- each has its own
    // Dispatch -- and across the lanes of a medium, which the host declares.
    public sealed class DispatchOptions
    {
        public int IdempotencyWindowSize { get; set; } = 100_000;
        public TimeSpan IdempotencyTTL { get; set; } = TimeSpan.FromMinutes(15);
        public TimeSpan StuckThreshold { get; set; } = TimeSpan.FromMinutes(5);

        // Behave, on a host that HAS worker threads, as a runtime without them does
        // toward an asynchronous handler that has not completed: refuse it instead of
        // waiting for it (see HandlerCompletion). The runtime's own refusal cannot be
        // raised on a threaded host, so the tests use this to exercise it. Nothing in
        // the framework sets it. Per Dispatch instance on purpose: a process-wide
        // switch would be read by whatever else is running at the same time.
        internal bool SimulateNoWorkerThreads { get; set; }

        internal void Validate()
        {
            if (IdempotencyWindowSize < 0) throw new ArgumentOutOfRangeException(nameof(IdempotencyWindowSize), "Must be >= 0");
            if (IdempotencyTTL <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(IdempotencyTTL), "Must be positive");
            if (StuckThreshold <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(StuckThreshold), "Must be positive");
        }
    }
}
