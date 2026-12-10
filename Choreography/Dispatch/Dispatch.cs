using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Input;
using Choreography.Observability;
using Choreography.Transport.Brokered;
using Puppeteer;

namespace Choreography.Dispatch
{
    // One actor's consumer: it turns incoming messages into the actor's commands,
    // ONE AT A TIME, on the thread that delivered them.
    //
    // There is no queue and no worker pool. Receive applies the message before it
    // returns, and the thread that delivered it cannot deliver the next one until
    // then -- so the delivery thread IS the serial reducer, and whatever has not
    // been delivered yet stays in the medium rather than in this process's memory.
    // Three things follow from that, and they are the reason for it:
    //
    //   * ORDER. A source's messages are applied in the order the source delivered
    //     them. Dispatch never reorders. That is the order a partitioned medium
    //     promises per partition, and the one an actor's journal has to reproduce.
    //   * LIVENESS is a refusal, not a wait. A message offered to an actor that is
    //     not alive is refused, so the medium keeps it; nothing is parked in memory
    //     behind a handover, where it could not be told apart from a message the
    //     outgoing node already applied.
    //   * STOPPING leaves nothing half-taken. Once the message being applied
    //     finishes, there is nothing else in this process to finish or to lose.
    //
    // Several sources may feed one Dispatch (ConsumeFrom called more than once),
    // each delivering on its own thread. The reduction gate serialises them, so the
    // actor applies one message at a time whatever the number of media feeding it.
    // Parallelism lives ACROSS actors -- each has its own Dispatch -- and across the
    // lanes of a medium, which the host declares. It never lives inside one actor:
    // concurrent handlers of one actor would apply its messages in an order the
    // medium never delivered.
    //
    // This is also the only flow a runtime without worker threads can run at all,
    // so an actor applies its messages in the same order on every host.
    public sealed class Dispatch : IDisposable
    {
        // How much work a RUNNING handler may submit to its own Dispatch before the
        // reduction refuses more. Such work is sequenced after the handler rather than
        // run inside it (see Reduce), and refused rather than blocked once the bound
        // is reached: blocking would wait for the very thread that is running.
        internal const int ReentrantWorkBound = 16;

        private readonly ActorV2 actor;
        private readonly Dictionary<int, IDispatchHandler> handlers = new();
        private readonly IdempotencyWindow idempotencyWindow;
        private readonly CancellationTokenSource disposeCts = new();
        private readonly Func<bool> isAlive;

        // Serialises the reduction across the threads of different sources. Taken by
        // the thread that applies a message and held until the message -- and any work
        // its handler submitted -- is done. Re-entrant by construction (a Monitor), so
        // a handler that submits work to its own Dispatch does not wait for itself.
        private readonly object reductionGate = new();

        // Work submitted by a handler while it runs, applied after it. Touched only by
        // the thread holding the reduction gate.
        private readonly Queue<DispatchWorkItem> reentrantWork = new();
        private bool reducing;

        // Whether an asynchronous handler that has not completed is refused instead of
        // waited for. Blocking the delivery thread on it is legitimate on a threaded
        // host; on a runtime without worker threads that Task can only be completed by
        // the thread that would block for it. See HandlerCompletion.
        internal bool RefusesIncompleteAsyncHandlers { get; }

        private static bool HasNoWorkerThreads =>
            OperatingSystem.IsBrowser() || OperatingSystem.IsWasi();

        // Bound input sources (the MERGE). Stopped by StopConsuming, released when the
        // Dispatch is disposed.
        private readonly ConcurrentBag<IInputSubscription> sourceSubscriptions = new();

        internal TaskMonitor Monitor { get; }
        private volatile bool disposed;

        internal Dispatch(ActorV2 actor, DispatchOptions options, Func<bool> isAlive)
        {
            this.actor = actor ?? throw new ArgumentNullException(nameof(actor));
            ArgumentNullException.ThrowIfNull(options);
            this.isAlive = isAlive ?? throw new ArgumentNullException(nameof(isAlive));
            options.Validate();

            idempotencyWindow = new IdempotencyWindow(options.IdempotencyWindowSize, options.IdempotencyTTL);
            Monitor = new TaskMonitor(options.StuckThreshold);
            RefusesIncompleteAsyncHandlers = options.SimulateNoWorkerThreads || HasNoWorkerThreads;
        }

