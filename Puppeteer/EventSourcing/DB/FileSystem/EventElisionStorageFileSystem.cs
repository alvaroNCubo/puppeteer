using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing.DB.FileSystem
{
	// Cross-process safe elision store.
	//
	// The original bug: two processes sharing the FS (a local actor with Cue() and
	// a remote actor with Job()) performed read-modify-AtomicReplace over the same
	// elision.bin/skips.bin and the second AtomicReplace silently lost the
	// contributions of the first (classic lost-update).
	//
	// The fix: each MarkEventsAsElided writes a unique .batch (with a guid) into
	// pending/. Workers do not compete — each one writes to a distinct file.
	// Coordination happens only at consolidation (OS-level witness lock via
	// FileShare.None), which merges pending/*.batch into the canonical elision.bin
	// and skips.bin. The transactional commit is the rename .tmp -> .batch.
	internal sealed class EventElisionStorageFileSystem : EventElisionStorage
	{
		// Format of the consolidated elision.bin file: 4 magic + 2 version + 4 count, then per
		// record 4 reactionId + 8 entryId + 1 kind. An ELIDED record ends there. A LAST record
		// (Many().ExceptLast(): the latest entry of a key, kept in the journal) adds the
		// SHA-256 of its key, so a later last of the same key can retire it.
		private static readonly byte[] MAGIC = new byte[] { (byte)'P', (byte)'P', (byte)'E', (byte)'L' };
		private const ushort FORMAT_VERSION = 2;
		private const int HEADER_SIZE = 10;
		private const int RECORD_SIZE = 13;
		private const byte RECORD_ELIDED = 0;
		private const byte RECORD_LAST = 1;
		private const int KEY_HASH_SIZE = 32;

		// Format of the .batch files in pending/.
		private static readonly byte[] BATCH_MAGIC = new byte[] { (byte)'P', (byte)'B', (byte)'A', (byte)'T' };
		private const ushort BATCH_FORMAT_VERSION = 1;
		private const int BATCH_HEADER_SIZE = 22; // 4 magic + 2 version + 4 reactionId + 8 ticks + 4 entryCount

		// A batch that also carries lasts (Many().ExceptLast()): the version 1 layout, then
		// 4 lastCount and, per last, 8 entryId + the SHA-256 of its key. Plain marks keep
		// writing version 1.
		private const ushort BATCH_FORMAT_VERSION_WITH_LASTS = 2;

		private readonly string filePath;
		private readonly IAtomicFileOperation atomicOp;
		private readonly SkipStore skipStore;
		private readonly PendingBatchDirectory pendingDir;
		private readonly ReaderWriterLockSlim elisionLock = new ReaderWriterLockSlim();

		// Unified in-memory view (consolidated + already-merged batches).
		// Refreshed lazily from disk when other processes published changes.
		private readonly Dictionary<int, HashSet<long>> eventsByReaction = new();
		// Many().ExceptLast(): the greatest last seen per (reactionId, key hash in hex), kept in
		// elision.bin next to the elided records. Every other last of a key is in eventsByReaction.
		private readonly Dictionary<int, Dictionary<string, long>> lastsByReaction = new();
		private DateTime consolidatedMtimeUtc;
		private readonly HashSet<string> mergedBatchNames = new();

		internal EventElisionStorageFileSystem(
			IActorEventJournalClient eventJournalClient,
			string connectionString,
			string filePath,
			IAtomicFileOperation atomicOp,
			SkipStore skipStore,
			PendingBatchDirectory pendingDir)
			: base(eventJournalClient, connectionString)
		{
			if (filePath == null) throw new ArgumentNullException(nameof(filePath));
			if (atomicOp == null) throw new ArgumentNullException(nameof(atomicOp));
			if (skipStore == null) throw new ArgumentNullException(nameof(skipStore));
			if (pendingDir == null) throw new ArgumentNullException(nameof(pendingDir));

			this.filePath = filePath;
			this.atomicOp = atomicOp;
			this.skipStore = skipStore;
			this.pendingDir = pendingDir;

			LoadConsolidated();
			MergeAllPendingIntoMemory();
		}

		private void LoadConsolidated()
		{
			eventsByReaction.Clear();
			mergedBatchNames.Clear();
			lastsByReaction.Clear();

			// The stamp is taken before the read: a file replaced during the read then looks
			// stale to the next refresh, never fresh with the older content.
			consolidatedMtimeUtc = File.Exists(filePath) ? File.GetLastWriteTimeUtc(filePath) : DateTime.MinValue;
			ReadConsolidated(eventsByReaction, lastsByReaction);
		}

		// Reads elision.bin into the elided entries and the lasts per reaction. A file of an
		// earlier format is refused: its records do not carry the kind byte, and no
		// migration is attempted.
		private void ReadConsolidated(Dictionary<int, HashSet<long>> elided, Dictionary<int, Dictionary<string, long>> lasts)
		{
			atomicOp.RecoverFromIncompleteOperation(filePath);
			if (!File.Exists(filePath)) return;

			byte[] data = File.ReadAllBytes(filePath);
			if (data.Length < HEADER_SIZE) return;
			if (data[0] != MAGIC[0] || data[1] != MAGIC[1] || data[2] != MAGIC[2] || data[3] != MAGIC[3])
				return;

			ushort version = BitConverter.ToUInt16(data, 4);
			if (version != FORMAT_VERSION)
				throw new LanguageException(
					$"The elision file '{filePath}' has format version {version}, and this build reads version {FORMAT_VERSION}. "
					+ "Elision files of an earlier format are not migrated.");

			int count = BitConverter.ToInt32(data, 6);
			int offset = HEADER_SIZE;
			for (int i = 0; i < count && offset + RECORD_SIZE <= data.Length; i++)
			{
				int reactionId = BitConverter.ToInt32(data, offset); offset += 4;
				long entryId = BitConverter.ToInt64(data, offset); offset += 8;
				byte kind = data[offset]; offset += 1;

				if (kind == RECORD_LAST)
				{
					if (offset + KEY_HASH_SIZE > data.Length) break;
					string key = Convert.ToHexString(data, offset, KEY_HASH_SIZE); offset += KEY_HASH_SIZE;
					LastsOf(lasts, reactionId)[key] = entryId;
					continue;
				}

				if (!elided.TryGetValue(reactionId, out HashSet<long> ids))
				{
					ids = new HashSet<long>();
					elided[reactionId] = ids;
				}
				ids.Add(entryId);
			}
		}

		private static Dictionary<string, long> LastsOf(Dictionary<int, Dictionary<string, long>> lasts, int reactionId)
		{
			if (!lasts.TryGetValue(reactionId, out Dictionary<string, long> byKey))
			{
				byKey = new Dictionary<string, long>(StringComparer.Ordinal);
				lasts[reactionId] = byKey;
			}
			return byKey;
		}

		// Merges ALL pending batches from disk into the in-memory state.
		// Called at startup and by RefreshIfStale when new files appear.
		private void MergeAllPendingIntoMemory()
		{
			foreach (var batchPath in pendingDir.ListBatches())
			{
				string name = Path.GetFileName(batchPath);
				if (mergedBatchNames.Contains(name)) continue;

				if (TryDecodeBatch(batchPath, out int rid, out _, out long[] ids, out List<KeyValuePair<string, long>> lasts))
				{
					if (!eventsByReaction.ContainsKey(rid))
						eventsByReaction[rid] = new HashSet<long>();
					foreach (var id in ids)
						eventsByReaction[rid].Add(id);
					foreach (var last in lasts)
						ApplyLast(lastsByReaction, eventsByReaction, rid, last.Key, last.Value);
					mergedBatchNames.Add(name);
				}
			}
		}

		// Refreshes the in-memory view if the consolidated file on disk changed or
		// if new batches from other processes appeared. Cheap operation
		// (mtime + dir listing) when there are no changes.
		private void RefreshIfStale()
		{
			DateTime currentMtime = File.Exists(filePath) ? File.GetLastWriteTimeUtc(filePath) : DateTime.MinValue;

			elisionLock.EnterUpgradeableReadLock();
			try
			{
				if (currentMtime != consolidatedMtimeUtc)
				{
					elisionLock.EnterWriteLock();
					try { LoadConsolidated(); }
					finally { elisionLock.ExitWriteLock(); }
				}

				bool needsBatchMerge = false;
				foreach (var batchPath in pendingDir.ListBatches())
				{
					if (!mergedBatchNames.Contains(Path.GetFileName(batchPath))) { needsBatchMerge = true; break; }
				}

				if (needsBatchMerge)
				{
					elisionLock.EnterWriteLock();
					try { MergeAllPendingIntoMemory(); }
					finally { elisionLock.ExitWriteLock(); }
				}
			}
			finally { elisionLock.ExitUpgradeableReadLock(); }
		}

		private static byte[] EncodeBatch(int reactionId, DateTime timestamp, long[] entryIds, byte[] key = null, long last = 0)
		{
			int lastsSize = key == null ? 0 : 4 + 8 + KEY_HASH_SIZE;
			byte[] data = new byte[BATCH_HEADER_SIZE + entryIds.Length * 8 + lastsSize];
			int offset = 0;

			Buffer.BlockCopy(BATCH_MAGIC, 0, data, offset, 4); offset += 4;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 2), key == null ? BATCH_FORMAT_VERSION : BATCH_FORMAT_VERSION_WITH_LASTS); offset += 2;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 4), reactionId); offset += 4;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 8), timestamp.Ticks); offset += 8;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 4), entryIds.Length); offset += 4;

			foreach (long id in entryIds)
			{
				BitConverter.TryWriteBytes(data.AsSpan(offset, 8), id);
				offset += 8;
			}

			if (key != null)
			{
				BitConverter.TryWriteBytes(data.AsSpan(offset, 4), 1); offset += 4;
				BitConverter.TryWriteBytes(data.AsSpan(offset, 8), last); offset += 8;
				Buffer.BlockCopy(key, 0, data, offset, KEY_HASH_SIZE);
			}

			return data;
		}

		private static bool TryDecodeBatch(string batchPath, out int reactionId, out DateTime timestamp, out long[] entryIds, out List<KeyValuePair<string, long>> lasts)
		{
			reactionId = 0;
			timestamp = DateTime.MinValue;
			entryIds = Array.Empty<long>();
			lasts = NoLasts;

			byte[] data;
			try { data = File.ReadAllBytes(batchPath); }
			catch (IOException) { return false; }
			catch (UnauthorizedAccessException) { return false; }

			if (data.Length < BATCH_HEADER_SIZE) return false;
			if (data[0] != BATCH_MAGIC[0] || data[1] != BATCH_MAGIC[1] || data[2] != BATCH_MAGIC[2] || data[3] != BATCH_MAGIC[3])
				return false;

			int offset = 4;
			ushort version = BitConverter.ToUInt16(data, offset); offset += 2;
			if (version != BATCH_FORMAT_VERSION && version != BATCH_FORMAT_VERSION_WITH_LASTS) return false;

			reactionId = BitConverter.ToInt32(data, offset); offset += 4;
			long ticks = BitConverter.ToInt64(data, offset); offset += 8;
			timestamp = new DateTime(ticks, DateTimeKind.Utc);
			int entryCount = BitConverter.ToInt32(data, offset); offset += 4;

			if (entryCount < 0 || offset + entryCount * 8 > data.Length) return false;

			entryIds = new long[entryCount];
			for (int i = 0; i < entryCount; i++)
			{
				entryIds[i] = BitConverter.ToInt64(data, offset);
				offset += 8;
			}
			if (version == BATCH_FORMAT_VERSION) return true;

			if (offset + 4 > data.Length) return false;
			int lastCount = BitConverter.ToInt32(data, offset); offset += 4;
			if (lastCount < 0) return false;
			var decoded = new List<KeyValuePair<string, long>>(lastCount);
			for (int i = 0; i < lastCount; i++)
			{
				if (offset + 8 + KEY_HASH_SIZE > data.Length) return false;
				long last = BitConverter.ToInt64(data, offset); offset += 8;
				decoded.Add(new KeyValuePair<string, long>(Convert.ToHexString(data, offset, KEY_HASH_SIZE), last));
				offset += KEY_HASH_SIZE;
			}
			lasts = decoded;
			return true;
		}

		private static readonly List<KeyValuePair<string, long>> NoLasts = new List<KeyValuePair<string, long>>(0);

		// Records `last` as a last of (reactionId, key): the greatest one stays the key's
		// last and the other is elided. Returns the entry this elided, or 0.
		private static long ApplyLast(Dictionary<int, Dictionary<string, long>> lasts, Dictionary<int, HashSet<long>> elided, int reactionId, string key, long last)
		{
			Dictionary<string, long> byKey = LastsOf(lasts, reactionId);
			if (!byKey.TryGetValue(key, out long current))
			{
				byKey[key] = last;
				return 0;
			}
			if (current == last) return 0;

			long retired = Math.Min(current, last);
			byKey[key] = Math.Max(current, last);
			if (!elided.TryGetValue(reactionId, out HashSet<long> ids))
			{
				ids = new HashSet<long>();
				elided[reactionId] = ids;
			}
			ids.Add(retired);
			return retired;
		}

		// Persists the eventsByReaction and lastsByReaction state to the canonical elision.bin
		// via AtomicReplace. Called only from Consolidate / RemoveElidedIds under elisionLock(write).
		private void SaveConsolidated()
		{
			int totalRecords = 0;
			int size = HEADER_SIZE;
			foreach (var set in eventsByReaction.Values)
			{
				totalRecords += set.Count;
				size += set.Count * RECORD_SIZE;
			}
			foreach (var byKey in lastsByReaction.Values)
			{
				totalRecords += byKey.Count;
				size += byKey.Count * (RECORD_SIZE + KEY_HASH_SIZE);
			}

			byte[] data = new byte[size];
			int offset = 0;

			Buffer.BlockCopy(MAGIC, 0, data, offset, 4); offset += 4;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 2), FORMAT_VERSION); offset += 2;
			BitConverter.TryWriteBytes(data.AsSpan(offset, 4), totalRecords); offset += 4;

			foreach (var kvp in eventsByReaction)
			{
				int reactionId = kvp.Key;
				foreach (long entryId in kvp.Value)
				{
					BitConverter.TryWriteBytes(data.AsSpan(offset, 4), reactionId); offset += 4;
					BitConverter.TryWriteBytes(data.AsSpan(offset, 8), entryId); offset += 8;
					data[offset++] = RECORD_ELIDED;
				}
			}
			foreach (var kvp in lastsByReaction)
			{
				int reactionId = kvp.Key;
				foreach (var last in kvp.Value)
				{
					BitConverter.TryWriteBytes(data.AsSpan(offset, 4), reactionId); offset += 4;
					BitConverter.TryWriteBytes(data.AsSpan(offset, 8), last.Value); offset += 8;
					data[offset++] = RECORD_LAST;
					Convert.FromHexString(last.Key).CopyTo(data, offset); offset += KEY_HASH_SIZE;
				}
			}

			string tempPath = filePath + ".tmp";
			File.WriteAllBytes(tempPath, data);
			atomicOp.AtomicReplace(tempPath, filePath);

			consolidatedMtimeUtc = File.GetLastWriteTimeUtc(filePath);
		}

		// Forces a drain of pending/ into the consolidated files, used by Distill
		// so the physicalization pass sees a stable snapshot. If another process is
		// already consolidating, we wait for it to finish by re-reading from disk
		// — *we* don't need to be the one who consolidates.
		internal void ForceConsolidate()
		{
			TryConsolidate(blockUntilDone: true);
		}

		// Drains pending/ before a reader that sees skips.bin alone. Consolidation is
		// amortized across marks, so pending batches are the normal state, not only a
		// leftover of a crash. With nothing pending it costs a directory listing, not
		// the witness acquisition and its flush.
		internal void ConsolidatePending()
		{
			if (pendingDir.CountBatches() == 0) return;
			TryConsolidate(blockUntilDone: true);
		}

		// Attempts to consolidate pending/ -> elision.bin + skips.bin. Best-effort:
		// if another process holds the witness, it simply returns and another round
		// will pick up our batch (the .batch files we left behind remain durable).
		private void TryConsolidate(bool blockUntilDone)
		{
			using (var lease = pendingDir.TryAcquireWitness())
			{
				if (lease == null)
				{
					// Another process is consolidating now. If we are going to depend on the
					// result (Distill), we wait a bit and reload from disk. The actual
					// loading of our .batch files will be done by them.
					if (blockUntilDone) WaitForConsolidationToProgress();
					return;
				}

				// We are alone. Snapshot of batches to process.
				Interlocked.Exchange(ref batchesSinceConsolidation, 0);
				List<string> batches = pendingDir.ListBatches();
				if (batches.Count == 0) return;

				// We re-read consolidated.bin from disk — we don't trust in-memory
				// because other processes may have published changes between our
				// last refresh and this moment.
				var canonical = new Dictionary<int, HashSet<long>>();
				var canonicalLasts = new Dictionary<int, Dictionary<string, long>>();
				ReadConsolidated(canonical, canonicalLasts);
				var skipSet = new SortedSet<long>(skipStore.Load());

				foreach (var batchPath in batches)
				{
					if (!TryDecodeBatch(batchPath, out int rid, out _, out long[] ids, out List<KeyValuePair<string, long>> lasts))
						continue;

					if (!canonical.ContainsKey(rid))
						canonical[rid] = new HashSet<long>();
					foreach (var id in ids)
					{
						canonical[rid].Add(id);
						skipSet.Add(id);
					}
					foreach (var last in lasts)
					{
						long retired = ApplyLast(canonicalLasts, canonical, rid, last.Key, last.Value);
						if (retired > 0) skipSet.Add(retired);
					}
				}

				// Write order: skips.bin first, then elision.bin, then we delete the
				// consumed batches. If we crash in the middle:
				//   - before skips.bin: nothing changed, batches survive.
				//   - after skips.bin before elision.bin: skips has the new
				//     info, elision does not yet, batches survive -> the next
				//     consolidation reapplies them (idempotent).
				//   - after elision.bin before the delete: both consolidated,
				//     batches survive -> the next consolidation reapplies them
				//     (idempotent, same final state).
				//
				// The lasts live in elision.bin with the elided records, so one replace
				// publishes both, and re-applying a last is idempotent.
				skipStore.Save(skipSet);

				elisionLock.EnterWriteLock();
				try
				{
					eventsByReaction.Clear();
					foreach (var kvp in canonical)
						eventsByReaction[kvp.Key] = new HashSet<long>(kvp.Value);
					lastsByReaction.Clear();
					foreach (var kvp in canonicalLasts)
						lastsByReaction[kvp.Key] = new Dictionary<string, long>(kvp.Value, StringComparer.Ordinal);
					SaveConsolidated();
					mergedBatchNames.Clear();
				}
				finally { elisionLock.ExitWriteLock(); }

				pendingDir.DeleteBatches(batches);
			}
		}

		// Passive wait for an external consolidator. Used only from ForceConsolidate.
		// If our own batch is still in pending/ after the wait, we consolidate it
		// ourselves (on the next iteration the lease will already be free).
		private void WaitForConsolidationToProgress()
		{
			const int maxSpins = 20;
			const int spinMs = 50;
			for (int i = 0; i < maxSpins; i++)
			{
				Thread.Sleep(spinMs);
				if (pendingDir.CountBatches() == 0) return;

				// Retry acquiring the witness — if the other consolidator finished,
				// there may be new batches we wrote during its work.
				using (var lease = pendingDir.TryAcquireWitness())
				{
					if (lease != null)
					{
						// We release it and let TryConsolidate(false) run normally
						// — this avoids re-acquiring it inside the using.
					}
					else continue;
				}
				TryConsolidate(blockUntilDone: false);
				return;
			}
		}

		protected internal override bool IsEventElided(long dairyId)
		{
			if (dairyId <= 0) throw new LanguageException($"DiaryId {dairyId} must be greater than zero.");

			RefreshIfStale();
			var skipSet = skipStore.Load();
			if (skipSet.Contains(dairyId)) return true;

			// Also check pending batches that have not yet been merged into the skipStore.
			// This operation is necessary because skipStore.Load() only reads the
			// consolidated skips.bin, not the .batch files.
			elisionLock.EnterReadLock();
			try
			{
				foreach (var set in eventsByReaction.Values)
					if (set.Contains(dairyId)) return true;
			}
			finally { elisionLock.ExitReadLock(); }

			return false;
		}

		protected internal override Task<bool> IsEventElidedAsync(long dairyId)
		{
			return Task.FromResult(IsEventElided(dairyId));
		}

		protected internal override void MarkEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			Mark(dairyIds, reactionId, timestamp, durable: true);
		}

		// The batch is not flushed to disk: replay emits the marker again if a crash
		// loses it, so the flush would only buy one replay of the entries it names.
		protected internal override void MarkRecomputableEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			Mark(dairyIds, reactionId, timestamp, durable: false);
		}

		// One batch carries the superseded members and the last, so the rename that commits
		// it commits both. The previous last of the key is retired wherever the batch is
		// applied (in memory below, on refresh, at consolidation), never written by itself.
		protected internal override void MarkSupersededByLastCore(int reactionId, string key, long last, long[] superseded, DateTime timestamp)
		{
			ValidateSupersededByLast(reactionId, key, last, superseded);
			Mark(superseded, reactionId, timestamp, durable: true, lastKey: KeyHash(key), last: last);
		}

		protected internal override long ReadLast(int reactionId, string key)
		{
			ArgumentNullException.ThrowIfNull(key);
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");

			string keyHash = Convert.ToHexString(KeyHash(key));
			RefreshIfStale();
			elisionLock.EnterReadLock();
			try
			{
				return lastsByReaction.TryGetValue(reactionId, out Dictionary<string, long> lasts)
					&& lasts.TryGetValue(keyHash, out long last) ? last : 0;
			}
			finally { elisionLock.ExitReadLock(); }
		}

		private void Mark(long[] dairyIds, int reactionId, DateTime timestamp, bool durable, byte[] lastKey = null, long last = 0)
		{
			if (dairyIds == null) throw new ArgumentNullException(nameof(dairyIds));
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			if (dairyIds.Length == 0 && lastKey == null) return;

			// Phase 1 (transactional commit): write a durable batch to pending/.
			// The rename .tmp -> .batch is the commit point — before it nothing is visible,
			// after it the batch survives any crash.
			byte[] payload = EncodeBatch(reactionId, timestamp, dairyIds, lastKey, last);
			pendingDir.WriteBatch(payload, flushToDisk: durable);

			// Phase 2 (in-memory): this process sees the new markers immediately.
			// Other processes will see them when they consolidate or refresh their view.
			elisionLock.EnterWriteLock();
			try
			{
				if (!eventsByReaction.ContainsKey(reactionId))
					eventsByReaction[reactionId] = new HashSet<long>();
				foreach (long id in dairyIds)
					eventsByReaction[reactionId].Add(id);
				if (lastKey != null)
					ApplyLast(lastsByReaction, eventsByReaction, reactionId, Convert.ToHexString(lastKey), last);
			}
			finally { elisionLock.ExitWriteLock(); }

			// Phase 3 (opportunistic consolidation): try to drain pending/. If another
			// process already holds the witness, we do not wait — our .batch is
			// durable on disk and another round will pick it up. This avoids coupling
			// the Mark latency to consolidation.
			//
			// Consolidation rewrites elision.bin and skips.bin whole, so running it on
			// every mark makes each mark cost O(markers so far) plus two atomic file
			// replacements, and a stream of marks quadratic. It is amortized instead:
			// it runs once CONSOLIDATION_THRESHOLD batches have accumulated. Nothing
			// depends on it running sooner: the batch is already the commit point,
			// this process reads its own markers from memory, other processes merge
			// pending batches on refresh, and every reader of skips.bin alone
			// (rehydration, Distill, Trim) drains pending/ first through
			// ForceConsolidate.
			if (Interlocked.Increment(ref batchesSinceConsolidation) >= CONSOLIDATION_THRESHOLD)
			{
				TryConsolidate(blockUntilDone: false);
			}
		}

		// Batches written by this instance since its last consolidation.
		internal const int CONSOLIDATION_THRESHOLD = 64;
		private int batchesSinceConsolidation;

		protected internal override Task MarkEventsAsElidedCoreAsync(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			MarkEventsAsElidedCore(dairyIds, reactionId, timestamp);
			return Task.CompletedTask;
		}

		protected internal override void GetElidedEventsByReaction(int reactionId, List<long> result)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			if (result == null) throw new ArgumentNullException(nameof(result));

			result.Clear();
			RefreshIfStale();

			elisionLock.EnterReadLock();
			try
			{
				if (eventsByReaction.TryGetValue(reactionId, out var set))
				{
					result.AddRange(set);
					result.Sort();
				}
			}
			finally { elisionLock.ExitReadLock(); }
		}

		protected internal override Task GetElidedEventsByReactionAsync(int reactionId, List<long> result)
		{
			GetElidedEventsByReaction(reactionId, result);
			return Task.CompletedTask;
		}

		protected internal override void GetElidedEventsInRange(long fromDairyId, long toDairyId, HashSet<long> result)
		{
			if (result == null) throw new ArgumentNullException(nameof(result));
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();
			RefreshIfStale();

			var skipSet = skipStore.Load();
			foreach (long id in skipSet)
			{
				if (id >= fromDairyId && id <= toDairyId)
					result.Add(id);
			}

			// Also include what is in pending and has not yet reached skips.bin.
			elisionLock.EnterReadLock();
			try
			{
				foreach (var set in eventsByReaction.Values)
				{
					foreach (long id in set)
					{
						if (id >= fromDairyId && id <= toDairyId)
							result.Add(id);
					}
				}
			}
			finally { elisionLock.ExitReadLock(); }
		}

		protected internal override Task GetElidedEventsInRangeAsync(long fromDairyId, long toDairyId, HashSet<long> result)
		{
			GetElidedEventsInRange(fromDairyId, toDairyId, result);
			return Task.CompletedTask;
		}

		// Materialize v2 / Phase 3 — wire verb (d) DameElidedRange.
		// HONEST GAP: the current binary format of the consolidated file (reactionId + entryId
		// + kind) does NOT preserve a per-marker timestamp. We return
		// DateTime.MinValue as a sentinel. The marking order reduces to EntryId.
		// SQL backends preserve Timestamp via the EventElision.Timestamp column and
		// return the real value.
		protected internal override void ReadElisionMarkersInRange(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();
			RefreshIfStale();

			elisionLock.EnterReadLock();
			try
			{
				foreach (var kvp in eventsByReaction)
				{
					int reactionId = kvp.Key;
					foreach (long entryId in kvp.Value)
					{
						if (entryId >= fromDairyId && entryId <= toDairyId)
						{
							result.Add(new MaterializationElisionMarker(entryId, reactionId, DateTime.MinValue));
						}
					}
				}
			}
			finally { elisionLock.ExitReadLock(); }

			result.Sort((a, b) =>
			{
				int cmp = a.Timestamp.CompareTo(b.Timestamp);
				if (cmp != 0) return cmp;
				return a.EntryId.CompareTo(b.EntryId);
			});
		}

		protected internal override Task ReadElisionMarkersInRangeAsync(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			ReadElisionMarkersInRange(fromDairyId, toDairyId, result);
			return Task.CompletedTask;
		}

		// Count of genuinely new IDs relative to the current in-memory state.
		// Approximation: it does not force a refresh nor look at other processes'
		// pending files. It is sufficient because metadata.TotalNonSkippedCount is
		// recomputed every startup from skipStore.LoadCount() (DiaryStorageFileSystem.cs:101-108).
		internal int GetNewSkipCount(long[] dairyIds)
		{
			if (dairyIds == null) throw new ArgumentNullException(nameof(dairyIds));

			RefreshIfStale();
			var skipSet = skipStore.Load();

			elisionLock.EnterReadLock();
			try
			{
				int count = 0;
				foreach (long id in dairyIds)
				{
					if (skipSet.Contains(id)) continue;
					bool inMemory = false;
					foreach (var set in eventsByReaction.Values)
					{
						if (set.Contains(id)) { inMemory = true; break; }
					}
					if (!inMemory) count++;
				}
				return count;
			}
			finally { elisionLock.ExitReadLock(); }
		}

		// Used by Distill: after physically materializing the elisions, the removed
		// EntryIds stop being "logically elided" and become "absent". The caller
		// is DiaryStorageFileSystem.Distill, which already forced ForceConsolidate
		// beforehand so the operation sees a stable snapshot.
		internal void RemoveElidedIds(IEnumerable<long> dairyIds)
		{
			if (dairyIds == null) throw new ArgumentNullException(nameof(dairyIds));

			elisionLock.EnterWriteLock();
			try
			{
				foreach (var id in dairyIds)
				{
					foreach (var set in eventsByReaction.Values)
					{
						set.Remove(id);
					}
				}
				SaveConsolidated();
			}
			finally { elisionLock.ExitWriteLock(); }
		}

		// Test seam: number of pending batches. Used by concurrency tests
		// to verify that consolidation drains the directory.
		internal int CountPendingBatches() => pendingDir.CountBatches();
	}
}
