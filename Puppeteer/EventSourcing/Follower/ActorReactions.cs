using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.DB.FileSystem;
using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Puppeteer.EventSourcing.Follower
{
	internal class ActorReactions : IActorEventJournalClient
	{
		private readonly ActorHandler actorHandler;
		private readonly Reaction reaction;

		private ReactionExecutionMode executionMode = ReactionExecutionMode.Batch;
		private volatile bool shutdownRequested = false;
		private bool hasCompletedFirstReplay = false;

		private long lastSeenEntryId = 0;
		private int sleepMs = 50;
		private const int MAX_SLEEP_MS = 1000;

		private readonly ConcurrentQueue<(long entryId, byte[] record)> pushQueue = new ConcurrentQueue<(long, byte[])>();
		private readonly ManualResetEventSlim pushSignal = new ManualResetEventSlim(false);

		// Re-entrance latch of the one-thread flow. Read and written only from that flow,
		// which by construction has a single thread.
		private bool pumping;

		internal ActorReactions(ActorHandler actorHandler, Reaction reaction)
		{
			ArgumentNullException.ThrowIfNull(actorHandler);
			ArgumentNullException.ThrowIfNull(reaction);

			this.actorHandler = actorHandler;
			this.reaction = reaction;
		}

		string IActorEventJournalClient.ActorName => actorHandler.Name;

		IPuppeteerLogger IActorEventJournalClient.Logger => actorHandler.Logger;

		bool IActorEventJournalClient.IsNew
		{
			set => (actorHandler as IActorEventJournalClient).IsNew = value;
		}

		bool IActorEventJournalClient.IsActionKnown(int actionId)
		{
			return (actorHandler as IActorEventJournalClient).IsActionKnown(actionId);
		}

		void IActorEventJournalClient.AddKnownAction(int actionId, string actionScript, string parameters)
		{
			(actorHandler as IActorEventJournalClient).AddKnownAction(actionId, actionScript, parameters);
		}

		void IActorEventJournalClient.AddKnownActionFromDefine(int actionId, string defineStatementText)
		{
			(actorHandler as IActorEventJournalClient).AddKnownActionFromDefine(actionId, defineStatementText);
		}

		long IActorEventJournalClient.GetLastProcessedEntryId(int followerId)
		{
			return 0;
		}

		void IActorEventJournalClient.BeginJournalReplay(long totalEventsToApply)
		{
			System.Diagnostics.Debug.WriteLine($"[ActorReactions] Begin replay for '{reaction.Name}' - {totalEventsToApply} events");
		}

		bool IActorEventJournalClient.CanContinueReplay(long currentEntryId)
		{
			if (shutdownRequested)
			{
				System.Diagnostics.Debug.WriteLine($"[ActorReactions] Shutdown requested, stopping replay");
				return false;
			}

			if (executionMode == ReactionExecutionMode.Batch)
			{
				return !hasCompletedFirstReplay;
			}

			// Continuous means "do not stop at the head" -- and the way it does not stop is by
			// WAITING there for the next write. That wait is the same shape as the push loop,
			// one level down: it belongs to a flow that has a thread to spend on waiting.
			//
			// The one-thread flow has none, and does not need one: its catch-up ENDS at the
			// head and the commits that follow carry the reaction, through the subscription
			// armed before this replay began. So here the head is the end, the same as a
			// batch, and Execute returns instead of parking on a signal that only another
			// thread could set. Without this the arming itself could not complete -- measured
			// on standalone WASI, where the wait is refused outright rather than merely
			// blocking the only thread there is.
			if (reaction.ReducesCueInline)
			{
				return !hasCompletedFirstReplay;
			}

			// Progress is the Reaction's own position as much as the one the storage reports:
			// the FileSystem reader asks once per record and passes the position its read
			// STARTED at, so on that value alone every record of a catch-up looked like the
			// head, paid the backoff below, and ended a pass.
			long position = Math.Max(currentEntryId, reaction.LastProcessedEntryId);
			if (position > lastSeenEntryId)
			{
				lastSeenEntryId = position;
				sleepMs = 50;
				return true;
			}
			else
			{
				// Signal-preemptible backoff. This is the catch-up poll that
				// RehydrateFromEvent drives before the steady-state RunPushLoop is
				// reached. When a Cue is freshly activated, a command journaled during
				// this window used to wait out the in-progress Thread.Sleep (50→…→1000ms
				// backoff) — that, not the push loop, is what dominated end-to-end Cue
				// latency. EnqueuePushEvent (the RecordWritten callback) and
				// RequestShutdown both Set pushSignal, so waiting on it instead lets a
				// newly journaled event (or a shutdown) wake the poll immediately; the
				// rehydrate re-read on the next turn then picks the event up.
				//
				// The signal is intentionally NOT Reset here: it is a level-triggered
				// "events may be pending" poke that RunPushLoop owns and clears at the
				// catch-up→push handoff. Leaving it set lets the rest of catch-up burst
				// through without re-sleeping once any write has arrived, and carries a
				// single harmless wake-up into RunPushLoop's first Wait. Delivery and
				// exactly-once are unaffected — both the rehydrate re-read and DrainQueue
				// gate on lastProcessedEntryId, so the wake is only a hint, never a
				// source of duplicate or skipped events. When no write is pending the
				// signal stays clear and Wait times out exactly like the old Thread.Sleep,
				// so historical batch catch-up and Job-mode polling are unchanged.
				//
				// Reaching the head is the end of a pass for whatever acts per pass.
				reaction.EndPass();
				bool signaled = pushSignal.Wait(sleepMs);
				if (signaled)
					sleepMs = 50;
				else
					sleepMs = Math.Min(sleepMs * 2, MAX_SLEEP_MS);
				return true;
			}
		}

		// The catch-up applies the same policy as the push loop (Reaction.OnEventFaulted): a
		// Cue reports the faulted entry and continues; a Job reports it and stops the pass,
		// which throws out of the storage read and out of Execute.
		void IActorEventJournalClient.ReplayEvent(EventData eventData)
		{
			try
			{
				reaction.ReplayEvent(eventData);
			}
			catch (Exception ex)
			{
				reaction.OnEventFaulted(eventData.EntryId, eventData is ActionEventData action ? action.ActionId : 0, ex);
			}
		}

		void IActorEventJournalClient.EndJournalReplay(bool forcedToEnd)
		{
			// The read ended: the end of a Job's pass, or of a Cue's catch-up.
			if (!reaction.ActorStopped) reaction.EndPass();
			hasCompletedFirstReplay = true;
			System.Diagnostics.Debug.WriteLine($"[ActorReactions] End replay for '{reaction.Name}' (forcedToEnd={forcedToEnd})");
		}

		internal void SetExecutionMode(ReactionExecutionMode mode)
		{
			this.executionMode = mode;
			this.hasCompletedFirstReplay = false;
			this.lastSeenEntryId = 0;
			this.sleepMs = 50;
			System.Diagnostics.Debug.WriteLine($"[ActorReactions] Execution mode set to: {mode}");
		}

		internal void RequestShutdown()
		{
			this.shutdownRequested = true;
			pushSignal.Set();
			System.Diagnostics.Debug.WriteLine($"[ActorReactions] Shutdown requested for '{reaction.Name}'");
		}

		internal void ResetReplayState()
		{
			this.hasCompletedFirstReplay = false;
			this.lastSeenEntryId = 0;
			this.sleepMs = 50;
		}

		internal void EnqueuePushEvent(long entryId, byte[] record)
		{
			pushQueue.Enqueue((entryId, record));
			pushSignal.Set();
		}

		// ── The one-thread flow of a Cue ───────────────────────────────────
		// Where the other flow parks RunPushLoop on pushSignal and drains from a thread of
		// its own, here the thread that just committed is the one that drains. It runs from
		// the journal's post-commit fan-out, which is ALREADY outside the actor's write
		// lock -- so the reaction's own emit is not a nested perform, and nothing can take
		// this thread away: it is the command's own frame, past the commit.
		//
		// Bounded on purpose, and the bound cannot starve the queue. A commit enqueues the
		// records IT journals and then pumps up to `budget`, so with a budget above that
		// number the queue drains monotonically. What the budget buys is that one command
		// does not pay for a long tail on its own: the tail stays queued, in order, and the
		// next commit continues it.
		//
		// Stopping early loses nothing. The reaction's position advances only by FEEDING it
		// (ReplayEvent), so an event still queued is one the reaction has not passed, and a
		// later catch-up would read it again from the journal. The queue is a shortcut over
		// the journal, never a second copy of it.
		internal void PumpInline(EventDataPool eventDataPool, int budget)
		{
			if (eventDataPool == null) throw new ArgumentNullException(nameof(eventDataPool));
			if (budget <= 0) throw new ArgumentOutOfRangeException(nameof(budget), "A pump with no budget would not return.");

			// A reaction whose action journals re-enters this very callback. Draining from
			// inside a drain would run two positions over one queue; the outer loop picks
			// up whatever the inner one enqueued.
			if (pumping) return;

			pumping = true;
			try
			{
				DrainQueue(eventDataPool, budget);
			}
			finally
			{
				pumping = false;
			}
		}

		internal void RunPushLoop(EventDataPool eventDataPool)
		{
			if (eventDataPool == null) throw new ArgumentNullException(nameof(eventDataPool));

			// A stopped actor ends the loop as a shutdown does: its Reaction serves nothing
			// more on this instance (see Reaction.ActorStopped).
			while (!shutdownRequested && !reaction.ActorStopped)
			{
				pushSignal.Wait(TimeSpan.FromMilliseconds(MAX_SLEEP_MS));
				pushSignal.Reset();
				DrainQueue(eventDataPool, int.MaxValue);
			}

			DrainQueue(eventDataPool, int.MaxValue);

			System.Diagnostics.Debug.WriteLine($"[ActorReactions] Push loop ended for '{reaction.Name}' (queue drained)");
		}

		// `budget` counts every record TAKEN from the queue, not every record fed to the
		// reaction: a record the loop skips (already past the reaction's position, or
		// undecodable) still costs the thread that is holding it, and counting only the fed
		// ones would let a queue full of skips scan without bound.
		// A drain that fed the Reaction anything is a pass: whatever acts per pass acts once
		// at its end, over everything the drain fed, so a burst is swept as one.
		private void DrainQueue(EventDataPool eventDataPool, int budget)
		{
			long before = reaction.LastProcessedEntryId;
			FeedQueue(eventDataPool, budget);
			if (reaction.LastProcessedEntryId != before && !reaction.ActorStopped) reaction.EndPass();
		}

		private void FeedQueue(EventDataPool eventDataPool, int budget)
		{
			int taken = 0;
			while (taken < budget && pushQueue.TryDequeue(out var item))
			{
				// Once the actor stops serving, nothing more is fed: a record that is not fed
				// is one the reaction has not passed, and the rebuilt actor reads it again
				// from the journal.
				if (reaction.ActorStopped) return;
				taken++;
				var (entryId, record) = item;

				if (entryId <= reaction.LastProcessedEntryId)
					continue;

				int lengthPrefixSize = 4;
				int bodyLength = record.Length - lengthPrefixSize;
				byte[] body = new byte[bodyLength];
				Buffer.BlockCopy(record, lengthPrefixSize, body, 0, bodyLength);

				bool success = BinaryEventCodec.TryDecode(body, bodyLength,
					out EventRecordType eventType, out long decodedEntryId, out DateTime occurredAt,
					out string scriptOrArguments, out int actionId);

				// A Define record decodes through its own entry point and is VOCABULARY,
				// not effect: it names the action that later invocations refer to, and it
				// dispatches no EventData. TryDecode refuses it by contract, so a push path
				// that only called TryDecode dropped it -- and then fed the invocation that
				// the dropped record was the only thing naming. The replay path has always
				// done this (see JournalReader); the push path is where it was missing.
				if (!success && eventType == EventRecordType.Define)
				{
					if (BinaryEventCodec.TryDecodeDefine(body, bodyLength,
						out _, out _,
						out int defineActionId, out string defineStatementText))
					{
						// Registering the vocabulary is idempotent, so the reaction's position
						// is deliberately NOT advanced here: a later catch-up that re-reads
						// this record re-registers the same name and changes nothing.
						(this as IActorEventJournalClient).AddKnownActionFromDefine(defineActionId, defineStatementText);
					}
					continue;
				}

				if (!success) continue;

				EventData eventData;
				if (eventType == EventRecordType.Script)
				{
					var scriptEvent = eventDataPool.RentScript();
					scriptEvent.EntryId = decodedEntryId;
					scriptEvent.OccurredAt = occurredAt;
					scriptEvent.Script = scriptOrArguments;
					eventData = scriptEvent;
				}
				else
				{
					var actionEvent = eventDataPool.RentAction();
					actionEvent.EntryId = decodedEntryId;
					actionEvent.OccurredAt = occurredAt;
					actionEvent.ActionId = actionId;
					actionEvent.Arguments = scriptOrArguments;
					eventData = actionEvent;
				}

				try
				{
					reaction.ReplayEvent(eventData);
				}
				catch (Exception ex)
				{
					// Refused by an actor that stopped serving: not a faulted entry. The
					// position stays before it and the drain ends (Reaction.OnEventFaulted).
					if (reaction.ActorStopped) return;

					// A single faulting event must not kill the push loop (that would stall
					// every later event and re-throw on restart). Report the fault, advance
					// past the entry, and keep draining (Reaction.OnEventFaulted).
					reaction.OnEventFaulted(decodedEntryId, eventType == EventRecordType.Script ? 0 : actionId, ex);
				}
			}
		}
	}
}
