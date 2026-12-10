using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer.EventSourcing.DB.FileSystem;

namespace Puppeteer.EventSourcing.DB
{
	internal class Diary : IDisposable
	{

		private readonly DiaryStorage diaryStorage;
		internal DiaryStorage Storage => diaryStorage;
		private readonly IActorEventJournalClient journalClient;
		private bool disposed;
		private bool abandoned;
		// Pre-2026-05-19: the script of a PerformCmd that failed at runtime was
		// journaled with a "//EXECUTION ERROR WAS DETECTED ON THIS COMMAND" prefix
		// so that later rehydration could identify it. Removed: the script
		// is persisted intact and the failure information travels through IPuppeteerLogger.
		// The journal is a faithful record of attempted commands, not a channel
		// for error metadata.
		private readonly DatabaseType dbType;

		// Buffering: local WAL + asynchronous replication to the remote storage.
		private DiaryStorageFileSystem localBuffer;
		private ReplicationAgent replicationAgent;
		private ReplicationProgress replicationProgress;
		private ManualResetEventSlim diskFullGate;
		private Timer diskSpaceMonitor;
		private readonly string localBufferPath;
		private bool IsBuffered => localBuffer != null;
		internal bool HasLocalBuffer => IsBuffered;

		// Record-written fan-out. Subscribers live in a FLAT immutable array published
		// with CAS (registration is lock-free and invocation is a plain loop — no
		// nested-closure chain, so the call depth stays constant no matter how many
		// observers a host adds). Notifications are ENQUEUED at write time and the
		// queue is drained OUTSIDE the writer's exclusive section: a journal record
		// that is already durable does not need the lock that protected writing it,
		// so subscriber work (projection push signals, replication hooks) must not be
		// charged to the actor's single-writer critical path. The deferral gate is
		// installed by the journal's owner and answers "is the calling thread still
		// inside its exclusive write section?"; when it says no (or nobody installed
		// one) the dispatch drains inline, which preserves the historical synchronous
		// delivery on the writer's own thread.
		private static readonly Action<long, byte[]>[] NO_RECORD_SUBSCRIBERS = new Action<long, byte[]>[0];
		private Action<long, byte[]>[] recordWrittenSubscribers = NO_RECORD_SUBSCRIBERS;
		private readonly ConcurrentQueue<(long entryId, byte[] record)> pendingRecordNotifications = new ConcurrentQueue<(long entryId, byte[] record)>();
		private int recordNotificationDrainInProgress;
		internal Func<bool> RecordNotificationDeferralGate { get; set; } = () => false;

		// paper05-lab5: harness-facing observers — make the buffered-vs-direct
		// distinction visible so the lab can characterize partition/catch-up.
		internal bool IsBufferedExternal => IsBuffered;
		internal long LastReplicatedEntryId => replicationAgent is ReplicationAgent agent ? agent.LastReplicatedEntryId : -1L;
		internal int PendingReplicationCount => replicationAgent is ReplicationAgent agent ? agent.PendingCount : 0;
		internal long LocalBufferLastWrittenEntryId => localBuffer is DiaryStorageFileSystem buffer ? buffer.LastWrittenEntryId : -1L;
		internal long ReplicationFailureCount => replicationAgent is ReplicationAgent agent ? agent.ReplicationFailureCount : 0L;
		internal string LastReplicationError => replicationAgent is ReplicationAgent agent ? agent.LastReplicationError : null;

		// Test/introspection: the local buffer's own storage while it is in use.
		internal DiaryStorageFileSystem LocalBuffer => localBuffer;

		internal Diary(DatabaseType dbType, string connectionString, IActorEventJournalClient eventJournalClient)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);
			ArgumentNullException.ThrowIfNull(eventJournalClient);

			this.dbType = dbType;
			this.journalClient = eventJournalClient;

			StorageOptions storageOptions = StorageConnectionString.Extract(connectionString);
			string backendConnectionString = storageOptions.SanitizedConnectionString;
			string parsedLocalBufferPath = storageOptions.LocalBufferPath;