        public Dispatch On<TMessage>(Action<ActorV2, TMessage> handler)
            where TMessage : IDispatchMessage
        {
            ArgumentNullException.ThrowIfNull(handler);

            int typeId = TMessage.TypeId;
            if (handlers.ContainsKey(typeId))
                throw new InvalidOperationException($"Handler already registered for type {typeId}");

            handlers[typeId] = new SyncHandler<TMessage>(handler);
            return this;
        }

        public Dispatch On<TMessage>(Func<ActorV2, TMessage, Task> handler)
            where TMessage : IDispatchMessage
        {
            ArgumentNullException.ThrowIfNull(handler);

            int typeId = TMessage.TypeId;
            if (handlers.ContainsKey(typeId))
                throw new InvalidOperationException($"Handler already registered for type {typeId}");

            handlers[typeId] = new AsyncHandler<TMessage>(handler, RefusesIncompleteAsyncHandlers);
            return this;
        }

        public Dispatch On<TMessage>(Func<ActorV2, TMessage, CancellationToken, Task> handler)
            where TMessage : IDispatchMessage
        {
            ArgumentNullException.ThrowIfNull(handler);

            int typeId = TMessage.TypeId;
            if (handlers.ContainsKey(typeId))
                throw new InvalidOperationException($"Handler already registered for type {typeId}");

            handlers[typeId] = new AsyncCancellableHandler<TMessage>(handler, RefusesIncompleteAsyncHandlers);
            return this;
        }

        public void Receive(string messageId, string rawMessage)
        {
            Receive(messageId, rawMessage, null);
        }

        // Overload that signals completion of the handler. onCompleted is invoked with
        // true after the handler commits and false if it threw or was cancelled -- in
        // both cases BEFORE Receive returns, since the message is applied on the caller's
        // thread. An already-processed message (idempotency hit) reports true so a
        // redelivered record can be settled again.
        public void Receive(string messageId, string rawMessage, Action<bool> onCompleted)
        {
            Receive(messageId, rawMessage, onCompleted, traceContext: null);
        }

        // Overload that additionally carries the W3C trace context extracted from the
        // input medium (ephemeral observability). When non-null it re-parents the
        // handler span onto the upstream producer's trace; never journaled.
        internal void Receive(string messageId, string rawMessage, Action<bool> onCompleted, string traceContext)
        {
            Receive(messageId, rawMessage, onCompleted, traceContext, unknownTypeIsDropped: false);
        }

        // The entry a SOURCE delivers through. What it delivers is settled once this
        // returns (see IInputSource), so only the two conditions a medium must offer
        // again are allowed to throw: the actor is not alive, or this Dispatch is gone.
        // A message of a type no handler is registered for is logged and dropped
        // instead: offered again, it would fail the same way forever and hold every
        // message behind it. A host calling Receive itself is told, by an exception.
        internal void ReceiveFromSource(string messageId, string rawMessage, string traceContext)
        {
            Receive(messageId, rawMessage, onCompleted: null, traceContext, unknownTypeIsDropped: true);
        }

        private void Receive(string messageId, string rawMessage, Action<bool> onCompleted, string traceContext, bool unknownTypeIsDropped)
        {
            ArgumentNullException.ThrowIfNull(messageId);
            ArgumentNullException.ThrowIfNull(rawMessage);
            if (rawMessage.Length == 0) throw new ArgumentException("Message cannot be empty", nameof(rawMessage));
            if (disposed) throw new ObjectDisposedException(nameof(Dispatch));
            RefuseWhileNotAlive();

            if (idempotencyWindow.AlreadyProcessed(messageId))
            {
                DispatchTracer.Instance.OnIdempotencyHit(messageId);
                onCompleted?.Invoke(true);
                return;
            }

            int typeId = (int)rawMessage[0];

            if (!handlers.TryGetValue(typeId, out var handler))
            {
                var unknown = new LanguageException($"No handler registered for message type {typeId}");
                if (!unknownTypeIsDropped) throw unknown;
                DispatchTracer.Instance.OnHandlerFailed($"unknown-message-type[{typeId}]", unknown);
                return;
            }

            Reduce(new DispatchWorkItem(handler, rawMessage, messageId, null, null, null, onCompleted, traceContext));
        }

