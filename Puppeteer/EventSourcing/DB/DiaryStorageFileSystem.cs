using Puppeteer.EventSourcing.DB.FileSystem;
using Puppeteer.EventSourcing.Follower;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing.DB
{
	internal class DiaryStorageFileSystem : DiaryStorage, IDisposable
	{
		private readonly string basePath;
		private readonly string journalDir;
		private readonly IAtomicFileOperation atomicOp;
		private readonly MetadataStore metadata;
		private readonly SparseIndex sparseIndex;
		private readonly JournalWriter journalWriter;
		// Phase 6 of the Action refactor: dropped the ActionStore field. The
		// lateral actions.bin file format is gone — the journal is the catalog.
		private readonly SkipStore skipStore;
		private readonly FollowerStore followerStore;
		private readonly ReactionStore reactionStore;
		private readonly EventElisionStorageFileSystem elisionStorage;
		private readonly EventMaterializationStorageFileSystem materializationStorage;
		private readonly object writeLock = new();

		// Null until this instance first writes; released with the journal.
		private ActorFolderLock writerClaim;

		// Set by Dispose, under writeLock. The FileSystem invariant is one journal, one
		// writer: once the writer is released the journal accepts no further records
		// from this instance, while every read path (each opens and closes its own
		// stream) stays valid, so introspection over an exited actor keeps working.
		private bool released;
		internal bool IsReleased => released;

		// Set by Abandon, under writeLock, together with released: the journal was let go
		// of because a write failed, not because the actor exited.
		private bool abandoned;

		// OnRecordWritten is declared on DiaryStorage (abstract base) so all
		// backends — FS / SQL / InMemory — inherit the same hook. FS produces
		// these bytes for free as part of its write path; SQL / InMemory synthesize
		// them via BinaryEventCodec only when there is a subscriber.
		// Phase 5 of the Action refactor: dropped OnNewActionDefined. Replication
		// of actions now flows through OnRecordWritten — Define entries are journal
		// records and replicate as CueEvent.

		internal long LastWrittenEntryId => metadata.LastWrittenEntryId;

		protected internal override long LastJournaledEntryId() => metadata.LastWrittenEntryId;

		protected internal override FileSystem.PayloadCompression WireCompression =>
			(FileSystem.PayloadCompression)metadata.CompressionFlag;

		protected internal override FileSystem.EncryptionMode WireEncryption =>
			(FileSystem.EncryptionMode)metadata.EncryptionFlag;

		protected internal override byte[] WireEncryptionKey => encryptionKey;

		// Test seam: exposes the JournalWriter so the Distill tests can install
		// TestHookBetweenPhase1Files. Production does not need this access.
		internal FileSystem.JournalWriter JournalWriter => journalWriter;

		// The key that reads and writes this journal's payloads, null when the journal
		// is not encrypted. Held here rather than re-parsed per record: the connection
		// string the base retains is redacted, so this is the only copy.
		private readonly byte[] encryptionKey;

		internal DiaryStorageFileSystem(IActorEventJournalClient eventJournalClient, string connectionString)
			: base(eventJournalClient, FileSystemConnectionString.Redact(connectionString))
		{
			StorageActorName.ValidateFileSystemName(Name);

			var parsedConnection = new FileSystemConnectionString(connectionString);
			this.encryptionKey = parsedConnection.EncryptionKey;
			this.basePath = Path.Combine(parsedConnection.Path, Name);
			this.journalDir = Path.Combine(basePath, "journal");
			// Phase 6 of the Action refactor: dropped the actions/ directory and the
			// actions.bin file format that backed it. Action definitions live in the
			// journal as Define records.
			string skipsDir = Path.Combine(basePath, "skips");
			string followersDir = Path.Combine(basePath, "followers");
			string indexDir = Path.Combine(basePath, "index");
			string reactionsDir = Path.Combine(basePath, "reactions");
			string elisionDir = Path.Combine(basePath, "elision");
			string materializationDir = Path.Combine(basePath, "materialization");
			string outboxDir = Path.Combine(basePath, "outbox");

			Directory.CreateDirectory(journalDir);
			Directory.CreateDirectory(skipsDir);
			Directory.CreateDirectory(followersDir);
			Directory.CreateDirectory(indexDir);
			Directory.CreateDirectory(reactionsDir);
			Directory.CreateDirectory(elisionDir);
			Directory.CreateDirectory(materializationDir);
			Directory.CreateDirectory(outboxDir);

			this.atomicOp = AtomicFileOperationFactory.Create();

			this.metadata = new MetadataStore(Path.Combine(basePath, "meta.bin"), atomicOp);
			this.sparseIndex = new SparseIndex(Path.Combine(indexDir, "index.bin"), atomicOp);
			// Phase 6 of the Action refactor: dropped the actionStore initialization.
			this.skipStore = new SkipStore(Path.Combine(skipsDir, "skips.bin"), atomicOp);
			this.followerStore = new FollowerStore(Path.Combine(followersDir, "followers.bin"), atomicOp);
			this.reactionStore = new ReactionStore(
				Path.Combine(reactionsDir, "reactions.bin"),
				Path.Combine(reactionsDir, "checkpoints.bin"),
				atomicOp);

			bool metaLoaded = metadata.Load();
			sparseIndex.Load();
			followerStore.Load();

			if (!metaLoaded)
			{
				metadata.InitializeDefaults(
					parsedConnection.MaxFileSizeBytes,
					(byte)parsedConnection.Compression,
					(byte)parsedConnection.Encryption);
				EventJournalClient.IsNew = true;
			}
			else
			{
				EventJournalClient.IsNew = false;
			}

			// The payload encoding of a journal is fixed when it is created: meta.bin is
			// the authority for one that already exists, the connection string only for a
			// new one. Settled here, before a single record is read or written, because
			// both failures below are unrecoverable by construction and the caller can
			// only be told, never healed — the same stance MetadataStore.Load takes on an
			// unreadable meta.bin, and for the same reason: the alternative is to treat a
			// journal that exists as absent.
			VerifyPayloadEncodingIsReadable(metaLoaded, parsedConnection);

			this.journalWriter = new JournalWriter(journalDir, metadata, sparseIndex, atomicOp);
			journalWriter.CopyLost = ReportJournalCopyLost;

			// index.bin is a hint, not an authority: it is persisted every
			// PERSIST_METADATA_INTERVAL writes while every record is flushed durably, so
			// the index that just loaded can lag the journal files. Initialize reconciles
			// it against them and reports whether it had to heal it; persist the corrected
			// index right away so the next open starts from a consistent hint.
			bool indexHealed;
			try
			{
				indexHealed = journalWriter.Initialize();
			}
			catch (JournalDamagedException damaged)
			{
				ReportJournalDamaged(Logger, Name, damaged);
				throw;
			}
			if (indexHealed)
				sparseIndex.Save();

			// Verify and correct potentially stale TotalEventCount and TotalNonSkippedCount.
			// meta.bin is persisted every PERSIST_METADATA_INTERVAL writes; after a crash it can
			// be up to (PERSIST_METADATA_INTERVAL - 1) units behind. ComputeRealTotalEventCount
			// reads only the 32-byte header of each sealed file plus the in-memory activeEventCount
			// — O(N_files * 32 bytes), typically < 100KB even for thousands of files.
			long realEventCount = journalWriter.ComputeRealTotalEventCount();
			if (realEventCount != metadata.TotalEventCount)
			{
				int skipCount = skipStore.LoadCount();
				metadata.TotalEventCount = realEventCount;
				metadata.TotalNonSkippedCount = Math.Max(0, realEventCount - skipCount);
				metadata.Save();
			}

			// Pending batch dir + witness coordinate cross-process writes to elision.bin
			// and skips.bin. Each MarkEventsAsElided writes a unique .batch there (commit via
			// atomic rename) and consolidation merges under an OS-level lock on the
			// witness. Design detail: PendingBatchDirectory.cs.
			string pendingSubDir = Path.Combine(elisionDir, "pending");
			string witnessPath = Path.Combine(elisionDir, "elision.witness");
			var pendingBatchDir = new PendingBatchDirectory(pendingSubDir, witnessPath);

			this.elisionStorage = new EventElisionStorageFileSystem(
				eventJournalClient,
				connectionString,
				Path.Combine(elisionDir, "elision.bin"),
				atomicOp,
				skipStore,
				pendingBatchDir);

			this.eventElisionStorage = elisionStorage;

			this.materializationStorage = new EventMaterializationStorageFileSystem(
				eventJournalClient,
				connectionString,
				Path.Combine(materializationDir, "materialization.bin"),
				atomicOp);

			this.eventMaterializationStorage = materializationStorage;

			this.materializationCheckpointStorage = new MaterializationCheckpointStorageFileSystem(
				eventJournalClient,
				connectionString,
				Path.Combine(materializationDir, "checkpoint.bin"),
				atomicOp);

			// Default durable outbox: a persistent local queue, the same local-buffer
			// strategy the diary uses for perform-command writes. Partitioned by
			// destination — one outbox-<destination>.bin per outputTarget under the
			// outbox/ directory — so rows for different outputTargets never share a
			// file. The base DiaryStorage.RecordOutboxWithCheckpoint records into it.
			this.outboxStorage = new PartitionedOutboxStorageFileSystem(outboxDir, atomicOp);
		}

		// Two distinct failures, both refusals rather than repairs.
		//
		// (1) An encrypted journal opened without its key. Every payload is ciphertext,
		//     so rehydration cannot reconstitute the actor and a write would append a
		//     record nothing can read back. There is no partial mode worth offering: an
		//     actor that cannot replay its own journal is not an actor.
		//
		// (2) A request to open an existing journal under a payload encoding other than
		//     the one it was written with. The encoding is a property of records already
		//     on disk; it cannot be changed by asking. Previously such a request was
		//     accepted and discarded in silence — InitializeDefaults only runs for a new
		//     journal — so a caller who added encryption to a live actor's configuration
		//     got neither encryption nor any indication that the setting did nothing.
		private void VerifyPayloadEncodingIsReadable(bool metaLoaded, FileSystemConnectionString parsedConnection)
		{
			var journalEncryption = (EncryptionMode)metadata.EncryptionFlag;

			if (metaLoaded)
			{
				var journalCompression = (PayloadCompression)metadata.CompressionFlag;

				if (parsedConnection.Encryption != journalEncryption)
					throw new LanguageException(
						$"Actor '{Name}' has an existing journal written with encryption '{journalEncryption}', "
						+ $"but the connection string requests '{parsedConnection.Encryption}'. The payload encoding "
						+ "is fixed when the journal is created and cannot be changed by reconfiguring; records already "
						+ "written would become unreadable. Open it with the encoding it was created with, or start a "
						+ "new actor directory.");

				if (parsedConnection.Compression != journalCompression)
					throw new LanguageException(
						$"Actor '{Name}' has an existing journal written with compression '{journalCompression}', "
						+ $"but the connection string requests '{parsedConnection.Compression}'. The payload encoding "
						+ "is fixed when the journal is created and cannot be changed by reconfiguring. Open it with the "
						+ "encoding it was created with, or start a new actor directory.");
			}

			if (journalEncryption != EncryptionMode.None && encryptionKey == null)
				throw new LanguageException(
					$"Actor '{Name}' has a journal encrypted with '{journalEncryption}', but no "
					+ $"'{FileSystemConnectionString.ENCRYPTION_KEY_SETTING}' was supplied in the connection string. "
					+ "Its records cannot be read without the key and no reconstitution is attempted. Add "
					+ $"'{FileSystemConnectionString.ENCRYPTION_KEY_SETTING}=<base64 32-byte key>' to the connection string.");
		}

		protected internal override Task<long> RehydrateFromEventAsync(long afterEntryId)
		{
			return Task.Run(() => RehydrateFromEvent(afterEntryId));
		}

		protected internal override long RehydrateFromEvent(IActorEventJournalClient client, long afterEntryId)
		{
			ArgumentNullException.ThrowIfNull(client);

			elisionStorage.ConsolidatePending();
			var skipSet = skipStore.Load();

			var reader = new JournalReader(journalDir, sparseIndex, skipSet,
				(PayloadCompression)metadata.CompressionFlag,
				(EncryptionMode)metadata.EncryptionFlag,
				encryptionKey);

			// For a full forward rehydration (afterEntryId == 0), TotalNonSkippedCount in meta.bin
			// is already verified/corrected in the constructor, so use it directly — no scan needed.
			// For partial resume, scan the relevant range.
			long totalNonSkipped = afterEntryId == 0
				? metadata.TotalNonSkippedCount
				: reader.CountNonSkippedEvents(afterEntryId);
			client.BeginJournalReplay(totalNonSkipped);

			// Phase 5 of the Action refactor: legacy actionStore.LoadAll dropped.
			// Define entries in the journal populate the cache via
			// AddKnownActionFromDefine in entry-id order — by construction Define
			// precedes any Invocation that references it. (Phase 6 cleanup deletes
			// the ActionStore class, the actions.bin file format, and
			// WriteNewActionEntry that populated it.)

			long lastEntryId = afterEntryId;
			if (client.CanContinueReplay(lastEntryId))
			{
				lastEntryId = reader.ReadAll(afterEntryId, EventDataPool, client,
					() => client.CanContinueReplay(lastEntryId));
			}

			client.EndJournalReplay(forcedToEnd: !client.CanContinueReplay(lastEntryId));

			return lastEntryId;
		}

		protected internal override void WriteScriptEntry(long entryId, string script, DateTime now)
		{
			if (script == null) throw new ArgumentNullException(nameof(script));

			byte[] record;
			lock (writeLock)
			{
				ClaimWriter();
				record = BinaryEventCodec.EncodeScriptEvent(entryId, now, script,
					(PayloadCompression)metadata.CompressionFlag,
					(EncryptionMode)metadata.EncryptionFlag,
					encryptionKey);

				journalWriter.AppendRecord(record, entryId);
				PersistMetadataPeriodically();
			}

			DateOfLastActivity = DateTime.Now;
			OnRecordWritten?.Invoke(entryId, record);
		}

		protected internal override async Task WriteScriptEntryAsync(long entryId, string script, DateTime now)
		{
			await Task.Run(() => WriteScriptEntry(entryId, script, now));
		}

		// Phase 6 of the Action refactor: dropped WriteActionEntry +
		// WriteNewActionEntry overrides (sync + async). Use WriteInvocationEntry /
		// WriteDefineEntry / WriteDefineWithFirstInvocation. The lateral
		// actionStore.AppendAction call is gone too — the journal is the catalog.

		internal void WriteRawRecord(byte[] record, long entryId)
		{
			if (record == null) throw new ArgumentNullException(nameof(record));

			lock (writeLock)
			{
				ClaimWriter();
				journalWriter.AppendRecord(record, entryId);
				PersistMetadataPeriodically();
			}

			DateOfLastActivity = DateTime.Now;

			// Parity with WriteScriptEntry / WriteDefineEntry / WriteInvocationEntry
			// (all of which invoke OnRecordWritten after the journal append). Without
			// this, a follower fed only through WriteRawRecord (Lab 3's transport path
			// and any future symmetric-consumer scenario) never sees push-mode
			// notifications and its Cued reactions sit idle. Inherited path of the
			// IsBuffered branch in Diary.cs:91 already wires the chain via
			// buffer.OnRecordWritten — the direct-FileSystem branch was missing the
			// equivalent invocation.
			OnRecordWritten?.Invoke(entryId, record);
		}

		// Phase 3 of the Action refactor (project_puppeteer_action_refactor_plan.md):
		// new write APIs for the post-cutover path. WriteDefineEntry encodes a Define
		// record (actionId + canonical DSL sentence + first-invocation args) into the
		// journal — explicitly bypassing the lateral actionStore.AppendAction call that
		// the legacy WriteNewActionEntry uses. The journal is the catalog now; the
		// lateral _ACTION-equivalent file dies in Phase 6.
		//
		// JournalReader skips Define records silently during replay (TryDecode returns
		// false on Define, see BinaryEventCodec). Phase 5 turns the skip into a real
		// dispatch once the cutover (Phase 4) flips the live caller.
		protected internal override void WriteDefineEntry(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			if (defineStatementText == null) throw new ArgumentNullException(nameof(defineStatementText));

			byte[] record;
			lock (writeLock)
			{
				ClaimWriter();
				record = FileSystem.BinaryEventCodec.EncodeDefineEvent(entryId, now, actionId, defineStatementText,
					(FileSystem.PayloadCompression)metadata.CompressionFlag,
					(FileSystem.EncryptionMode)metadata.EncryptionFlag,
					encryptionKey);

				journalWriter.AppendRecord(record, entryId);
				PersistMetadataPeriodically();
			}

			DateOfLastActivity = DateTime.Now;
			OnRecordWritten?.Invoke(entryId, record);
		}

		protected internal override async Task WriteDefineEntryAsync(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			await Task.Run(() => WriteDefineEntry(actionId, defineStatementText, entryId, now));
		}

		protected internal override void WriteInvocationEntry(int actionId, long entryId, DateTime now, string arguments)
		{
			// Same on-disk shape as WriteActionEntry — the difference is purely semantic
			// (Phase 4+ assumes the actor's catalog lives in the journal as Define entries
			// rather than in the lateral actionStore). On-disk records are indistinguishable
			// from the legacy invocation rows; the meaning shift is in the caller.
			if (arguments == null) throw new ArgumentNullException(nameof(arguments));

			byte[] record;
			lock (writeLock)
			{
				ClaimWriter();
				record = FileSystem.BinaryEventCodec.EncodeActionEvent(entryId, now, actionId, arguments,
					(FileSystem.PayloadCompression)metadata.CompressionFlag,
					(FileSystem.EncryptionMode)metadata.EncryptionFlag,
					encryptionKey);

				journalWriter.AppendRecord(record, entryId);
				PersistMetadataPeriodically();
			}

			DateOfLastActivity = DateTime.Now;
			OnRecordWritten?.Invoke(entryId, record);
		}

		protected internal override async Task WriteInvocationEntryAsync(int actionId, long entryId, DateTime now, string arguments)
		{
			await Task.Run(() => WriteInvocationEntry(actionId, entryId, now, arguments));
		}

		// Phase 4 atomic write — see DiaryStorage.cs for the contract. Both records go
		// out as one write and one flush (JournalWriter.AppendRecordPair), so a failed
		// write cannot keep the Define and lose the Invocation. Honest limit (signed
		// Q-fs-atomicity = α): a crash can still tear the second record, and recovery
		// then keeps the Define alone.
		protected internal override void WriteDefineWithFirstInvocation(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			if (defineStatementText == null) throw new ArgumentNullException(nameof(defineStatementText));
			if (arguments == null) throw new ArgumentNullException(nameof(arguments));

			byte[] defineRecord;
			byte[] invocationRecord;
			lock (writeLock)
			{
				ClaimWriter();
				defineRecord = FileSystem.BinaryEventCodec.EncodeDefineEvent(defineEntryId, now, actionId, defineStatementText,
					(FileSystem.PayloadCompression)metadata.CompressionFlag,
					(FileSystem.EncryptionMode)metadata.EncryptionFlag,
					encryptionKey);

				invocationRecord = FileSystem.BinaryEventCodec.EncodeActionEvent(invocationEntryId, now, actionId, arguments,
					(FileSystem.PayloadCompression)metadata.CompressionFlag,
					(FileSystem.EncryptionMode)metadata.EncryptionFlag,
					encryptionKey);

				journalWriter.AppendRecordPair(defineRecord, defineEntryId, invocationRecord, invocationEntryId);
				PersistMetadataPeriodically();
			}

			DateOfLastActivity = DateTime.Now;
			OnRecordWritten?.Invoke(defineEntryId, defineRecord);
			OnRecordWritten?.Invoke(invocationEntryId, invocationRecord);
		}

		protected internal override async Task WriteDefineWithFirstInvocationAsync(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			await Task.Run(() => WriteDefineWithFirstInvocation(actionId, defineStatementText, defineEntryId, invocationEntryId, now, arguments));
		}

		protected internal override long GetLastProcessedEntryId(int followerId)
		{
			return followerStore.GetLastProcessedEntryId(followerId);
		}

		protected internal override void SaveLastProcessedEntryId(int followerId, long entryId)
		{
			followerStore.SaveLastProcessedEntryId(followerId, entryId);
		}

		protected internal override long GetOrCreateReactionId(string formattedReaction)
		{
			if (formattedReaction == null) throw new ArgumentNullException(nameof(formattedReaction));
			return reactionStore.GetOrCreate(formattedReaction);
		}

		protected internal override (long detected, long confirmed) GetReactionCheckpoint(long reactionId, int seekLevel)
		{
			return reactionStore.GetCheckpoint(reactionId, seekLevel);
		}

		// Resume optimization (step 2): two global cursors per reaction. FileSystem is a
		// "local journal" backend (Job/Cue row of the matrix) -> resume by re-reading [closed,
		// high-water]; it does not use a snapshot (that is the pure-consumer row, without local journal).
		protected internal override (long highWater, long closedFrontier) GetReactionFrontier(long reactionId)
		{
			return reactionStore.GetFrontier(reactionId);
		}

		protected internal override void SaveReactionFrontier(long reactionId, long highWater, long closedFrontier)
		{
			reactionStore.SaveFrontier(reactionId, highWater, closedFrontier);
		}

		protected internal override void SaveReactionConfirmedCheckpoint(long reactionId, int seekLevel, long entryId)
		{
			reactionStore.SaveConfirmed(reactionId, seekLevel, entryId);
		}

		protected internal override long GetReactionLastProcessedEntryId(long reactionId, int pattern)
		{
			var (detected, _) = reactionStore.GetCheckpoint(reactionId, pattern);
			return detected;
		}

		protected internal override void SaveReactionLastProcessedEntryId(long reactionId, int pattern, long entryId)
		{
			reactionStore.SaveBoth(reactionId, pattern, entryId);
		}

		protected internal override bool MarkEventsAsElidedWithCheckpoint(CheckpointCommit commit)
		{
			if (commit == null) throw new ArgumentNullException(nameof(commit));

			long reactionId = commit.ReactionId;
			long[] eventIds = commit.EventIds;
			DateTime timestamp = commit.Timestamp;
			CheckpointVector newCheckpoint = commit.CheckpointVector;

			lock (writeLock)
			{
				// Verify the new checkpoint is greater than the current one (same logic as InMemory)
				bool isGreater = false;
				for (int seekLevel = 0; seekLevel < newCheckpoint.SeekCount; seekLevel++)
				{
					long newDetected = newCheckpoint.Get(seekLevel);
					var (currentDetected, _) = reactionStore.GetCheckpoint(reactionId, seekLevel);

					if (newDetected > currentDetected) { isGreater = true; break; }
					if (newDetected < currentDetected) { isGreater = false; break; }
				}

				if (!isGreater) return false;

				int newSkips = elisionStorage.GetNewSkipCount(eventIds);
				elisionStorage.MarkEventsAsElidedCore(eventIds, (int)reactionId, timestamp);

				// Save detected checkpoint for each seek level (confirmed is set later via SaveReactionConfirmedCheckpoint)
				for (int seekLevel = 0; seekLevel < newCheckpoint.SeekCount; seekLevel++)
				{
					long newDetected = newCheckpoint.Get(seekLevel);
					reactionStore.SaveDetected(reactionId, seekLevel, newDetected);
				}

				if (newSkips > 0)
				{
					metadata.TotalNonSkippedCount = Math.Max(0, metadata.TotalNonSkippedCount - newSkips);
					metadata.Save();
				}

				return true;
			}
		}

		// Journal-outbox emit uses the backend-agnostic default in the base
		// DiaryStorage (monotonic detected-cursor guard + row insert + advance of
		// BOTH cursors, over the abstract checkpoint primitives and the pluggable
		// OutboxStorage). FileSystem wires OutboxStorageFileSystem as the outbox
		// storage in its constructor, so the base default records durably here with
		// no FileSystem-specific override. See DiaryStorage.RecordOutboxWithCheckpoint.

		protected internal override MemoryStream Archive(DateTime startDate, DateTime endDate)
		{
			var ms = new MemoryStream();
			using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
			{
				var entry = archive.CreateEntry($"{Name}-{endDate:yyyyMMdd}_bak.txt");
				using (var writer = new StreamWriter(entry.Open()))
				{
					writer.WriteLine($"-- Archive of skipped events for {Name}");
					writer.WriteLine($"-- Date range: {startDate:yyyy-MM-dd} to {endDate:yyyy-MM-dd}");
					writer.WriteLine($"-- Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

					elisionStorage.ConsolidatePending();
					var skipSet = skipStore.Load();
					writer.WriteLine($"-- Skipped entry count: {skipSet.Count}");

					foreach (long id in skipSet)
					{
						writer.WriteLine($"SKIP EntryId={id}");
					}
				}
			}
			ms.Position = 0;
			return ms;
		}

		protected internal override IEnumerable<string> ListActorNames(string name)
		{
			string searchPath = Path.GetDirectoryName(basePath);
			if (searchPath == null || !Directory.Exists(searchPath))
				return Enumerable.Empty<string>();

			var result = new List<string>();
			foreach (string dir in Directory.GetDirectories(searchPath))
			{
				string journalSubDir = Path.Combine(dir, "journal");
				if (Directory.Exists(journalSubDir))
				{
					result.Add(Path.GetFileName(dir));
				}
			}
			return result;
		}

		protected internal override void Trim(DateTime trimmedDown)
		{
			elisionStorage.ConsolidatePending();
			var skipSet = skipStore.Load();
			skipStore.PurgeFullySkippedFiles(sparseIndex, skipSet, journalDir);

			// Recompute counts after files may have been deleted.
			long realEventCount = journalWriter.ComputeRealTotalEventCount();
			int skipCount = skipStore.LoadCount();
			metadata.TotalEventCount = realEventCount;
			metadata.TotalNonSkippedCount = Math.Max(0, realEventCount - skipCount);

			sparseIndex.Save();
			metadata.Save();
		}

		// Distill: see the contract in DiaryStorage.cs. Stage 3 hot-trim — the outer
		// writeLock is only taken at the end (phase 3) to synchronize cleanup of skipStore /
		// elision / metadata with MarkEventsAsElidedWithCheckpoint. Phases 1 (lock-free
		// sealed prep) and 2 (JournalWriter's internal writeLock only for the active
		// file and commits) run WITHOUT the outer lock, so producers keep calling
		// WriteScriptEntry/WriteRawRecord freely on the active file during the
		// long phase of the Distill.
		protected internal override void Distill()
		{
			// Phase 0: snapshot WITHOUT outer lock. skipSet and preserveEntryId are frozen
			// for this Distill; new elisions that arrive during phases 1/2 are not
			// processed here (the next Distill picks them up).
			elisionStorage.ConsolidatePending();
			var skipSet = skipStore.Load();
			if (skipSet.Count == 0) return;

			long preserveEntryId = metadata.LastWrittenEntryId;

			bool hasRemovableSkips = false;
			foreach (var id in skipSet)
			{
				if (id != preserveEntryId) { hasRemovableSkips = true; break; }
			}
			if (!hasRemovableSkips) return;

			Func<long, bool> shouldKeep = id => id == preserveEntryId || !skipSet.Contains(id);

			// Phases 1 + 2 inside JournalWriter.Distill (phase 1 lock-free, phase 2 under
			// JournalWriter's internal writeLock only to process the active file + commits).
			// The outer writeLock is NOT held here: WriteScriptEntry, WriteRawRecord,
			// MarkEventsAsElidedWithCheckpoint can run freely on the active file
			// during phase 1.
			ClaimWriter();
			List<long> removed = journalWriter.Distill(shouldKeep);
			if (removed.Count == 0) return;

			// Phase 3: outer lock to serialize the update of skipStore/elision/metadata
			// with MarkEventsAsElidedWithCheckpoint. Before reading skipStore we force a
			// drain of pending/*.batch into the consolidated file so the snapshot sees ALL
			// that other processes have written (otherwise their markers would stay "alive" in
			// pending/ and be reapplied post-distill referencing entries that no longer
			// exist — benign but undesirable accumulation). Re-read the current skipStore
			// (it may have new entries added during phases 1/2): we only remove
			// the ones WE physically removed; the new entries stay in
			// skipStore for the next Distill.
			lock (writeLock)
			{
				elisionStorage.ForceConsolidate();

				var currentSkipSet = skipStore.Load();
				var newSkipSet = new SortedSet<long>(currentSkipSet);
				foreach (var id in removed) newSkipSet.Remove(id);
				skipStore.Save(newSkipSet);

				elisionStorage.RemoveElidedIds(removed);

				int skipCount = skipStore.LoadCount();
				metadata.TotalNonSkippedCount = Math.Max(0, metadata.TotalEventCount - skipCount);

				sparseIndex.Save();
				metadata.Save();
			}
		}

		internal override void ChangePrimaryKey()
		{
		}

		internal static IEnumerable<string> GetActorsToLoad(string connectionString, double minimumContributionPercent)
		{
			if (connectionString == null) throw new ArgumentNullException(nameof(connectionString));

			string basePath = new FileSystemConnectionString(connectionString).Path;
			if (!Directory.Exists(basePath)) return Enumerable.Empty<string>();

			var result = new List<string>();
			foreach (string dir in Directory.GetDirectories(basePath))
			{
				string journalSubDir = Path.Combine(dir, "journal");
				if (Directory.Exists(journalSubDir))
				{
					result.Add(Path.GetFileName(dir));
				}
			}
			return result;
		}

		private int writeCountSinceLastPersist = 0;
		private const int PERSIST_METADATA_INTERVAL = 100;

		private void PersistMetadataPeriodically()
		{
			writeCountSinceLastPersist++;
			if (writeCountSinceLastPersist >= PERSIST_METADATA_INTERVAL)
			{
				metadata.Save();
				sparseIndex.Save();
				writeCountSinceLastPersist = 0;
			}
		}

		// Paper 5 / Materialize v2 — Phase 2: read raw records (without filtering skipSet).
		// Reuses ForEachRawRecord (journal iteration) + BinaryEventCodec.TryDecode
		// / TryDecodeDefine (decoding by type). Does NOT filter elided ones — Layer 1 is
		// raw by contract. The destination side decides whether to combine with (c)+(d) to
		// reconstruct Layer 2.
		protected internal override void ReadRecordsAfter(long afterEntryId, List<MaterializationRecord> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (afterEntryId < 0) throw new LanguageException($"afterEntryId {afterEntryId} must be zero or greater.");

			result.Clear();

			var compression = (PayloadCompression)metadata.CompressionFlag;
			var encryption = (EncryptionMode)metadata.EncryptionFlag;

			ForEachRawRecord(afterEntryId, (entryId, fullRecord) =>
			{
				// fullRecord = [4-byte length prefix][body]. TryDecode expects body.
				int bodyLength = fullRecord.Length - 4;
				byte[] body = new byte[bodyLength];
				Buffer.BlockCopy(fullRecord, 4, body, 0, bodyLength);

				EventRecordType peekedType = BinaryEventCodec.PeekRecordType(body);
				if (peekedType == EventRecordType.Define)
				{
					if (BinaryEventCodec.TryDecodeDefine(body, bodyLength,
						out _, out var occurredAt,
						out var actionId, out var defineText,
						compression, encryption, encryptionKey))
					{
						result.Add(new MaterializationRecord(
							entryId: entryId,
							kind: MaterializationRecordKind.Define,
							occurredAt: occurredAt,
							script: null,
							actionId: actionId,
							arguments: null,
							defineStatementText: defineText));
					}
					return;
				}

				if (BinaryEventCodec.TryDecode(body, bodyLength,
					out EventRecordType eventType, out _, out var fh,
					out var scriptOrArgs, out var actId,
					compression, encryption, encryptionKey))
				{
					if (eventType == EventRecordType.Script)
					{
						result.Add(new MaterializationRecord(
							entryId: entryId,
							kind: MaterializationRecordKind.Script,
							occurredAt: fh,
							script: scriptOrArgs,
							actionId: 0,
							arguments: null,
							defineStatementText: null));
					}
					else if (eventType == EventRecordType.Action)
					{
						result.Add(new MaterializationRecord(
							entryId: entryId,
							kind: MaterializationRecordKind.Invocation,
							occurredAt: fh,
							script: null,
							actionId: actId,
							arguments: scriptOrArgs,
							defineStatementText: null));
					}
				}
			});
		}

		protected internal override Task ReadRecordsAfterAsync(long afterEntryId, List<MaterializationRecord> result)
		{
			ReadRecordsAfter(afterEntryId, result);
			return Task.CompletedTask;
		}

		// Materialize v2 / Phase 3 — wire verb (c) DameCheckpointsHasta.
		// Delegates to the ReactionStore which already maintains registry + checkpoints
		// snapshot-atomic via its internal storeLock.
		protected internal override void ReadReactionRegistry(List<MaterializationReactionDefinition> result)
		{
			reactionStore.ListRegistry(result);
		}

		protected internal override void ReadReactionCheckpoints(List<MaterializationReactionCheckpoint> result)
		{
			reactionStore.ListCheckpoints(result);
		}

		internal void ForEachRawRecord(long afterEntryId, Action<long, byte[]> onRecord)
		{
			if (onRecord == null) throw new ArgumentNullException(nameof(onRecord));

			var allEntries = sparseIndex.GetAllEntries();
			if (allEntries.Count == 0) return;

			foreach (var indexEntry in allEntries)
			{
				// Discarding a whole file on its LastEntryId is only sound while every
				// entry covers at least the range its file really holds -- otherwise this
				// hides committed records, and silently, since the bytes are intact. Two
				// mechanisms keep that invariant: JournalWriter reconciles the periodically
				// persisted index against the journal files at open, and AppendRecord
				// extends the entry with each record it flushes.
				if (indexEntry.LastEntryId <= afterEntryId) continue;

				string filePath = Path.Combine(journalDir, $"journal_{indexEntry.FileNumber:D6}.bin");
				if (!File.Exists(filePath)) continue;

				using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
				{
					if (fs.Length < JournalWriter.HEADER_SIZE) continue;
					fs.Seek(JournalWriter.HEADER_SIZE, SeekOrigin.Begin);

					byte[] lenBuf = new byte[4];
					while (fs.Position < fs.Length)
					{
						int read = fs.Read(lenBuf, 0, 4);
						if (read < 4) break;

						int bodyLen = BitConverter.ToInt32(lenBuf, 0);
						if (bodyLen <= 0 || fs.Position + bodyLen > fs.Length) break;

						byte[] body = new byte[bodyLen];
						read = fs.Read(body, 0, bodyLen);
						if (read < bodyLen) break;

						if (!BinaryEventCodec.ValidateCrc(body, bodyLen)) break;

						long entryId = BinaryEventCodec.PeekEntryId(body);
						if (entryId <= afterEntryId) continue;

						byte[] fullRecord = new byte[4 + bodyLen];
						Buffer.BlockCopy(lenBuf, 0, fullRecord, 0, 4);
						Buffer.BlockCopy(body, 0, fullRecord, 4, bodyLen);

						onRecord(entryId, fullRecord);
					}
				}
			}
		}

		// Phase 6 of the Action refactor: dropped ForEachActionDefinition. Action
		// definitions live in the journal as Define records; replication consumes
		// them via ForEachRawRecord.

		internal void FlushAll()
		{
			lock (writeLock)
			{
				metadata.Save();
				sparseIndex.Save();
			}
		}

		// One copy of the active segment failed a write; the other one holds the records and
		// a new copy was made from it. The journal survived a hardware error, which the
		// operator still has to hear about: the disk under it is failing.
		private void ReportJournalCopyLost(string copyPath, Exception failure)
		{
			PuppeteerDiagnostics.JournalCopiesLost.Add(1, PuppeteerDiagnostics.ActorTag(Name));
			PuppeteerDiagnostics.ReportToOperator(Logger, "JOURNAL COPY LOST",
				$"Actor '{Name}': a write to '{copyPath}' failed ({failure.Message}). The other copy of the active journal segment holds " +
				"every record and a new copy was made from it, so the actor keeps serving; the disk under the journal is reporting errors.",
				failure);
		}

		internal static void ReportJournalDamaged(IPuppeteerLogger logger, string actorName, JournalDamagedException damaged)
		{
			ArgumentNullException.ThrowIfNull(logger);
			ArgumentNullException.ThrowIfNull(actorName);
			ArgumentNullException.ThrowIfNull(damaged);

			PuppeteerDiagnostics.JournalsDamaged.Add(1, PuppeteerDiagnostics.ActorTag(actorName));
			PuppeteerDiagnostics.ReportToOperator(logger, "JOURNAL DAMAGED", damaged.Message, damaged);
		}

		// Every append (and Distill, which rewrites journal files) passes here first. The
		// first one claims the folder for this process; see ActorFolderLock for why the
		// claim waits for the first write instead of the open. A refused claim is a failed
		// journal write: the actor stops serving and nothing of it reaches the folder.
		private void ClaimWriter()
		{
			lock (writeLock)
			{
				ThrowIfReleased();
				if (writerClaim == null)
					writerClaim = ActorFolderLock.Claim(basePath, Name, this);
			}
		}

		// While a Stage member runs on this storage, no other storage of the process may
		// write its folder (see ActorFolderLock.ReserveForStage).
		internal void ReserveForStage()
		{
			ActorFolderLock.ReserveForStage(basePath, this);
		}

		internal void ReleaseStageReservation()
		{
			ActorFolderLock.ReleaseStageReservation(basePath, this);
		}

		private void ThrowIfReleased()
		{
			if (abandoned)
				throw new LanguageException($"Actor '{Name}' stopped serving after a journal write failed: its journal was let go of and accepts no further records from this instance.");
			if (released)
				throw new LanguageException($"Actor '{Name}' has already exited: its journal was released at GracefulExit and accepts no further records.");
		}

		// Deterministic release of the journal: persist the metadata and the index, then
		// seal the active file and close the writer's handle. Idempotent, so an owner that
		// is torn down more than once (or by more than one path) neither fails nor writes
		// again into a folder the host may already have removed. The auxiliary stores
		// (skips, followers, reactions, elision, materialization, outbox) open and close
		// a stream per operation and hold nothing to release here.
		public void Dispose()
		{
			lock (writeLock)
			{
				if (released) return;
				released = true;

				try
				{
					FlushAll();
					journalWriter?.Dispose();
				}
				finally
				{
					writerClaim?.Dispose();
				}
			}
		}

		// The release of a journal whose write failed: the writer's handle is closed and
		// nothing is persisted on the way out (no sealed header, no metadata, no index).
		// Those lag the files exactly as after a crash, and the next open reconciles them
		// from the files. Persisting them here could also overwrite what a rebuilt actor,
		// already open on the same folder, has written since.
		protected internal override void Abandon()
		{
			lock (writeLock)
			{
				if (released) return;
				released = true;
				abandoned = true;

				try
				{
					journalWriter?.Abandon();
				}
				finally
				{
					writerClaim?.Dispose();
				}
			}
		}
	}
}
