using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Choreography.Dispatch;
using Choreography.Observability;
using Puppeteer;

namespace Choreography.Saga
{
    public sealed class SagaDefinition
    {
        internal string Name { get; }
        internal List<SagaStep> Steps { get; } = new();
        internal Dispatch.Dispatch Dispatch { get; }
        internal SagaStepJournal StepJournal { get; }

        internal SagaDefinition(string name, Dispatch.Dispatch dispatch, SagaStepJournal stepJournal)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Dispatch = dispatch ?? throw new ArgumentNullException(nameof(dispatch));
            StepJournal = stepJournal ?? throw new ArgumentNullException(nameof(stepJournal));
        }

        public SagaEventBuilder<TMessage> On<TMessage>(Func<TMessage, string> instanceKeySelector)
            where TMessage : IDispatchMessage
        {
            ArgumentNullException.ThrowIfNull(instanceKeySelector);
            return new SagaEventBuilder<TMessage>(this, instanceKeySelector);
        }
    }

    public sealed class SagaEventBuilder<TMessage> where TMessage : IDispatchMessage
    {
        private readonly SagaDefinition saga;
        private readonly Func<TMessage, string> instanceKeySelector;

        internal SagaEventBuilder(SagaDefinition saga, Func<TMessage, string> instanceKeySelector)
        {
            this.saga = saga;
            this.instanceKeySelector = instanceKeySelector;
        }

        public SagaDefinition Task(string stepName, Action<ActorV2, TMessage> handler)
        {
            ArgumentNullException.ThrowIfNullOrWhiteSpace(stepName);
            ArgumentNullException.ThrowIfNull(handler);

            return Register(stepName, (actor, msg, ct) => handler(actor, msg));
        }

        public SagaDefinition Task(string stepName, Func<ActorV2, TMessage, Task> handler)
        {
            ArgumentNullException.ThrowIfNullOrWhiteSpace(stepName);
            ArgumentNullException.ThrowIfNull(handler);

            bool refuseIfIncomplete = saga.Dispatch.RefusesIncompleteAsyncHandlers;
            return Register(stepName, (actor, msg, ct) =>
                HandlerCompletion.Bring(handler(actor, msg), $"{saga.Name}.{stepName}", refuseIfIncomplete));
        }

        public SagaDefinition Task(string stepName, Func<ActorV2, TMessage, CancellationToken, Task> handler)
        {
            ArgumentNullException.ThrowIfNullOrWhiteSpace(stepName);
            ArgumentNullException.ThrowIfNull(handler);

            bool refuseIfIncomplete = saga.Dispatch.RefusesIncompleteAsyncHandlers;
            return Register(stepName, (actor, msg, ct) =>
                HandlerCompletion.Bring(handler(actor, msg, ct), $"{saga.Name}.{stepName}", refuseIfIncomplete));
        }

        private SagaDefinition Register(string stepName, Action<ActorV2, TMessage, CancellationToken> body)
        {
            saga.Steps.Add(new SagaStep(stepName, TMessage.TypeId));
            saga.Dispatch.RegisterHandler(TMessage.TypeId, new SagaStepHandler<TMessage>(saga, stepName, instanceKeySelector, body));
            return saga;
        }
    }

    internal sealed class SagaStep
    {
        internal string Name { get; }
        internal int TypeId { get; }

        internal SagaStep(string name, int typeId)
        {
            Name = name;
            TypeId = typeId;
        }
    }

    // One step of a saga, run as a Dispatch handler. Steps of the same instance never
    // overlap, and no lock is needed to make that true: the Dispatch applies one message
    // at a time, so a step runs to completion -- journaled as completed or failed --
    // before the next message is even taken. The step journal is therefore consulted
    // once, before the body, and marked once, after it.
    //
    // Every body shape (sync, async, async with cancellation) arrives here as one
    // synchronous delegate. An asynchronous body is brought to completion through
    // HandlerCompletion, so a saga step obeys the same rule as any other asynchronous
    // handler on a runtime without worker threads.
    internal sealed class SagaStepHandler<TMessage> : IDispatchHandler
        where TMessage : IDispatchMessage
    {
        private readonly SagaDefinition saga;
        private readonly string stepName;
        private readonly Func<TMessage, string> instanceKeySelector;
        private readonly Action<ActorV2, TMessage, CancellationToken> body;

        internal SagaStepHandler(SagaDefinition saga, string stepName,
            Func<TMessage, string> instanceKeySelector, Action<ActorV2, TMessage, CancellationToken> body)
        {
            this.saga = saga;
            this.stepName = stepName;
            this.instanceKeySelector = instanceKeySelector;
            this.body = body;
        }

        public string HandlerName => $"{saga.Name}.{stepName}";

        public void Execute(ActorV2 actor, string rawMessage, CancellationToken ct)
        {
            var msg = (TMessage)TMessage.Deserialize(rawMessage);
            var instanceKey = instanceKeySelector(msg);

            if (saga.StepJournal.StepAlreadyCompleted(saga.Name, instanceKey, stepName))
            {
                SagaTracer.Instance.OnStepSkippedByIdempotency(saga.Name, stepName, instanceKey);
                return;
            }

            using var span = SagaTracer.Instance.StartStepSpan(saga.Name, stepName, instanceKey);
            try
            {
                body(actor, msg, ct);
                saga.StepJournal.MarkStepCompleted(saga.Name, instanceKey, stepName);
                span.SetOutcome(FlowOutcome.Success);
            }
            catch (Exception ex)
            {
                span.SetOutcome(FlowOutcome.Failure);
                SagaTracer.Instance.OnStepFailed(saga.Name, stepName, instanceKey, ex);
                throw;
            }
        }
    }
}