        // Consume FROM an input source through a routing — the seam that replaces
        // the hand-wired `broker.Subscribe(topic, record => dispatch.Receive(...))`
        // bridge. The source is the MEDIUM (Kafka / InProc / Loopback, behind
        // IInputSource); the routing is the receiver's mapping signal -> command.
        // Neither is hardcoded here: Dispatch sees only IInputSource + InputRouting.
        //
        // Calling ConsumeFrom more than once is the MERGE: every bound source feeds
        // the same serial reduction, so an actor animated by several media still runs
        // one deterministic command flow (idempotency and the alive refusal apply
        // uniformly, regardless of which medium a signal arrived on). Each source keeps
        // its own order; between two sources there is no order to keep, since no
        // medium ever promised one.
        //
        // Routing that returns null DROPS the signal (e.g. an ack/control record on
        // a shared topic): it is neither applied nor idempotency-recorded.
        //
        // A medium is bound only to an actor that is ALIVE. See
        // RefuseBindingWhileNotAlive.
        //
        // Returns this Dispatch for fluent chaining of several sources.
        public Dispatch ConsumeFrom(IInputSource source, InputRouting routing)
        {
            ArgumentNullException.ThrowIfNull(source);
            ArgumentNullException.ThrowIfNull(routing);
            if (disposed) throw new ObjectDisposedException(nameof(Dispatch));
            RefuseBindingWhileNotAlive(source);

            IInputSubscription subscription = source.Start(signal =>
            {
                DispatchCommand? command;
                try
                {
                    command = routing(signal);
                }
                catch (Exception ex)
                {
                    // A routing that throws must not tear down the source: log and
                    // drop this one signal, mirroring the brokers' deliver-safely
                    // contract. The signal stays unconsumed (and, on a real broker,
                    // redeliverable).
                    DispatchTracer.Instance.OnHandlerFailed($"input-routing[{source.SourceName}]", ex);
                    return;
                }

                if (command is not DispatchCommand cmd) return;   // routing dropped it
                if (cmd.MessageId == null || string.IsNullOrEmpty(cmd.RawMessage)) return;

                // Carry any W3C trace context the medium delivered in the signal headers
                // so a Kafka-fed handler continues the upstream producer's trace. Generic
                // (header lookup), not Kafka-specific; absent -> no re-parent.
                string traceContext = null;
                signal.Headers?.TryGetValue(BrokerTellWire.HeaderTraceParent, out traceContext);

                // Throws only when the medium must offer the signal again (see
                // ReceiveFromSource); everything else returns, and so settles.
                ReceiveFromSource(cmd.MessageId, cmd.RawMessage, traceContext);
            });

            sourceSubscriptions.Add(subscription);
            return this;
        }

        // Let every bound source go in the orderly way a red-black handover needs: no
        // further message is taken, the one being applied finishes, and each medium
        // confirms its position after the last message applied -- so the successor,
        // binding the same medium once the handover completes, resumes exactly there.
        //
        // Throws when a medium could not confirm that position. The handover must not
        // proceed then: the successor would resume from an older position and apply
        // again what this node already applied. Calling StopConsuming again retries the
        // confirmation; nothing is lost in the meantime, since no settled message is
        // forgotten by a medium before its position is confirmed. The Dispatch itself
        // stays usable.
        public void StopConsuming()
        {
            if (disposed) throw new ObjectDisposedException(nameof(Dispatch));

            List<Exception> failures = null;
            foreach (IInputSubscription subscription in sourceSubscriptions)
            {
                try
                {
                    subscription.Stop();
                }
                catch (Exception ex)
                {
                    (failures ??= new List<Exception>()).Add(ex);
                }
            }

            // A medium without positions only unsubscribes; this is the wait for the
            // message it may still be delivering.
            if (System.Threading.Monitor.TryEnter(reductionGate, InFlightGrace))
                System.Threading.Monitor.Exit(reductionGate);

            if (failures != null)
                throw new InvalidOperationException(
                    $"{failures.Count} input source(s) could not confirm their position. Do not complete the handover: " +
                    "the successor would resume from an older position and apply again what this node already applied. " +
                    "Call StopConsuming again to retry.",
                    new AggregateException(failures));
        }

