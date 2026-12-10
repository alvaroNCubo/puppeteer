using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;

namespace Puppeteer.EventSourcing.DB.FileSystem
{
	internal sealed class JournalReader
	{
		private const int READ_BUFFER_SIZE = 262144;

		private readonly string journalDir;
		private readonly SparseIndex index;
		private readonly HashSet<long> skipSet;
		private readonly PayloadCompression compression;
		private readonly EncryptionMode encryption;
		private readonly byte[] encryptionKey;

		internal JournalReader(string journalDir, SparseIndex index, HashSet<long> skipSet,
			PayloadCompression compression = PayloadCompression.None,
			EncryptionMode encryption = EncryptionMode.None,
			byte[] encryptionKey = null)
		{
			if (journalDir == null) throw new ArgumentNullException(nameof(journalDir));
			if (index == null) throw new ArgumentNullException(nameof(index));

			this.journalDir = journalDir;
			this.index = index;
			this.skipSet = skipSet ?? new HashSet<long>();
			this.compression = compression;
			this.encryption = encryption;
			this.encryptionKey = encryptionKey;
		}

		internal long ReadAll(long afterEntryId, EventDataPool eventDataPool,
			IActorEventJournalClient client, Func<bool> canContinue)
		{
			if (eventDataPool == null) throw new ArgumentNullException(nameof(eventDataPool));
			if (client == null) throw new ArgumentNullException(nameof(client));

			long lastProcessedEntryId = afterEntryId;
			var allEntries = index.GetAllEntries();
			if (allEntries.Count == 0) return lastProcessedEntryId;

			int startIdx = FindStartingIndexEntry(allEntries, afterEntryId);

			for (int i = startIdx; i < allEntries.Count; i++)
			{
				if (canContinue != null && !canContinue()) break;

				var indexEntry = allEntries[i];
				string filePath = GetJournalFilePath(indexEntry.FileNumber);

				if (!File.Exists(filePath))
				{
					HandleMissingFile(indexEntry, client);
					continue;
				}

				bool isNewestFile = i == allEntries.Count - 1;
				lastProcessedEntryId = ReadSingleFile(filePath, isNewestFile, afterEntryId, eventDataPool, client, canContinue, lastProcessedEntryId);
			}

			return lastProcessedEntryId;
		}

		internal long CountNonSkippedEvents(long afterEntryId)
		{
			long count = 0;
			var allEntries = index.GetAllEntries();
			if (allEntries.Count == 0) return 0;

			int startIdx = FindStartingIndexEntry(allEntries, afterEntryId);

			for (int i = startIdx; i < allEntries.Count; i++)
			{
				var indexEntry = allEntries[i];
				string filePath = GetJournalFilePath(indexEntry.FileNumber);

				if (!File.Exists(filePath))
					continue;

				count += CountEventsInFile(filePath, afterEntryId);
			}

			return count;
		}

		private static JournalDamagedException Damaged(IActorEventJournalClient client, string filePath, long position, long lastIntactEntryId)
		{
			var damaged = new JournalDamagedException(client.ActorName, filePath, position, lastIntactEntryId);
			DiaryStorageFileSystem.ReportJournalDamaged(client.Logger, client.ActorName, damaged);
			return damaged;
		}

		// Whether a record that passes its checksum starts at position: what tells a record
		// broken inside the file from one torn at its end.
		private static bool ValidRecordStartsAt(string filePath, long position, long fileLength)
		{
			if (position + 4 > fileLength) return false;

			using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				fs.Seek(position, SeekOrigin.Begin);
				byte[] lenBuf = new byte[4];
				if (fs.ReadAtLeast(lenBuf, 4, throwOnEndOfStream: false) < 4) return false;

				int recordLen = BitConverter.ToInt32(lenBuf, 0);
				if (recordLen <= 0 || position + 4 + recordLen > fileLength) return false;

				byte[] body = new byte[recordLen];
				if (fs.ReadAtLeast(body, recordLen, throwOnEndOfStream: false) < recordLen) return false;

				return BinaryEventCodec.ValidateCrc(body, recordLen);
			}
		}

