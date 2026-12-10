using Puppeteer.EventSourcing;
using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.DB.FileSystem;
using Puppeteer.EventSourcing.Follower;
using Puppeteer.EventSourcing.Interpreter.Formatters;
using Puppeteer.EventSourcing.Playbill;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Puppeteer
{
    public sealed class StageManagerHook
    {
        private readonly ActorHandler handler;
        private readonly EventDataPool eventDataPool = new EventDataPool(64);

        public StageManagerHook(Actor actor)
        {
            ArgumentNullException.ThrowIfNull(actor);
            this.handler = actor.GetHandler();
        }

        // Wrapper so Choreography (Stage / Performance / Ensemble) can propagate
        // the logger injected by the host down to the Actor that lives under the hook.
        // The sink is per-handler (not a singleton); F6 of the logger refactor.
        public void UseLogger(IPuppeteerLogger logger)
        {
            ArgumentNullException.ThrowIfNull(logger);
            handler.UseLogger(logger);
        }

        public IPuppeteerLogger Logger => handler.Logger;

        public long CurrentEntryId => handler.CurrentEntryId;

        public DateTime DateOfLastActivity => handler.DateOfLastActivity;

        public bool IsNew => handler.ItsANewOne;

        public Reactions Reactions => handler.Reactions;

        // Transport for the cross-actor Tell primitive, exposed so a Choreography
        // host that is NOT a Performance (e.g. a StageManagerV2) can plug it into the actor
        // that lives under this hook. Without this seam a Stage could DEFINE a
        // Reaction whose Causation body issues a `tell`, but the post-commit drain
        // had no transport to dispatch through and failed at execution. Setting it
        // makes a Stage's tell reach the wire exactly as a Performance's does — the
        // capability was always the ActorHandler's; only its exposure was missing.
        // Single-assignment is enforced by the handler (re-assigning a live
        // transport would orphan in-flight tells).
        public Puppeteer.Tell.ITransport Transport
        {
            get { return handler.Transport; }
            set { handler.Transport = value; }
        }

        public Action<long, byte[]> OnRecordWritten
        {
            set { handler.OnRecordWritten = value; }
        }

        // Durable source for a replication catch-up, parallel to Playbill.ReadRecordsAfter.
        // OnRecordWritten only reports what this process writes; a Stage that rehydrated
        // still owes a joining peer everything already in the journal, so the catch-up
        // reads it from there. Wire-encoded on this side because the codec is internal to
        // this assembly, and those bytes are what a cue carries.
        public void ReadJournalRecordsAfter(long afterEntryId, List<EventSourcing.DB.JournalWireRecord> result)
        {
            ArgumentNullException.ThrowIfNull(result);
            handler.ReadWireRecordsAfter(afterEntryId, result);
        }

        // Distill of THIS member's journal: the same builder a single actor uses
        // (Actor.Distill), terminated by .Now().
        public DistillCommand Distill()
        {
            return new DistillCommand(handler);
        }

        // === Playbill (Fase 5) ===
        //
        // Optional facade — null if the Stage has no Playbill configured
        // (audit-off). When assigned, Choreography (Stage) uses it to
        // (a) subscribe to OnSchemaRegistered/OnRecordWritten and broadcast
        // PlaybillSchemaCue/PlaybillCue as Director, and (b) apply incoming
        // cues as Cast via WriteRecordRaw / RegisterSchemaRaw.
        //
        // The Playbill instance is per-Stage (each Stage in the cluster has
        // its own local backend — InMemory dict / FS subdir / SQL DB).
        // The setter only configures the reference; the Stage's subscription
        // to the callbacks happens in Stage.AttachPlaybill.
        public Playbill Playbill { get; set; }

        // Wrapper so Performance.Start(asFollower:true) can activate
        // the flag from Choreography (which has no InternalsVisibleTo of
        // Puppeteer). See ActorHandler.SuppressReactionJournaling for the
        // semantics (Stage 1: gate on ExecuteTell to not journalize on
        // followers; 1-writer invariant of the canonical journal).
        public bool SuppressReactionJournaling
        {
            get { return handler.SuppressReactionJournaling; }
            set { handler.SuppressReactionJournaling = value; }
        }

        // Passthrough so the hosting layer (Choreography, without InternalsVisibleTo
        // of Puppeteer) can fence the actor on join and lift it on handover. IsAlive
        // reads through to this gate, keeping readiness single-sourced in the core.
        public bool Fenced
        {
            get { return handler.Fenced; }
            set { handler.Fenced = value; }
        }

        // Wrapper so Choreography (without InternalsVisibleTo of Puppeteer)
        // can configure the live-role provider used by the ReactionActivation
        // gate. The P2P Stage passes () => IsDirector; the Theater Performance
        // () => !isFollower. See ActorHandler.SetActingAsDirectorProvider.
        public void SetActingAsDirectorProvider(Func<bool> provider)
        {
            handler.SetActingAsDirectorProvider(provider);
        }

        // Phase 5 of the Action refactor: dropped OnNewActionDefined +
        // WriteRawActionDefinition. Define entries are journal records and replicate
        // through OnRecordWritten → CueEvent → ApplyReplicatedEvent path like any
        // other record. The dispatch in ApplyReplicatedEvent handles Define records
        // by populating the actor's action cache directly.

        public void WriteRawRecord(byte[] record, long entryId)
        {
            handler.WriteRawRecord(record, entryId);
        }

        public void ApplyReplicatedEvent(byte[] record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));

            // The record from BinaryEventCodec.Encode* includes a 4-byte length prefix.
            // TryDecode expects the buffer starting at the type byte (after the prefix).
            int lengthPrefixSize = 4;
            int bodyLength = record.Length - lengthPrefixSize;
            byte[] body = new byte[bodyLength];
            Buffer.BlockCopy(record, lengthPrefixSize, body, 0, bodyLength);

            // Phase 5 of the Action refactor: Define records flow through the same
            // replication path as Script and Invocation records. Handle them by
            // populating the actor's vocabulary directly — Define entries do not
            // produce EventData (they mutate the actor's cache, not its state).
            //
            // A replicated record arrives encoded the way the sending store writes its
            // own records, so it is decoded the way this actor's journal decodes its
            // own — with its compression, its encryption and its key. Decoding with a
            // hardcoded "plain" setting worked only while no journal ever protected its
            // payloads: an encrypted record cannot be opened without the key, so a peer
            // could not apply what it was sent no matter how it was configured.
            var (compression, encryption, encryptionKey) = handler.JournalWireEncoding;

            EventRecordType peekedType = BinaryEventCodec.PeekRecordType(body);
            if (peekedType == EventRecordType.Define)
            {
                bool defOk = BinaryEventCodec.TryDecodeDefine(body, bodyLength,
                    out _, out _,
                    out int defineActionId, out string defineStatementText,
                    compression, encryption, encryptionKey);
                if (!defOk)
                {
                    SkipUndecodableRecord("Define");
                    return;
                }
                ((EventSourcing.DB.IActorEventJournalClient)handler).AddKnownActionFromDefine(defineActionId, defineStatementText);
                return;
            }

            bool success = BinaryEventCodec.TryDecode(body, bodyLength,
                out EventRecordType eventType, out long entryId, out DateTime occurredAt,
                out string scriptOrArguments, out int actionId,
                compression, encryption, encryptionKey);

            if (!success)
            {
                SkipUndecodableRecord(peekedType.ToString());
                return;
            }

            EventData eventData;
            if (eventType == EventRecordType.Script)
            {
                var scriptEvent = eventDataPool.RentScript();
                scriptEvent.EntryId = entryId;
                scriptEvent.OccurredAt = occurredAt;
                scriptEvent.Script = scriptOrArguments;
                eventData = scriptEvent;
            }
            else
            {
                var actionEvent = eventDataPool.RentAction();
                actionEvent.EntryId = entryId;
                actionEvent.OccurredAt = occurredAt;
                actionEvent.ActionId = actionId;
                actionEvent.Arguments = scriptOrArguments;
                eventData = actionEvent;
            }

            handler.ApplyReplicatedEvent(eventData);
        }

        // A record this replica cannot decode is already in its journal (it is written
        // before it is applied), and rehydration steps over an undecodable record with an
        // error and goes on. The replica does the same, so that one unreadable record does
        // not stop every record after it from being applied.
        private void SkipUndecodableRecord(string recordType)
        {
            if (recordType == null) throw new ArgumentNullException(nameof(recordType));

            handler.Logger.Error(
                $"Replication apply skipped a {recordType} record that could not be decoded with this actor's journal encoding.",
                new System.IO.InvalidDataException("Replicated record decode failed"));
        }

        public void InitializeStorage(DatabaseType dbType, string connectionString)
        {
            handler.EventSourcingStorage(dbType, connectionString);
        }

        // Push/pull selection (Paper 9 / OutputTarget). This is the interface
        // the hook knows to manipulate the output destination: configure the
        // sink that a Reaction's Program.Emit projection is pushed to at the
        // close of PerformEmit. PerformCmd/PerformQry stay pull (the caller
        // reads the result). Passing a null sink reverts to pull-only. The push
        // renders with pushFormat — TOON by default (compact, line-autonomous on
        // the wire); pass an explicit formatter to override. The sink is handed
        // the immutable document string, never the engine's pooled buffer. This
        // is the ephemeral channel; for guaranteed delivery use the Outbox
        // Reaction plane.
        public void SetOutputTarget(IOutputSink sink, IOutputFormatter pushFormat = null)
        {
            handler.OutputTarget = sink;
            handler.OutputTargetFormatter = sink == null ? null : (pushFormat ?? new ToonFormatter());
        }

        public string PerformCmd(string script)
        {
            return handler.PerformCmd(script, "", "");
        }

        public string PerformCmd(string script, Parameters parameters)
        {
            if (parameters == null) throw new ArgumentNullException(nameof(parameters));
            return handler.PerformCmd(script, parameters);
        }

        // Phase 4.5 Playbill refactor: ip/user are no longer auto-injected as script
        // parameters. They remain in the API signature (binary compat with existing
        // callers) but the handler already defaults Ip/User internally. Scripts that
        // need these values must declare them as user parameters and pass them in userParameters.
        public string PerformCmd(string script, DateTime now, string ip, string user)
        {
            Parameters parameters = handler.ParametersPool.Rent();
            try
            {
                return handler.PerformCmd(script, parameters, now);
            }
            finally
            {
                handler.ParametersPool.Return(parameters);
            }
        }

        public string PerformCmd(string script, Parameters userParameters, DateTime now, string ip, string user)
        {
            if (userParameters == null) throw new ArgumentNullException(nameof(userParameters));

            return handler.PerformCmd(script, userParameters, now);
        }

        public string PerformCheckThenCmd(string scriptForChk, string scriptForCmd, DateTime now, string ip, string user)
        {
            if (scriptForChk == null) throw new ArgumentNullException(nameof(scriptForChk));
            if (scriptForCmd == null) throw new ArgumentNullException(nameof(scriptForCmd));

            Parameters parameters = handler.ParametersPool.Rent();
            try
            {
                return handler.PerformCheckThenCmd(scriptForChk, scriptForCmd, parameters, now);
            }
            finally
            {
                handler.ParametersPool.Return(parameters);
            }
        }

        public string PerformCheckThenCmd(string scriptForChk, string scriptForCmd, Parameters userParameters, DateTime now, string ip, string user)
        {
            if (scriptForChk == null) throw new ArgumentNullException(nameof(scriptForChk));
            if (scriptForCmd == null) throw new ArgumentNullException(nameof(scriptForCmd));
            if (userParameters == null) throw new ArgumentNullException(nameof(userParameters));

            return handler.PerformCheckThenCmd(scriptForChk, scriptForCmd, userParameters, now);
        }

        public string PerformQry(string script, Parameters parameters)
        {
            return handler.PerformQry(script, parameters);
        }

        public bool IsAlive => handler.IsAlive;

        // The actor stopped serving because a journal write failed (fail-stop): the Stage
        // that hosts it is no longer a member of its group.
        public bool IsStopped => handler.IsStopped;

        // Test seam: the actor's journal, so a test can make its writes fail.
        internal EventSourcing.DB.Diary JournalForTesting => handler.Journal;

        // Diagnostics: true when a red-black catch-up was suspended because the joining
        // version could not re-apply a journaled Action. Lets a host distinguish "still
        // catching up" from "suspended" for readiness/alerting.
        public bool CatchUpFailed => handler.CatchUpFailed;

        // The typed reason behind CatchUpFailed (or behind a rehydration that threw):
        // which entry the replay stopped at and what contradicted the record there,
        // so the operator watching the rollout learns what stopped the release rather
        // than only that it stopped. False while nothing has been suspended.
        public bool TryGetReplaySuspension(out ReplaySuspension suspension)
        {
            return handler.TryGetReplaySuspension(out suspension);
        }

        // Failures this fenced replica observed on replay that no verdict has yet
        // accounted for. Non-zero is a replica waiting for its source's plane, not a
        // fault; it becomes one only at the handover, if the verdicts never arrive.
        public int VerdictsAwaitedCount => handler.VerdictsAwaitedCount;

        // Delivers a primary's verdict to a replica that keeps a store of its own, so
        // the plane travels with the journal it speaks about. The channel is the host's:
        // subscribe to the primary's MisfireObserved and hand each verdict here. Judged
        // against what this replica observed before it is held; a contradiction
        // suspends the replica as any other divergence would. Requires the plane on.
        public void ApplyReplicatedMisfire(Misfire misfire)
        {
            ArgumentNullException.ThrowIfNull(misfire);
            handler.ApplyReplicatedMisfire(misfire);
        }

        public string LockWhileNotSyncronized()
        {
            return handler.LockWhileNotSyncronized();
        }

        public void UnlockAndRunAlive()
        {
            handler.UnlockAndRunAlive();
        }

        public void CatchUpFromJournal(long targetEntryId)
        {
            handler.CatchUpFromJournal(targetEntryId);
        }

        public void GracefulExit()
        {
            handler.GracefulExit();
        }

        // The journal folder of a Stage member is written only through its Stage; see
        // ActorFolderLock.ReserveForStage. A no-op on a storage that is not a FileSystem
        // journal (a database has its own writer discipline).
        internal void ReserveJournalForStage()
        {
            if (handler.TryGetDiaryStorage() is Puppeteer.EventSourcing.DB.DiaryStorageFileSystem fileSystem)
            {
                fileSystem.ReserveForStage();
                reservedJournal = fileSystem;
            }
        }

        // Released through the reference kept at reservation: after GracefulExit the actor
        // no longer hands its storage out.
        internal void ReleaseJournalStageReservation()
        {
            Puppeteer.EventSourcing.DB.DiaryStorageFileSystem reserved = Interlocked.Exchange(ref reservedJournal, null);
            reserved?.ReleaseStageReservation();
        }

        private Puppeteer.EventSourcing.DB.DiaryStorageFileSystem reservedJournal;
    }
}