        internal void ReceiveFromSaga(string messageId, string rawMessage,
            string sagaName, string stepName, string instanceKey)
        {
            ArgumentNullException.ThrowIfNull(messageId);
            ArgumentNullException.ThrowIfNull(rawMessage);
            if (rawMessage.Length == 0) throw new ArgumentException("Message cannot be empty", nameof(rawMessage));
            if (disposed) throw new ObjectDisposedException(nameof(Dispatch));
            RefuseWhileNotAlive();

            if (idempotencyWindow.AlreadyProcessed(messageId))
            {
                DispatchTracer.Instance.OnIdempotencyHit(messageId);
                return;
            }

            int typeId = (int)rawMessage[0];

            if (!handlers.TryGetValue(typeId, out var handler))
                throw new LanguageException($"No handler registered for message type {typeId}");

            Reduce(new DispatchWorkItem(handler, rawMessage, messageId, sagaName, stepName, instanceKey, null, null));
        }

        internal bool HasHandler(int typeId) => handlers.ContainsKey(typeId);

        internal void RegisterHandler(int typeId, IDispatchHandler handler)
        {
            if (handlers.ContainsKey(typeId))
                throw new InvalidOperationException($"Handler already registered for type {typeId}");
            handlers[typeId] = handler;
        }

        // A message is applied only by an actor that is alive -- on every host. A
        // follower must not apply anything before the handover, and there is nowhere
        // to hold the message until then: the reduction runs on the thread that
        // delivered it, and parking that thread would park the medium's delivery with
        // it. So the message is REFUSED, which leaves it with the medium to redeliver
        // (or, on a medium with no memory, with the sender that knows it can fail).
        //
        // Checked BEFORE the idempotency window on purpose: that window RECORDS the id the
        // first time it sees it, so a refusal after it would come back as "already
        // processed" and the redelivery would be swallowed.
        private void RefuseWhileNotAlive()
        {
            if (isAlive()) return;

            throw new LanguageException(
                "Dispatch cannot take work while the actor is not alive: the message is applied on the thread " +
                "that delivers it, and an actor that has not completed its handover must not apply anything. " +
                "Wait for the Performance to be alive (WaitUntilAliveAsync) before binding an input source or " +
                "calling Receive.");
        }

        // A medium is bound to an actor that is alive, and the refusal happens before
        // the source is started so that no subscription is left behind.
        //
        // Every record such a source delivered before the handover would be refused
        // (see RefuseWhileNotAlive), so binding early gains nothing and costs a refusal
        // per record. The contract it would otherwise invite is the one that cannot be
        // kept: a successor holding records behind the handover, unable to tell them
        // apart from the ones the outgoing node already applied -- the idempotency
        // window is this process's memory and starts empty, and the journal the
        // successor catches up from carries each record's effect but not its message
        // id. The handover is cold on the medium by contract: the successor catches up
        // through the journal and only then subscribes.
        //
        // That does NOT make delivery exactly-once. From the bind on, whether a record
        // the outgoing node already applied is offered again is decided by the medium
        // (a committed position under the same consumer group, a retained log replayed
        // from the start), and nothing here can tell.
        private void RefuseBindingWhileNotAlive(IInputSource source)
        {
            if (isAlive()) return;

            throw new LanguageException(
                $"Dispatch cannot bind the input source '{source.SourceName}' while the actor is not alive: " +
                "a record queued behind the handover cannot be told apart from one the outgoing node has " +
                "already applied, so it would be applied twice. Complete the handover (UnlockAndRunAlive), " +
                "or wait for it (WaitUntilAliveAsync), and bind the source afterwards.");
        }