		// The journal ends where the newest file's records end: a record torn there by a crash,
		// or still being appended, is the end of what can be read. Anywhere else a record that
		// cannot be read is damage -- a sealed file was complete when it was sealed, and a
		// record failing its checksum with a valid record after it was written whole and then
		// broken -- and the journal is not read past damage: rebuilding from the records on
		// either side of a hole would apply the later acts without the ones the hole held.
		private long ReadSingleFile(string filePath, bool isNewestFile, long afterEntryId, EventDataPool eventDataPool,
			IActorEventJournalClient client, Func<bool> canContinue, long lastProcessedEntryId)
		{
			using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, READ_BUFFER_SIZE, FileOptions.SequentialScan))
			{
				// Snapshot the file length ONCE. FileStream.Length is not free here: the
				// handle is opened FileShare.ReadWrite (a writer may still hold it), so .NET
				// re-queries the OS for the size on every getter instead of trusting a cached
				// value. Reading it per record — plus fs.Position in the loop condition and the
				// bounds check — cost ~2 syscalls per record (the dominant per-event read cost:
				// ~0.8us/record => ~80ms per 100k). We instead track the logical position in
				// `pos` and compare against the snapshot. This reads the consistent prefix that
				// existed when the file was opened; any records appended during the read are
				// picked up by the follower's catch-up pass (ReplayPendingEventsForRedBlack),
				// exactly as before — ReadAll already snapshots the index up front.
				long fileLength = fs.Length;
				if (fileLength < JournalWriter.HEADER_SIZE) return lastProcessedEntryId;
				fs.Seek(JournalWriter.HEADER_SIZE, SeekOrigin.Begin);

				long pos = JournalWriter.HEADER_SIZE;
				Span<byte> lenBuf = stackalloc byte[4];
				while (pos < fileLength)
				{
					if (canContinue != null && !canContinue()) break;

					long recordStart = pos;
					int read = fs.ReadAtLeast(lenBuf, 4, throwOnEndOfStream: false);
					if (read < 4)
					{
						if (!isNewestFile) throw Damaged(client, filePath, recordStart, lastProcessedEntryId);
						break;
					}
					pos += 4;

					int recordLen = BitConverter.ToInt32(lenBuf);
					if (recordLen <= 0 || pos + recordLen > fileLength)
					{
						if (!isNewestFile) throw Damaged(client, filePath, recordStart, lastProcessedEntryId);
						break;
					}

					byte[] recordBody = ArrayPool<byte>.Shared.Rent(recordLen);
					try
					{
						read = fs.ReadAtLeast(recordBody.AsSpan(0, recordLen), recordLen, throwOnEndOfStream: false);
						if (read < recordLen)
						{
							if (!isNewestFile) throw Damaged(client, filePath, recordStart, lastProcessedEntryId);
							break;
						}
						pos += recordLen;

						if (!BinaryEventCodec.ValidateCrc(recordBody, recordLen))
						{
							if (!isNewestFile || ValidRecordStartsAt(filePath, pos, fileLength))
								throw Damaged(client, filePath, recordStart, lastProcessedEntryId);
							// A record torn at the end of the newest file: the journal ends here.
							break;
						}

						long entryId = BinaryEventCodec.PeekEntryId(recordBody);
						if (entryId <= afterEntryId) continue;

						// An elided record is not reproduced, but its seat was issued: the
						// cursor this read hands back is "the last entry id the journal ever
						// handed out, gaps included", not "the last entry reproduced". The
						// actor's id counter is seeded from it, so a cursor that stops short
						// of a seat lets the next record be born with an id the journal
						// already holds. Elision hides an EFFECT; it never releases a seat.
						// Same reason the Define branch below advances without dispatching.
						if (skipSet.Contains(entryId))
						{
							lastProcessedEntryId = entryId;
							continue;
						}

						bool ok = BinaryEventCodec.TryDecode(recordBody, recordLen,
							out var eventType, out _, out var occurredAt,
							out var content, out var actionId,
							compression, encryption, encryptionKey);

						if (!ok)
						{
							// Phase 4 of the Action refactor: legacy TryDecode returns false
							// on Define records. Attempt the Define-specific decode and, if
							// it succeeds, populate the actionCommands cache with the
							// canonical sentence (no EventData dispatch — Define is
							// vocabulary, not effect).
							bool okDefine = BinaryEventCodec.TryDecodeDefine(recordBody, recordLen,
								out _, out _,
								out int defineActionId, out string defineStatementText,
								compression, encryption, encryptionKey);

							if (okDefine)
							{
								client.AddKnownActionFromDefine(defineActionId, defineStatementText);
								lastProcessedEntryId = entryId;
								continue;
							}

							client.Logger.Error(
								$"[REHYDRATION] Failed to decode record with entryId {entryId} in file {filePath}. Continuing.",
								new System.IO.InvalidDataException("Record decode failed (not Script, not Define)"));
							// Undecodable, but present: the seat is spent either way, and
							// re-issuing it would write a second record under this id on top
							// of one already too damaged to read.
							lastProcessedEntryId = entryId;
							continue;
						}

						if (eventType == EventRecordType.Script)
						{
							var scriptData = eventDataPool.RentScript();
							scriptData.EntryId = entryId;
							scriptData.OccurredAt = occurredAt;
							scriptData.Script = content;

							client.ReplayEvent(scriptData);
						}
						else
						{
							if (!client.IsActionKnown(actionId))
							{
								// Replay without context: the actionId is not in the actor's
								// action cache. Phase 5 guarantees Define-precedes-Invocation by
								// construction, so this should ONLY fire with pre-Phase-5
								// journals or corruption. Visibility via the host logger.
								client.Logger.Error(
									$"[REHYDRATION] Action {actionId} not known for entryId {entryId}. Skipping.",
									new System.IO.InvalidDataException($"Orphan Invocation: actionId={actionId} entryId={entryId}"));
								// Not dispatched, still journaled: the seat stands.
								lastProcessedEntryId = entryId;
								continue;
							}

							var actionData = eventDataPool.RentAction();
							actionData.EntryId = entryId;
							actionData.OccurredAt = occurredAt;
							actionData.ActionId = actionId;
							actionData.Arguments = content;

							client.ReplayEvent(actionData);
						}

						lastProcessedEntryId = entryId;
					}
					finally
					{
						ArrayPool<byte>.Shared.Return(recordBody);
					}
				}
			}

			return lastProcessedEntryId;
		}

		private long CountEventsInFile(string filePath, long afterEntryId)
		{
			long count = 0;

			using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, READ_BUFFER_SIZE, FileOptions.SequentialScan))
			{
				if (fs.Length < JournalWriter.HEADER_SIZE) return 0;
				fs.Seek(JournalWriter.HEADER_SIZE, SeekOrigin.Begin);

				while (fs.Position < fs.Length)
				{
					byte[] lenBuf = new byte[4];
					int read = fs.Read(lenBuf, 0, 4);
					if (read < 4) break;

					int recordLen = BitConverter.ToInt32(lenBuf, 0);
					if (recordLen <= 0 || fs.Position + recordLen > fs.Length) break;

					byte[] peek = new byte[9];
					read = fs.Read(peek, 0, Math.Min(9, recordLen));
					if (read < 9) break;

					long entryId = BinaryEventCodec.PeekEntryId(peek);

					long remaining = recordLen - read;
					if (remaining > 0) fs.Seek(remaining, SeekOrigin.Current);

					if (entryId <= afterEntryId) continue;
					if (skipSet.Contains(entryId)) continue;

					count++;
				}
			}

			return count;
		}

		private void HandleMissingFile(IndexEntry indexEntry, IActorEventJournalClient client)
		{
			long firstId = indexEntry.FirstEntryId;
			long lastId = indexEntry.LastEntryId;

			if (firstId <= 0 || lastId <= 0 || lastId < firstId)
			{
				client.Logger.Error(
					$"[REHYDRATION] Missing journal file for sequence {indexEntry.FileNumber}. Index entry has invalid range [{firstId}..{lastId}]. Continuing rehydration.",
					new System.IO.InvalidDataException($"Index entry range invalid: [{firstId}..{lastId}]"));
				return;
			}

			List<long> missingFromSkips = new();
			for (long id = firstId; id <= lastId; id++)
			{
				if (!skipSet.Contains(id))
				{
					missingFromSkips.Add(id);
					if (missingFromSkips.Count > 100) break;
				}
			}

			if (missingFromSkips.Count > 0)
			{
				string sampleIds = string.Join(", ", missingFromSkips.Count <= 10 ? missingFromSkips : missingFromSkips.GetRange(0, 10));
				string extra = missingFromSkips.Count > 10 ? $" (and {missingFromSkips.Count - 10}+ more)" : "";
				client.Logger.Error(
					$"[REHYDRATION] Missing journal file for sequence {indexEntry.FileNumber} (entryIds [{firstId}..{lastId}]). " +
					$"INCONSISTENCY DETECTED: {missingFromSkips.Count} entryIds NOT found in skip set. Sample: [{sampleIds}]{extra}. " +
					$"Continuing rehydration -- priority is to bring system online.",
					new System.IO.FileNotFoundException($"Missing journal file for sequence {indexEntry.FileNumber}", $"sequence-{indexEntry.FileNumber}"));
			}
			else
			{
				// Expected case: file purged correctly, all its entryIds are
				// in the skipSet. Not a problem — just information for debug.
				client.Logger.Debug(
					$"[REHYDRATION] Missing journal file for sequence {indexEntry.FileNumber} (entryIds [{firstId}..{lastId}]). " +
					$"All entryIds verified as skipped. File was correctly purged.");
			}
		}

		private int FindStartingIndexEntry(IReadOnlyList<IndexEntry> allEntries, long afterEntryId)
		{
			if (afterEntryId <= 0) return 0;

			int lo = 0, hi = allEntries.Count - 1;
			int result = 0;

			while (lo <= hi)
			{
				int mid = lo + (hi - lo) / 2;
				if (allEntries[mid].FirstEntryId <= afterEntryId)
				{
					result = mid;
					lo = mid + 1;
				}
				else
				{
					hi = mid - 1;
				}
			}

			return result;
		}

		private string GetJournalFilePath(int sequence)
		{
			return Path.Combine(journalDir, $"journal_{sequence:D6}.bin");
		}
	}
}