			// IN_MEMORY silently ignores the key (buffering to memory makes no sense:
			// the canonical storage is already the fastest possible medium). The other dbTypes
			// honor the presence/absence of the key as an on/off switch for the buffer.
			if (dbType == DatabaseType.IN_MEMORY)
				parsedLocalBufferPath = null;

			ValidateEagerPaths(dbType, backendConnectionString, parsedLocalBufferPath);

			this.localBufferPath = parsedLocalBufferPath;

			if (dbType == DatabaseType.IN_MEMORY)
			{
				diaryStorage = new DiaryStorageInMemory(eventJournalClient);
			}
			else if (dbType == DatabaseType.FileSystem)
			{
				diaryStorage = new DiaryStorageFileSystem(eventJournalClient, backendConnectionString);
			}
			else if (dbType == DatabaseType.PlainText)
			{
				diaryStorage = new DiaryStorageTxt(eventJournalClient, backendConnectionString);
			}
			else
			{
				// Driver-backed backends are supplied by an adapter through the
				// provider registry. The core names the DatabaseType but does not
				// contain the code that serves it.
				diaryStorage = StorageProviderRegistry
					.Require(dbType)
					.CreateDiaryStorage(eventJournalClient, backendConnectionString);
			}

			if (!string.IsNullOrWhiteSpace(parsedLocalBufferPath))
			{
				InitializeBuffering(eventJournalClient);
			}
		}

		private static void ValidateEagerPaths(DatabaseType dbType, string backendConnectionString, string localBufferPath)
		{
			if (dbType == DatabaseType.FileSystem)
			{
				var fsCs = new Puppeteer.EventSourcing.DB.FileSystem.FileSystemConnectionString(backendConnectionString);
				StoragePathValidator.EnsureFileSystemPathIsUsable(fsCs.Path);

				if (!string.IsNullOrWhiteSpace(localBufferPath))
					StoragePathValidator.EnsureBufferAndCanonicalAreDistinct(fsCs.Path, localBufferPath);
			}

			if (!string.IsNullOrWhiteSpace(localBufferPath))
			{
				StoragePathValidator.EnsureLocalBufferPathIsUsable(localBufferPath);
				RefuseLocalBufferWithoutWorkerThreads(ActorHandler.HasNoWorkerThreads, localBufferPath, dbType);
			}
		}

		// The FIRST of two statements of the same invariant, and the one that speaks the
		// author's language: it fires where the author DECLARED the local buffer, before any
		// of it is built. The second lives at the act itself (ReplicationAgent.Start), because
		// a guard that exists only upstream is one edit away from being gone -- and what would
		// be left is a BCL exception about threads, raised from inside a journal constructor,
		// with nothing connecting it to the `localBufferPath=` the author wrote.
		//
		// The capability is asked, not assumed to follow from the runtime's name: if a wasm
		// build with worker threads ever exists, THIS is the guard to revisit, and the one at
		// the act will keep the failure honest in the meantime.
		internal static void RefuseLocalBufferWithoutWorkerThreads(bool hasNoWorkerThreads, string localBufferPath, DatabaseType dbType)
		{
			if (!hasNoWorkerThreads) return;

			// The local buffer has a SECOND job, unrelated to hiding write latency: for a
			// backend with no local row table of its own it also provides the OutboxStorage,
			// which is where the outbox's exactly-once lives (see InitializeBuffering). The
			// FileSystem and in-memory backends wire their own, so for them dropping the
			// buffer costs only the latency hiding -- which on one thread was never a saving
			// to begin with. For the others it would cost the guarantee, and telling THEM to
			// just remove the setting would be advice that breaks something else.
			string alsoLoses = dbType == DatabaseType.FileSystem || dbType == DatabaseType.IN_MEMORY
				? ""
				: $" Note that the {dbType} backend also borrows this buffer as its outbox storage, so removing it " +
				  "leaves the outbox without a durable home: use the FileSystem backend on this runtime, which " +
				  "wires its own.";

			throw new LanguageException(
				$"The journal cannot buffer writes locally on this runtime: 'localBufferPath={localBufferPath}' asks " +
				"for a persistent write cache, whose whole purpose is to return the committing thread early and let a " +
				"BACKGROUND agent carry the appends to the canonical store. This runtime has no worker threads, so " +
				"there is nobody to carry them. Remove 'localBufferPath=' from the connection string and the journal " +
				"writes straight to the canonical store." + alsoLoses);
		}

		// THE DOOR, and what it would take to open it on a runtime with no worker threads.
		//
		// Everything here is fine without a second thread except ONE step: agent.Start(),
		// which is what carries the buffered appends to the canonical store. Writing to the
		// buffer, wiring the fan-out, borrowing the buffer's outbox storage -- none of that
		// needs a thread. So the door is shut at the narrowest place it can be, and whoever
		// wants to open it should know what it would cost rather than delete a guard:
		//
		//   * The carrying would have to become something the HOST asks for -- a bounded,
		//     synchronous pump the host calls when it chooses (the shape OutboxRelay.Dispatch
		//     already has), never a loop of its own. DrainAndWait cannot be that: it blocks.
		//   * And it would have to be OPT-IN, not automatic. Made automatic, a host that
		//     never pumps replicates nothing and is never told -- the silent failure this
		//     whole line of work exists to remove.
		//
		// Weigh that against what is actually gained. The buffer hides the latency of a
		// canonical store that is somewhere else; on one thread there is nobody to hide it
		// FROM, because the same thread pays for the write either way -- sooner instead of
		// later. What is genuinely lost by writing straight through is resilience to a
		// canonical store that is slow or absent, and that is the question to answer before
		// building a second flow to maintain.
		private void InitializeBuffering(IActorEventJournalClient eventJournalClient)
		{
			string localConnectionString = $"path={localBufferPath}";
			var buffer = new DiaryStorageFileSystem(eventJournalClient, localConnectionString);

			string actorBasePath = Path.Combine(localBufferPath, eventJournalClient.ActorName);
			var atomicOp = AtomicFileOperationFactory.Create();
			var progress = new ReplicationProgress(
				Path.Combine(actorBasePath, "replication_progress.bin"), atomicOp);
			progress.Load();

			var agent = new ReplicationAgent(diaryStorage, progress);

			if (progress.LastReplicatedEntryId < buffer.LastWrittenEntryId)
				agent.ReplayUnreplicated(buffer);

			buffer.OnRecordWritten = (entryId, record) =>
			{
				agent.EnqueueRecord(entryId, record);
				DispatchRecordWritten(entryId, record);
			};
			// Phase 5 of the Action refactor: dropped buffer.OnNewActionDefined wiring.
			// Replication of actions now flows entirely through OnRecordWritten — the
			// Define entry is a journal record like any other and replicates as
			// CueEvent. The legacy ActionDefinition message + EnqueueActionDefinition
			// path is gone (signed: cross-stage atomicity is unnecessary).

			// Outbox durability for backends that have no local row table of their
			// own (SQL, plain-text): reuse the local-buffer's persistent FS queue as
			// the default OutboxStorage — the same local-buffer strategy used for
			// perform-command writes. The FileSystem / in-memory backends self-wire
			// their own outbox in their constructor, so leave those untouched.
			if (!(diaryStorage is DiaryStorageFileSystem) && buffer.OutboxStorage != null)
				diaryStorage.SetOutboxStorage(buffer.OutboxStorage);

			this.localBuffer = buffer;
			this.replicationProgress = progress;
			this.replicationAgent = agent;
			this.diskFullGate = new ManualResetEventSlim(initialState: true);
			this.diskSpaceMonitor = new Timer(CheckDiskSpace, null,
				TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));

			agent.Start();
		}

		private const long LOCAL_BUFFER_FREE_SPACE_FLOOR = 10 * 1024 * 1024;

		// Whether the gate is closed, and since when (Stopwatch timestamp). Touched only by
		// the disk-space timer, whose ticks do not overlap at its period.
		private bool writesPaused;
		private long writesPausedSince;

		private void CheckDiskSpace(object state)
		{
			try
			{
				DriveInfo drive = VolumeHolding(localBufferPath);
				if (drive == null) return;

				string root = drive.Name;
				long free = drive.AvailableFreeSpace;
				if (free < LOCAL_BUFFER_FREE_SPACE_FLOOR)
				{
					diskFullGate.Reset();
					if (!writesPaused)
					{
						writesPaused = true;
						writesPausedSince = Stopwatch.GetTimestamp();
						ReportWritesPaused(root, free);
					}
				}
				else
				{
					diskFullGate.Set();
					if (writesPaused)
					{
						writesPaused = false;
						ReportWritesResumed(root, Stopwatch.GetElapsedTime(writesPausedSince));
					}
				}
			}
			catch
			{
				// If we can't verify free space, don't block.
			}
		}

		// The volume the buffer lives on is the mount whose root is the longest prefix of the
		// buffer's path. The path's own root is not it on Unix, where every path roots at "/"
		// and a buffer on a dedicated mount would be measured against the root filesystem.
		private static DriveInfo VolumeHolding(string path)
		{
			ArgumentNullException.ThrowIfNull(path);

			string full = Path.GetFullPath(path);
			StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			DriveInfo holding = null;
			int holdingLength = -1;
			foreach (DriveInfo drive in DriveInfo.GetDrives())
			{
				string root = drive.RootDirectory.FullName;
				if (!full.StartsWith(root, comparison)) continue;
				bool atBoundary = full.Length == root.Length
					|| root.EndsWith(Path.DirectorySeparatorChar)
					|| full[root.Length] == Path.DirectorySeparatorChar;
				if (!atBoundary || root.Length <= holdingLength) continue;

				holding = drive;
				holdingLength = root.Length;
			}
			return holding;
		}

		// The pause is silent to the callers -- a command waits, holding the actor's write
		// lock -- so it is announced to the operator: on the log, on the console (which an
		// injected logger may not reach), and on the "Puppeteer" meter for an APM.
		private void ReportWritesPaused(string root, long free)
		{
			string actorName = journalClient.ActorName;
			PuppeteerDiagnostics.JournalWritePauses.Add(1, PuppeteerDiagnostics.ActorTag(actorName));
			PuppeteerDiagnostics.JournalWritesPaused.Add(1, PuppeteerDiagnostics.ActorTag(actorName));
			ReportToOperator("JOURNAL WRITES PAUSED",
				$"Actor '{actorName}': the local buffer volume '{root}' has {free / (1024 * 1024)} MB free, below the " +
				$"{LOCAL_BUFFER_FREE_SPACE_FLOOR / (1024 * 1024)} MB floor. Journal writes wait until space is freed; a command " +
				"waiting holds the actor's write lock, so the actor serves nothing meanwhile.",
				new IOException($"The local buffer volume '{root}' is below its free-space floor."));
		}

		private void ReportWritesResumed(string root, TimeSpan paused)
		{
			string actorName = journalClient.ActorName;
			PuppeteerDiagnostics.JournalWritesPaused.Add(-1, PuppeteerDiagnostics.ActorTag(actorName));
			ReportToOperator("JOURNAL WRITES RESUMED",
				$"Actor '{actorName}': the local buffer volume '{root}' is above its free-space floor again; journal writes " +
				$"resumed after a pause of {paused.TotalSeconds:F0} s.",
				null);
		}

		private void ReportToOperator(string headline, string message, Exception cause)
		{
			PuppeteerDiagnostics.ReportToOperator(journalClient.Logger, headline, message, cause);
		}

		// A local buffer that fails a write is retired, not trusted again. What it holds that
		// the canonical store does not have yet is already in the replication agent's queue
		// (each record was handed over as it was written), so emptying it does not read the
		// disk that failed. When the canonical store takes all of it, the buffer is let go of
		// and the journal writes straight to the canonical store from then on: the actor
		// keeps serving, as it does while the canonical store is down and the buffer intact.
		// The write that failed is then made on the canonical store by the caller, in its
		// place in the entry-id order.
		//
		// When the buffer cannot be emptied (the canonical store is down or refuses), nothing
		// can be written in order after the records only the buffer holds. The buffer's
		// failure propagates and the actor stops serving (ActorHandler.StopServing); those
		// records stay on the local disk, and the next start replays them from there.
		internal TimeSpan BufferBypassDrainTimeout { get; set; } = TimeSpan.FromSeconds(30);

		private void BypassFailedBuffer(Exception bufferFailure)
		{
			ArgumentNullException.ThrowIfNull(bufferFailure);

			string actorName = journalClient.ActorName;
			long bufferedHead = localBuffer.LastWrittenEntryId;
			string notEmptied = null;
			try
			{
				replicationAgent.DrainAndWait(BufferBypassDrainTimeout);
				if (replicationAgent.LastReplicatedEntryId < bufferedHead)
					notEmptied = $"the canonical store holds up to EntryId={replicationAgent.LastReplicatedEntryId}, the buffer up to EntryId={bufferedHead}";
			}
			catch (TimeoutException)
			{
				notEmptied = $"the canonical store did not take the buffered records within {BufferBypassDrainTimeout.TotalSeconds:F0} s " +
					$"(last replication error: {replicationAgent.LastReplicationError ?? "none"})";
			}

			if (notEmptied != null)
			{
				ReportToOperator("JOURNAL BUFFER FAILED",
					$"Actor '{actorName}': the local buffer at '{localBufferPath}' failed a write ({bufferFailure.Message}) and could " +
					$"not be emptied into the canonical store: {notEmptied}. The records only the buffer holds stay there for the next start.",
					bufferFailure);
				System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(bufferFailure).Throw();
			}

			ReplicationAgent retiredAgent = replicationAgent;
			DiaryStorageFileSystem retiredBuffer = localBuffer;
			localBuffer = null;
			replicationAgent = null;
			retiredAgent.Stop();
			retiredAgent.Dispose();
			retiredBuffer.Abandon();
			diskSpaceMonitor?.Dispose();
			diskSpaceMonitor = null;
			if (writesPaused)
			{
				writesPaused = false;
				PuppeteerDiagnostics.JournalWritesPaused.Add(-1, PuppeteerDiagnostics.ActorTag(actorName));
			}
			diskFullGate?.Set();
			SyncStorageRecordSink();

			PuppeteerDiagnostics.JournalBufferBypasses.Add(1, PuppeteerDiagnostics.ActorTag(actorName));
			ReportToOperator("JOURNAL BUFFER RETIRED",
				$"Actor '{actorName}': the local buffer at '{localBufferPath}' failed a write ({bufferFailure.Message}). Its records " +
				$"(up to EntryId={bufferedHead}) are in the canonical store; the buffer is retired and the journal now writes " +
				"straight to the canonical store, without the cache's tolerance to a canonical store that is down. Check that disk " +
				"before starting the actor with 'localBufferPath=' again.",
				bufferFailure);
		}

		private void WaitIfDiskFull()
		{
			diskFullGate?.Wait();
		}

		internal Action<long, byte[]> OnRecordWritten
		{
			// Assignment REPLACES the whole subscriber set (the historical contract of
			// this seam); AddRecordWrittenCallback APPENDS to it. Both publish a fresh
			// immutable array, so an in-flight dispatch observes either the old set or
			// the new one, never a torn mix.
			set
			{
				Interlocked.Exchange(ref recordWrittenSubscribers,
					value == null ? NO_RECORD_SUBSCRIBERS : new Action<long, byte[]>[] { value });
				SyncStorageRecordSink();
			}
		}

		internal void AddRecordWrittenCallback(Action<long, byte[]> callback)
		{
			if (callback == null) throw new ArgumentNullException(nameof(callback));

			// Lab 3 fix, restated over the flat array: two concurrent registrations
			// must not lose each other. CAS over the published array keeps the append
			// atomic; unlike the previous nested-closure chain, invocation cost per
			// subscriber stays flat and the call depth is constant.
			while (true)
			{
				var previous = Volatile.Read(ref recordWrittenSubscribers);
				var next = new Action<long, byte[]>[previous.Length + 1];
				Array.Copy(previous, next, previous.Length);
				next[previous.Length] = callback;
				if (Interlocked.CompareExchange(ref recordWrittenSubscribers, next, previous) == previous)
					break;
			}
			SyncStorageRecordSink();
		}

		// The storage-side sink is installed only while somebody is listening:
		// backends gate the wire-bytes synthesis on `OnRecordWritten != null`, so a
		// journal with zero subscribers must keep paying zero encode cost. In
		// buffered mode the local buffer's write tail is wired once (replication
		// agent + dispatch) and DispatchRecordWritten early-returns when nobody
		// subscribed.
		private void SyncStorageRecordSink()
		{
			if (IsBuffered) return;
			diaryStorage.OnRecordWritten =
				Volatile.Read(ref recordWrittenSubscribers).Length == 0 ? null : DispatchRecordWritten;
		}

		private void DispatchRecordWritten(long entryId, byte[] record)
		{
			if (Volatile.Read(ref recordWrittenSubscribers).Length == 0) return;

			// FIFO by construction: records are enqueued in the order the store
			// completed them (writes are serialized by the journal owner's exclusion),
			// and the single-flight drain below preserves that order end to end.
			pendingRecordNotifications.Enqueue((entryId, record));

			if (!RecordNotificationDeferralGate())
				DrainPendingRecordNotifications();
		}

		// Single-flight drain: whoever wins the flag delivers everything queued, in
		// order; a loser returns immediately knowing the winner will pick up the
		// records it just enqueued. The outer loop closes the race where an enqueue
		// lands between the winner's last dequeue and the flag release. A subscriber
		// failure is logged and does not stop the drain: the record is already
		// durable, so a broken observer must poison neither the remaining observers
		// nor the writer that happens to be draining.
		internal void DrainPendingRecordNotifications()
		{
			while (!pendingRecordNotifications.IsEmpty)
			{
				if (Interlocked.CompareExchange(ref recordNotificationDrainInProgress, 1, 0) != 0)
					return;

				try
				{
					while (pendingRecordNotifications.TryDequeue(out (long entryId, byte[] record) notification))
					{
						var subscribers = Volatile.Read(ref recordWrittenSubscribers);
						for (int i = 0; i < subscribers.Length; i++)
						{
							try
							{
								subscribers[i](notification.entryId, notification.record);
							}
							catch (Exception ex)
							{
								Debug.WriteLine($"[Diary.OnRecordWritten] subscriber failed for EntryId {notification.entryId}: {ex.GetType().Name}: {ex.Message}");
							}
						}
					}
				}
				finally
				{
					Volatile.Write(ref recordNotificationDrainInProgress, 0);
				}
			}
		}

		// Phase 5 of the Action refactor: dropped OnNewActionDefined property.
		// Replication of actions flows through OnRecordWritten — Define entries are
		// journal records and replicate as CueEvent.

		internal void WriteRawRecord(byte[] record, long entryId)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				localBuffer.WriteRawRecord(record, entryId);
				replicationAgent.EnqueueRecord(entryId, record);
			}
			else if (diaryStorage is DiaryStorageFileSystem fs)
			{
				fs.WriteRawRecord(record, entryId);
			}
			else
			{
				throw new NotSupportedException("WriteRawRecord is only supported for FileSystem storage");
			}
		}

		// Phase 5 of the Action refactor: dropped WriteRawActionDefinition.
		// Followers receiving Define records via CueEvent apply them with
		// WriteRawRecord (the byte[] is the encoded Define record, decoded
		// during the follower's own RehydrateFromEvent / ApplyReplicatedEvent).

		internal long RehydrateFromEvent(long afterEntryId = 0)
		{
			if (diaryStorage == null) throw new Exception("The Actor cannot persist or recover its last state because no database connection was configured.");

			if (IsBuffered)
			{
				replicationAgent.DrainAndWait();
				return diaryStorage.RehydrateFromEvent(afterEntryId);
			}

			return diaryStorage.RehydrateFromEvent(afterEntryId);
		}

		internal async Task<long> RehydrateFromEventAsync(long afterEntryId = 0)
		{
			if (diaryStorage == null) throw new Exception("The Actor cannot persist or recover its last state because no database connection was configured.");

			if (IsBuffered)
			{
				replicationAgent.DrainAndWait();
				return await diaryStorage.RehydrateFromEventAsync(afterEntryId);
			}

			return await diaryStorage.RehydrateFromEventAsync(afterEntryId);
		}

		internal MemoryStream Archive(DateTime startDate, DateTime endDate)
		{
			return diaryStorage.Archive(startDate, endDate);
		}

		internal void Trim(DateTime trimmedDown)
		{
			diaryStorage.Trim(trimmedDown);
		}

		internal void Distill()
		{
			if (diaryStorage == null) throw new Exception("The Actor cannot distill because no database connection was configured.");

			if (IsBuffered)
			{
				// Drain the queue toward the remote storage before the Distill to
				// ensure the filtering operates over the complete state.
				replicationAgent.DrainAndWait();
				localBuffer.Distill();
				diaryStorage.Distill();
			}
			else
			{
				diaryStorage.Distill();
			}
		}

		internal static IEnumerable<string> ListActorsToLoad(string dbType, string connectionString, double minimumContributionPercent)
		{
			if (minimumContributionPercent < 0 && minimumContributionPercent > 100) throw new ArgumentException(nameof(minimumContributionPercent));

			IEnumerable<string> actorsToLoad = new List<string>();

			if (dbType == DatabaseType.FileSystem.ToString())
			{
				actorsToLoad = DiaryStorageFileSystem.GetActorsToLoad(connectionString, minimumContributionPercent);
			}
			else if (dbType == DatabaseType.SQLServer.ToString() || dbType == DatabaseType.MySQL.ToString())
			{
				// The listing is a query the backend runs, so it leaves the core
				// together with the backend that answers it.
				actorsToLoad = StorageProviderRegistry
					.Require(Enum.Parse<DatabaseType>(dbType))
					.GetActorsToLoad(connectionString, minimumContributionPercent);
			}
			else
			{
				throw new LanguageException($"Cannot list the actors to load because the database type '{dbType}' is not recognized.");
			}

			return actorsToLoad;
		}

		// Phase 6 of the Action refactor: dropped Diary.WriteActionEntry +
		// WriteNewActionEntry (sync + async). Use WriteInvocationEntry /
		// WriteDefineEntry / WriteDefineWithFirstInvocation instead.

		internal void WriteScriptEntry(long entryId, string script, DateTime now)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					localBuffer.WriteScriptEntry(entryId, script, now);
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			diaryStorage.WriteScriptEntry(entryId, script, now);
		}

		internal async Task WriteScriptEntryAsync(long entryId, string script, DateTime now)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					await Task.Run(() => localBuffer.WriteScriptEntry(entryId, script, now));
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			await diaryStorage.WriteScriptEntryAsync(entryId, script, now);
		}

		// Phase 4 of the Action refactor (project_puppeteer_action_refactor_plan.md):
		// façade wrappers paired with the abstract DiaryStorage methods. Phase 4
		// split-model signed: Define + Invocation are TWO separate journal rows on
		// the first invocation, so MarkAsSkip on a first invocation cannot
		// collaterally erase the Define declaration.
		internal void WriteDefineEntry(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					localBuffer.WriteDefineEntry(actionId, defineStatementText, entryId, now);
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			diaryStorage.WriteDefineEntry(actionId, defineStatementText, entryId, now);
		}

		internal async Task WriteDefineEntryAsync(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					await Task.Run(() => localBuffer.WriteDefineEntry(actionId, defineStatementText, entryId, now));
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			await diaryStorage.WriteDefineEntryAsync(actionId, defineStatementText, entryId, now);
		}

		internal void WriteInvocationEntry(int actionId, long entryId, DateTime now, string arguments)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					localBuffer.WriteInvocationEntry(actionId, entryId, now, arguments);
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			diaryStorage.WriteInvocationEntry(actionId, entryId, now, arguments);
		}

		internal async Task WriteInvocationEntryAsync(int actionId, long entryId, DateTime now, string arguments)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					await Task.Run(() => localBuffer.WriteInvocationEntry(actionId, entryId, now, arguments));
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			await diaryStorage.WriteInvocationEntryAsync(actionId, entryId, now, arguments);
		}

		// Phase 4 atomic write — see DiaryStorage.cs for the contract. Used by the
		// ActorHandler cutover on cache miss with parameters: emits the Define +
		// first Invocation as TWO separate journal rows in a single transactional
		// unit per backend.
		internal void WriteDefineWithFirstInvocation(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					localBuffer.WriteDefineWithFirstInvocation(actionId, defineStatementText, defineEntryId, invocationEntryId, now, arguments);
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			diaryStorage.WriteDefineWithFirstInvocation(actionId, defineStatementText, defineEntryId, invocationEntryId, now, arguments);
		}

		internal async Task WriteDefineWithFirstInvocationAsync(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			if (IsBuffered)
			{
				WaitIfDiskFull();
				try
				{
					await Task.Run(() => localBuffer.WriteDefineWithFirstInvocation(actionId, defineStatementText, defineEntryId, invocationEntryId, now, arguments));
					return;
				}
				catch (Exception bufferFailure)
				{
					BypassFailedBuffer(bufferFailure);
				}
			}

			diaryStorage.DateOfLastActivity = DateTime.Now;
			await diaryStorage.WriteDefineWithFirstInvocationAsync(actionId, defineStatementText, defineEntryId, invocationEntryId, now, arguments);
		}

		internal long GetLastProcessedEntryId(int followerId)
		{
			if (followerId <= 0) throw new LanguageException($"Follower id '{followerId}' must be greater than zero");
			return diaryStorage.GetLastProcessedEntryId(followerId);
		}


		internal void SaveLastProcessedEntryId(int followerId, long entryId)
		{
			if (followerId <= 0) throw new LanguageException($"Follower id '{followerId}' must be greater than zero");
			if (entryId <= 0) throw new LanguageException($"Last processed entry id '{entryId}' must be greater than zero");

			if (localBuffer is DiaryStorageFileSystem buffer)
				buffer.SaveLastProcessedEntryId(followerId, entryId);

			diaryStorage.SaveLastProcessedEntryId(followerId, entryId);
		}

		internal DatabaseType DatabaseType
		{
			get
			{
				return dbType;
			}
		}

		internal DateTime DateOfLastActivity
		{
			get
			{
				return diaryStorage.DateOfLastActivity;
			}
		}

		internal void ChangePrimaryKey()
		{
			diaryStorage.ChangePrimaryKey();
		}

		// The owner's answer to a journal write that failed: the store is let go of the
		// way a crash would leave it (DiaryStorage.Abandon), and a local buffer stops
		// replicating. The handles of the replication agent are released by Dispose at
		// the owner's exit. Never throws: the failure being reported is the write's.
		internal void Abandon()
		{
			if (disposed || abandoned) return;
			abandoned = true;

			try
			{
				if (IsBuffered)
				{
					replicationAgent?.Stop();
					localBuffer?.Abandon();
				}
				diaryStorage.Abandon();
			}
			catch (Exception)
			{
				// Letting go is best effort; the actor already refuses to serve.
			}
		}

		// Releases the storage this Diary owns. A Diary has exactly one owner (the
		// ActorHandler that configured it, or the relocated reaction run that opened it),
		// so that owner's teardown is the one place this runs from; idempotent so that a
		// second teardown of the same owner finds nothing to do.
		public void Dispose()
		{
			if (disposed) return;
			disposed = true;

			if (IsBuffered)
			{
				replicationAgent?.Stop();
				// An abandoned buffer is not drained at exit: the next open resumes the
				// replication from its persisted progress, as after a crash.
				if (!abandoned)
				{
					try { replicationAgent?.DrainAndWait(TimeSpan.FromSeconds(30)); } catch (TimeoutException) { }
				}
				replicationAgent?.Dispose();
				localBuffer?.Dispose();
				diskSpaceMonitor?.Dispose();
				diskFullGate?.Dispose();
			}
			else
			{
				// A buffer retired by BypassFailedBuffer leaves its gate behind.
				diskFullGate?.Dispose();
			}
			if (diaryStorage is IDisposable disposable)
				disposable.Dispose();
		}
	}
}