        // The serial reduction. The thread that delivered the message applies it, holding
        // the reduction gate so that no other source's thread applies one at the same time.
        //
        // Re-entrance is the one case that is not applied at once. A handler that submits
        // work to its own Dispatch would otherwise recurse, one stack frame per message;
        // such a submission is sequenced after the running handler instead, by the loop
        // below, which keeps the stack at one frame and the execution order total. That
        // buffer is bounded and REFUSES past its bound, since blocking would wait for the
        // thread that is running.
        private void Reduce(DispatchWorkItem workItem)
        {
            lock (reductionGate)
            {
                if (reducing)
                {
                    if (reentrantWork.Count >= ReentrantWorkBound)
                        throw new LanguageException(
                            $"Dispatch cannot take more re-entrant work: {ReentrantWorkBound} messages submitted from " +
                            "inside a running handler are already waiting, and the reduction refuses rather than " +
                            "block the thread that is running them.");

                    reentrantWork.Enqueue(workItem);
                    return;
                }

                reducing = true;
                try
                {
                    ExecuteWorkItem(workItem);
                    while (reentrantWork.Count > 0) ExecuteWorkItem(reentrantWork.Dequeue());
                }
                finally
                {
                    reducing = false;
                }
            }
        }

        private void ExecuteWorkItem(DispatchWorkItem workItem)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
            var taskInfo = Monitor.Register(
                workItem.SagaName ?? "dispatch",
                workItem.StepName ?? workItem.Handler.HandlerName,
                workItem.InstanceKey,
                workItem.MessageId,
                cts);

            IFlowSpan span = DispatchTracer.Instance.StartHandlerSpan(
                workItem.MessageId,
                workItem.Handler.HandlerName,
                workItem.SagaName,
                workItem.StepName,
                workItem.InstanceKey,
                workItem.TraceContext);

            bool succeeded = false;
            try
            {
                workItem.Handler.Execute(actor, workItem.RawMessage, cts.Token);
                Monitor.Complete(taskInfo);
                span.SetOutcome(FlowOutcome.Success);
                succeeded = true;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                taskInfo.MarkCancelled();
                span.SetOutcome(FlowOutcome.Unknown);
            }
            catch (Exception ex)
            {
                Monitor.Fail(taskInfo, ex);
                span.SetOutcome(FlowOutcome.Failure);
                DispatchTracer.Instance.OnHandlerFailed(workItem.Handler.HandlerName, ex);
            }
            finally
            {
                span.Dispose();
                cts.Dispose();
                NotifyCompletion(workItem.OnCompleted, succeeded);
            }
        }

        // How long Dispose waits for the message being applied when it is called. The
        // reduction holds no queue, so that message is all there is to wait for.
        private static readonly TimeSpan InFlightGrace = TimeSpan.FromSeconds(30);

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;

            // Stop the media first, so nothing new is delivered.
            foreach (IDisposable subscription in sourceSubscriptions)
            {
                try { subscription.Dispose(); } catch { }
            }

            // Wait for the message being applied, if any. Taking the reduction gate IS
            // that wait; from inside a handler (Dispose on the delivery thread itself)
            // the gate is re-entrant and there is nothing to wait for.
            bool finished = System.Threading.Monitor.TryEnter(reductionGate, InFlightGrace);
            if (finished) System.Threading.Monitor.Exit(reductionGate);

            // Whatever is still running past the grace is asked to stop.
            disposeCts.Cancel();

            Monitor.Dispose();
            idempotencyWindow.Dispose();
            disposeCts.Dispose();
        }

        // A completion callback that throws must not poison the reduction.
        private static void NotifyCompletion(Action<bool> onCompleted, bool succeeded)
        {
            if (onCompleted == null) return;
            try
            {
                onCompleted(succeeded);
            }
            catch (Exception ex)
            {
                DispatchTracer.Instance.OnHandlerFailed("dispatch-completion", ex);
            }
        }

        private readonly struct DispatchWorkItem
        {
            internal readonly IDispatchHandler Handler;
            internal readonly string RawMessage;
            internal readonly string MessageId;
            internal readonly string SagaName;
            internal readonly string StepName;
            internal readonly string InstanceKey;
            internal readonly Action<bool> OnCompleted;
            // Ephemeral W3C trace context from the input medium; null when tracing is
            // off or the signal carried none. Used only to re-parent the handler span.
            internal readonly string TraceContext;

            internal DispatchWorkItem(IDispatchHandler handler, string rawMessage, string messageId,
                string sagaName, string stepName, string instanceKey, Action<bool> onCompleted, string traceContext)
            {
                Handler = handler;
                RawMessage = rawMessage;
                MessageId = messageId;
                SagaName = sagaName;
                StepName = stepName;
                InstanceKey = instanceKey;
                OnCompleted = onCompleted;
                TraceContext = traceContext;
            }
        }
    }

    internal interface IDispatchHandler
    {
        string HandlerName { get; }
        void Execute(ActorV2 actor, string rawMessage, CancellationToken ct);
    }

    internal sealed class SyncHandler<TMessage> : IDispatchHandler
        where TMessage : IDispatchMessage
    {
        private readonly Action<ActorV2, TMessage> handler;

        internal SyncHandler(Action<ActorV2, TMessage> handler)
        {
            this.handler = handler;
        }

        public string HandlerName => typeof(TMessage).Name;

        public void Execute(ActorV2 actor, string rawMessage, CancellationToken ct)
        {
            var msg = (TMessage)TMessage.Deserialize(rawMessage);
            handler(actor, msg);
        }
    }

    internal sealed class AsyncHandler<TMessage> : IDispatchHandler
        where TMessage : IDispatchMessage
    {
        private readonly Func<ActorV2, TMessage, Task> handler;
        private readonly bool refuseIfIncomplete;

        internal AsyncHandler(Func<ActorV2, TMessage, Task> handler, bool refuseIfIncomplete)
        {
            this.handler = handler;
            this.refuseIfIncomplete = refuseIfIncomplete;
        }

        public string HandlerName => typeof(TMessage).Name;

        public void Execute(ActorV2 actor, string rawMessage, CancellationToken ct)
        {
            var msg = (TMessage)TMessage.Deserialize(rawMessage);
            HandlerCompletion.Bring(handler(actor, msg), HandlerName, refuseIfIncomplete);
        }
    }

    internal sealed class AsyncCancellableHandler<TMessage> : IDispatchHandler
        where TMessage : IDispatchMessage
    {
        private readonly Func<ActorV2, TMessage, CancellationToken, Task> handler;
        private readonly bool refuseIfIncomplete;

        internal AsyncCancellableHandler(Func<ActorV2, TMessage, CancellationToken, Task> handler, bool refuseIfIncomplete)
        {
            this.handler = handler;
            this.refuseIfIncomplete = refuseIfIncomplete;
        }

        public string HandlerName => typeof(TMessage).Name;

        public void Execute(ActorV2 actor, string rawMessage, CancellationToken ct)
        {
            var msg = (TMessage)TMessage.Deserialize(rawMessage);
            HandlerCompletion.Bring(handler(actor, msg, ct), HandlerName, refuseIfIncomplete);
        }
    }

    // Every asynchronous handler shape -- Dispatch's and a Saga step's -- ends the same
    // way: the reduction is synchronous, so the handler's Task has to be brought to
    // completion before the message can be reported done. On a threaded host that is a
    // wait on the delivery thread. On a runtime with no worker threads a Task that has
    // not completed can only be completed by the very thread that would block for it,
    // so the wait would never end; it is named and refused instead. A Task that is
    // already complete (an async handler that never really suspended) needs no thread
    // and is let through everywhere.
    internal static class HandlerCompletion
    {
        internal static void Bring(Task running, string handlerName, bool refuseIfIncomplete)
        {
            if (running == null) throw new ArgumentNullException(nameof(running));
            if (handlerName == null) throw new ArgumentNullException(nameof(handlerName));

            if (refuseIfIncomplete && !running.IsCompleted)
                throw new LanguageException(
                    $"Handler '{handlerName}' returned a Task that has not completed, and this runtime has no " +
                    "worker threads: waiting for it would park the only thread there is, which is also the only " +
                    "thread that could complete it. Register the handler as synchronous " +
                    "(On<TMessage>(Action<ActorV2, TMessage>)), or return a Task that is already complete.");

            running.GetAwaiter().GetResult();
        }
    }
}
