using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Puppeteer.EventSourcing.DB.FileSystem
{
	internal sealed class JournalWriter : IDisposable
	{
		private static readonly byte[] MAGIC = new byte[] { (byte)'P', (byte)'P', (byte)'E', (byte)'J' };
		private const ushort FORMAT_VERSION = 1;
		internal const int HEADER_SIZE = 32;

		private readonly string journalDir;
		private readonly MetadataStore metadata;
		private readonly SparseIndex index;
		private readonly IAtomicFileOperation atomicOp;
		private readonly object writeLock = new();

		private FileStream activeStream;
		// The active segment is kept in two copies. The chained copy is the journal file
		// every reader reads (journal_NNNNNN.bin); its twin (journal_NNNNNN.twin) receives
		// the same bytes, write after write. When one copy fails a write, the other one is
		// the active segment from then on and a new twin is made at once, so the segment in
		// progress is never left with a single copy. Sealed segments are single: the twin is
		// dropped when its segment is sealed.
		private FileStream twinStream;
		private int activeFileSequence;
		private long activeFirstEntryId;
		private long activeLastEntryId;
		private int activeEventCount;
		private bool disposed;

		// The first write that failed. From then on the writer appends nothing and its
		// release writes nothing: the journal's tail is whatever that failure left, and
		// only a rebuild (a new writer, whose Initialize recovers the tail) reads it.
		private Exception writeFailure;

		// The active file is written WITHOUT a FileStream buffer. Every record is one
		// Write followed by a durable flush, so a buffer saved no system call; what it did
		// was keep the bytes of a Write that failed, and hand them to the next Write or to
		// Dispose. A record whose writer was told it failed then became durable later, and
		// a record larger than the buffer, written through, did not: the same failure
		// either lost the record or resurrected it, depending on its size.
		private const int ACTIVE_STREAM_BUFFER_SIZE = 0;

		internal JournalWriter(string journalDir, MetadataStore metadata, SparseIndex index, IAtomicFileOperation atomicOp)
		{
			if (journalDir == null) throw new ArgumentNullException(nameof(journalDir));
			if (metadata == null) throw new ArgumentNullException(nameof(metadata));
			if (index == null) throw new ArgumentNullException(nameof(index));
			if (atomicOp == null) throw new ArgumentNullException(nameof(atomicOp));

			this.journalDir = journalDir;
			this.metadata = metadata;
			this.index = index;
			this.atomicOp = atomicOp;

			Directory.CreateDirectory(journalDir);
		}

		// Returns true when the sparse index that came back from disk disagreed with the
		// journal files and had to be healed, so the caller can persist the corrected
		// index. See ReconcileSealedFilesIntoIndex for why the index cannot be trusted
		// as it was loaded.
		internal bool Initialize()
		{
			bool indexHealed = false;

			if (metadata.CurrentFileSequence > 0)
			{
				activeFileSequence = metadata.CurrentFileSequence;
				string activePath = GetJournalFilePath(activeFileSequence);
				ChainTheSoundestCopy();

				if (File.Exists(activePath))
				{
					activeStream = OpenActiveStream(activePath, FileMode.Open);
					indexHealed = RecoverActiveFile();
					AttachOrRecreateTwin();
				}
				else
				{
					OpenNewFile(activeFileSequence);
				}

				indexHealed |= ReconcileSealedFilesIntoIndex();
			}
			else
			{
				OpenNewFile(1);
			}

			return indexHealed;
		}

		internal void AppendRecord(byte[] record, long entryId)
		{
			if (record == null) throw new ArgumentNullException(nameof(record));

			AppendFramed(record, entryId, entryId, recordCount: 1);
		}

		// Two consecutive records (an Action's Define and its first Invocation) appended
		// as ONE write and one flush. Two appends could fail between them and leave the
		// Define in the journal without the Invocation it was written for.
		internal void AppendRecordPair(byte[] firstRecord, long firstEntryId, byte[] secondRecord, long secondEntryId)
		{
			if (firstRecord == null) throw new ArgumentNullException(nameof(firstRecord));
			if (secondRecord == null) throw new ArgumentNullException(nameof(secondRecord));
			if (secondEntryId <= firstEntryId) throw new LanguageException($"The second record of a pair must follow the first one: EntryId {secondEntryId} after {firstEntryId}.");

			byte[] framed = new byte[firstRecord.Length + secondRecord.Length];
			Buffer.BlockCopy(firstRecord, 0, framed, 0, firstRecord.Length);
			Buffer.BlockCopy(secondRecord, 0, framed, firstRecord.Length, secondRecord.Length);
			AppendFramed(framed, firstEntryId, secondEntryId, recordCount: 2);
		}

		private void AppendFramed(byte[] framed, long firstEntryId, long lastEntryId, int recordCount)
		{
			lock (writeLock)
			{
				// Checked under the lock: Dispose releases the stream under this same lock,
				// so a writer that passes the check here still holds an open stream.
				if (disposed) throw new ObjectDisposedException(nameof(JournalWriter));
				ThrowIfWriteFailed();

				// The neck every record passes through. One journal has exactly one
				// writer and its entry ids come from a single in-memory counter, so an id
				// at or below the head cannot be a race — it is a counter that was seeded
				// or advanced wrong, and letting it through writes a second record under
				// an id that is already a key. That damage outlives whatever produced it:
				// the id stops identifying a record, an elision marker covers two records
				// at once, and every consumer that resumes from an entry id resumes from
				// an ambiguous point. Refusing here costs a comparison against a field
				// this writer already keeps (no read of the store, nothing that could slow
				// the batched append path) and turns a silent loss into a failure at the
				// line that caused it.
				if (firstEntryId <= metadata.LastWrittenEntryId)
					throw new LanguageException($"Refusing to append entry id {firstEntryId} to the journal of '{journalDir}': the journal's head is already at {metadata.LastWrittenEntryId}. Entry ids are issued by a single in-memory counter over a single-writer journal, so they are strictly increasing by construction; an id at or below the head means the counter was seeded or advanced below the journal's head, and appending would leave two records sharing one id.");

				long writeStart = -1;
				try
				{
					int maxFileSize = metadata.MaxFileSizeBytes;
					if (activeStream.Position + framed.Length > maxFileSize && activeEventCount > 0)
					{
						SealAndRollover();
					}

					writeStart = activeStream.Position;
					bool twinHoldsTheWrite = false;
					try
					{
						WriteChainedCopy(framed, lastEntryId);
					}
					catch (Exception chainedFailure)
					{
						// The twin holds every record up to writeStart: it takes the chained
						// copy's place, the write goes to it, and a new twin is made from it.
						PromoteTwin(writeStart, chainedFailure);
						WriteChainedCopy(framed, lastEntryId);
						RecreateTwin();
						twinHoldsTheWrite = true;
					}

					if (!twinHoldsTheWrite)
					{
						try
						{
							WriteTwin(framed, writeStart, lastEntryId);
						}
						catch (Exception twinFailure)
						{
							// The chained copy holds the write: the twin is made again from it.
							ReportCopyLost(GetTwinFilePath(activeFileSequence), twinFailure);
							RecreateTwin();
						}
					}
				}
				catch (Exception failure)
				{
					FailWrite(failure, writeStart);
					throw;
				}

				bool isFirstRecordInFile = activeFirstEntryId == 0;
				if (isFirstRecordInFile)
					activeFirstEntryId = firstEntryId;

				activeLastEntryId = lastEntryId;
				activeEventCount += recordCount;

				metadata.LastWrittenEntryId = lastEntryId;
				metadata.TotalEventCount += recordCount;
				metadata.TotalNonSkippedCount += recordCount;

				if (isFirstRecordInFile)
				{
					index.AddEntry(activeFirstEntryId, activeFileSequence, activeLastEntryId);
				}
				else
				{
					index.UpdateLastEntry(activeLastEntryId);
				}
			}
		}

		// A failed write leaves the file as it was before it, when the file still allows
		// that: the bytes it may have put there (all of them, when it was the flush that
		// failed) are cut off and the cut is flushed. If the cut fails too, whatever the
		// failure left stays, and the next open decides what it is worth: a record that
		// reached the disk whole is read back, a torn one is truncated by RecoverActiveFile.
		// Either way the writer appends nothing more, so no later record lands after a tail
		// whose durability nobody knows.
		private void FailWrite(Exception failure, long writeStart)
		{
			writeFailure = failure;
			if (writeStart < 0) return;

			try
			{
				activeStream.SetLength(writeStart);
				activeStream.Flush(flushToDisk: true);
			}
			catch (Exception)
			{
				// The store refuses the cut as well; the rebuild reads what it kept.
			}
		}

		private void ThrowIfWriteFailed()
		{
			if (writeFailure != null)
				throw new LanguageException($"The journal in '{journalDir}' accepts no further records: an earlier write failed ({writeFailure.Message}). Rebuild the actor from its journal.");
		}

		// Shared for delete as well: a copy of the active segment is replaced under its name
		// (a twin made again, a twin promoted), and a handle that refused deletion -- another
		// instance opened on the same folder, a reader -- would refuse that replacement.
		private static FileStream OpenActiveStream(string path, FileMode mode)
		{
			return new FileStream(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, ACTIVE_STREAM_BUFFER_SIZE);
		}

		// Test seam: invoked after a write's bytes reached the file and before they are
		// flushed to disk, with the last entry id of the write. A test throws from it to
		// stand for a flush that fails once the bytes are already in the file. Production
		// never sets it. It applies to the chained copy (the journal file readers read);
		// TestHookAfterTwinBytesWritten applies to its twin.
		internal Action<long> TestHookAfterBytesWritten;
		internal Action<long> TestHookAfterTwinBytesWritten;

		// The owner's report of a copy of the active segment that failed a write (a hardware
		// error the journal survived, since the other copy holds the records). Set by the
		// storage that owns this writer, which knows the actor and the logger.
		internal Action<string, Exception> CopyLost { get; set; }

		private string GetTwinFilePath(int sequence)
		{
			return Path.Combine(journalDir, $"journal_{sequence:D6}.twin");
		}

		private void WriteChainedCopy(byte[] framed, long lastEntryId)
		{
			activeStream.Write(framed, 0, framed.Length);
			TestHookAfterBytesWritten?.Invoke(lastEntryId);
			activeStream.Flush(flushToDisk: true);
		}

		private void WriteTwin(byte[] framed, long writeStart, long lastEntryId)
		{
			// A twin out of step with the chained copy is not written to: it is made again.
			if (twinStream == null || twinStream.Position != writeStart)
				throw new IOException($"The twin of journal segment {activeFileSequence} is not in step with it.");

			twinStream.Write(framed, 0, framed.Length);
			TestHookAfterTwinBytesWritten?.Invoke(lastEntryId);
			twinStream.Flush(flushToDisk: true);
		}

		// The chained copy failed a write. Its twin holds the same records up to the write
		// that failed (both received every earlier write), so it is put in the chained copy's
		// place, under the chained copy's name, and the segment continues in it.
		private void PromoteTwin(long chainedLength, Exception chainedFailure)
		{
			string chained = GetJournalFilePath(activeFileSequence);
			string twin = GetTwinFilePath(activeFileSequence);
			ReportCopyLost(chained, chainedFailure);

			CloseQuietly(activeStream);
			activeStream = null;
			CloseQuietly(twinStream);
			twinStream = null;

			if (!File.Exists(twin) || new FileInfo(twin).Length != chainedLength)
				throw new IOException($"The twin of journal segment {activeFileSequence} cannot take the place of its chained copy: it does not hold the same records.", chainedFailure);

			atomicOp.AtomicReplace(twin, chained);
			activeStream = OpenActiveStream(chained, FileMode.Open);
			activeStream.Seek(0, SeekOrigin.End);
		}

		// At open, a twin already in step with the chained copy (same length, every record of
		// it valid) is kept; any other is made again.
		private void AttachOrRecreateTwin()
		{
			string twin = GetTwinFilePath(activeFileSequence);
			long length = activeStream.Length;
			if (File.Exists(twin) && new FileInfo(twin).Length == length)
			{
				FileScan twinScan = ScanFile(twin);
				if (twinScan.HeaderOk && twinScan.DamagedAt < 0 && twinScan.ValidLength == length)
				{
					twinStream = OpenActiveStream(twin, FileMode.Open);
					twinStream.Seek(0, SeekOrigin.End);
					return;
				}
			}

			RecreateTwin();
		}

		// A new twin of the chained copy. It is written whole under a temporary name and only
		// then put in place of the old twin, so it never takes the blocks of a copy that
		// failed while that copy still holds them.
		private void RecreateTwin()
		{
			CloseQuietly(twinStream);
			twinStream = null;

			string chained = GetJournalFilePath(activeFileSequence);
			string twin = GetTwinFilePath(activeFileSequence);
			string fresh = twin + ".new";
			long length = activeStream.Length;

			using (var source = new FileStream(chained, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
			using (var target = new FileStream(fresh, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
			{
				byte[] buffer = new byte[262144];
				long remaining = length;
				while (remaining > 0)
				{
					int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
					if (read <= 0) throw new IOException($"Journal segment {activeFileSequence} ended before its twin was copied whole.");
					target.Write(buffer, 0, read);
					remaining -= read;
				}
				target.Flush(flushToDisk: true);
			}

			atomicOp.AtomicReplace(fresh, twin);
			twinStream = OpenActiveStream(twin, FileMode.Open);
			twinStream.Seek(0, SeekOrigin.End);
		}

		private void DropTwin(int sequence)
		{
			CloseQuietly(twinStream);
			twinStream = null;
			try
			{
				string twin = GetTwinFilePath(sequence);
				if (File.Exists(twin)) File.Delete(twin);
			}
			catch (Exception)
			{
				// A leftover twin of a sealed segment is never read; the next open of that
				// sequence (none: sequences only grow) would replace it anyway.
			}
		}

		private void ReportCopyLost(string copyPath, Exception failure)
		{
			try
			{
				CopyLost?.Invoke(copyPath, failure);
			}
			catch (Exception)
			{
				// Reporting is never a second failure of the write path.
			}
		}

		private static void CloseQuietly(FileStream stream)
		{
			if (stream == null) return;
			try
			{
				stream.Dispose();
			}
			catch (Exception)
			{
				// Unbuffered: closing has nothing of ours to write.
			}
		}

		// At open, the copy of the active segment that is chained is the soundest one: a copy
		// with damage inside it loses to one without, and otherwise the copy holding more
		// valid records wins (a crash between the two writes of one append leaves the record
		// in one copy only, and nobody was answered for it yet). The other one is then made
		// again from the winner. Two copies damaged inside are left to RecoverActiveFile,
		// which refuses to read past the damage.
		private void ChainTheSoundestCopy()
		{
			string chained = GetJournalFilePath(activeFileSequence);
			string twin = GetTwinFilePath(activeFileSequence);
			if (!File.Exists(twin)) return;

			if (!File.Exists(chained))
			{
				File.Move(twin, chained);
				return;
			}

			FileScan chainedScan = ScanFile(chained);
			FileScan twinScan = ScanFile(twin);
			bool chainedDamaged = chainedScan.DamagedAt >= 0;
			bool twinDamaged = twinScan.DamagedAt >= 0;
			bool twinIsSounder = chainedDamaged != twinDamaged
				? chainedDamaged
				: twinScan.ValidLength > chainedScan.ValidLength;

			if (twinIsSounder)
			{
				if (chainedDamaged)
					ReportCopyLost(chained, new InvalidDataException($"The record at position {chainedScan.DamagedAt} fails its checksum while records follow it; its twin holds them intact."));
				atomicOp.AtomicReplace(twin, chained);
			}
			else if (twinDamaged)
			{
				ReportCopyLost(twin, new InvalidDataException($"The record at position {twinScan.DamagedAt} fails its checksum while records follow it; the chained copy holds them intact."));
			}
		}

		private struct FileScan
		{
			internal bool HeaderOk;
			internal long ValidLength;
			internal long FirstEntryId;
			internal long LastEntryId;
			internal int Count;
			internal long DamagedAt;
		}

		// Walks a journal file's records from its header on. ValidLength is where the last
		// record that passes its length and checksum ends. A record that fails its checksum
		// is the end of the journal when nothing valid follows it (a write torn at the end);
		// when a valid record follows it, it is damage inside the file, and DamagedAt is its
		// position. A length that cannot be read is taken as the end: what follows a broken
		// length cannot be framed.
		private static FileScan ScanFile(string path)
		{
			var scan = new FileScan { DamagedAt = -1 };
			using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
			{
				long fileLength = fs.Length;
				byte[] header = new byte[HEADER_SIZE];
				if (fileLength < HEADER_SIZE || fs.ReadAtLeast(header, HEADER_SIZE, throwOnEndOfStream: false) < HEADER_SIZE) return scan;
				if (header[0] != MAGIC[0] || header[1] != MAGIC[1] || header[2] != MAGIC[2] || header[3] != MAGIC[3]) return scan;

				scan.HeaderOk = true;
				scan.ValidLength = HEADER_SIZE;
				while (TryReadRecord(fs, fileLength, out long recordStart, out byte[] body, out bool lengthOk))
				{
					if (!BinaryEventCodec.ValidateCrc(body, body.Length))
					{
						if (TryReadRecord(fs, fileLength, out _, out byte[] next, out bool nextLengthOk) && nextLengthOk && BinaryEventCodec.ValidateCrc(next, next.Length))
							scan.DamagedAt = recordStart;
						break;
					}

					long entryId = BinaryEventCodec.PeekEntryId(body);
					if (scan.FirstEntryId == 0) scan.FirstEntryId = entryId;
					scan.LastEntryId = entryId;
					scan.Count++;
					scan.ValidLength = fs.Position;
				}
			}
			return scan;
		}

		// Reads the next framed record: false at the end or at a length that cannot be framed.
		private static bool TryReadRecord(FileStream fs, long fileLength, out long recordStart, out byte[] body, out bool lengthOk)
		{
			recordStart = fs.Position;
			body = null;
			lengthOk = false;

			byte[] lenBuf = new byte[4];
			if (fs.ReadAtLeast(lenBuf, 4, throwOnEndOfStream: false) < 4) return false;

			int recordLen = BitConverter.ToInt32(lenBuf, 0);
			if (recordLen <= 0 || recordStart + 4 + recordLen > fileLength) return false;

			body = new byte[recordLen];
			if (fs.ReadAtLeast(body, recordLen, throwOnEndOfStream: false) < recordLen) return false;

			lengthOk = true;
			return true;
		}

		internal void FlushAndSeal()
		{
			lock (writeLock)
			{
				if (disposed) throw new ObjectDisposedException(nameof(JournalWriter));
				ThrowIfWriteFailed();

				if (activeEventCount > 0)
				{
					SealAndRollover();
				}
			}
		}

		private void SealAndRollover()
		{
			UpdateFileHeader();
			activeStream.Flush(flushToDisk: true);
			activeStream.Dispose();
			DropTwin(activeFileSequence);

			int nextSequence = activeFileSequence + 1;
			OpenNewFile(nextSequence);
		}

		private void OpenNewFile(int sequence)
		{
			activeFileSequence = sequence;
			activeFirstEntryId = 0;
			activeLastEntryId = 0;
			activeEventCount = 0;

			string path = GetJournalFilePath(sequence);
			activeStream = OpenActiveStream(path, FileMode.Create);

			WriteEmptyHeader();
			RecreateTwin();

			metadata.CurrentFileSequence = sequence;
			// Persist CurrentFileSequence immediately so that any subsequent instance
			// (e.g. a rehydration) can open the correct journal file even if fewer than
			// PERSIST_METADATA_INTERVAL writes have occurred since the last flush.
			metadata.Save();
		}

		private void WriteEmptyHeader()
		{
			byte[] header = new byte[HEADER_SIZE];
			Buffer.BlockCopy(MAGIC, 0, header, 0, 4);
			BitConverter.TryWriteBytes(header.AsSpan(4, 2), FORMAT_VERSION);
			BitConverter.TryWriteBytes(header.AsSpan(6, 4), activeFileSequence);

			activeStream.Write(header, 0, HEADER_SIZE);
			activeStream.Flush(flushToDisk: true);
		}

		private void UpdateFileHeader()
		{
			activeStream.Seek(10, SeekOrigin.Begin);
			byte[] buf = new byte[20];
			int offset = 0;
			BitConverter.TryWriteBytes(buf.AsSpan(offset, 8), activeFirstEntryId); offset += 8;
			BitConverter.TryWriteBytes(buf.AsSpan(offset, 8), activeLastEntryId); offset += 8;
			BitConverter.TryWriteBytes(buf.AsSpan(offset, 4), activeEventCount);
			activeStream.Write(buf, 0, buf.Length);
			activeStream.Seek(0, SeekOrigin.End);
		}

		// Returns true when it had to heal the index entry of the active file. A record torn
		// at the end of the file (the crash shape) is cut off; damage inside the file is not
		// cut, since that would drop the valid records after it: the journal is refused.
		private bool RecoverActiveFile()
		{
			string path = GetJournalFilePath(activeFileSequence);
			FileScan scan = ScanFile(path);
			if (!scan.HeaderOk)
			{
				activeStream.Dispose();
				OpenNewFile(activeFileSequence);
				return false;
			}

			if (scan.DamagedAt >= 0)
			{
				CloseQuietly(activeStream);
				activeStream = null;
				throw new JournalDamagedException(Path.GetFileName(Path.GetDirectoryName(journalDir)) ?? journalDir, path, scan.DamagedAt, scan.LastEntryId);
			}

			activeFirstEntryId = scan.FirstEntryId;
			activeLastEntryId = scan.LastEntryId;
			activeEventCount = scan.Count;
			long lastValidPosition = scan.ValidLength;

			if (activeStream.Length > lastValidPosition)
			{
				activeStream.SetLength(lastValidPosition);
			}

			bool indexHealed = false;

			if (activeEventCount > 0 && activeFirstEntryId > 0)
			{
				// The scan above is ground truth from the actual file bytes: widen the
				// index entry to it. A previously persisted entry can stop short of the
				// real tail (the index is saved periodically, each record is flushed
				// durably), and readers treat LastEntryId as an upper bound of what the
				// file holds -- so a short entry would hide committed records.
				indexHealed = index.WidenOrAddEntry(activeFirstEntryId, activeFileSequence, activeLastEntryId);

				// Fix LastWrittenEntryId if meta.bin was persisted before the crash:
				// activeLastEntryId is ground truth from the actual file bytes.
				if (activeLastEntryId > metadata.LastWrittenEntryId)
					metadata.LastWrittenEntryId = activeLastEntryId;
			}

			activeStream.Seek(0, SeekOrigin.End);

			return indexHealed;
		}

		// Reconciles the loaded sparse index with the sealed journal files on disk.
		//
		// AppendRecord flushes every record durably but the index is only persisted
		// periodically, so the index that comes back from disk can lag the journal in two
		// ways: an entry whose LastEntryId stops short of its file's real tail, and no
		// entry at all for a file that was rolled over after the last index save. Both
		// hide committed records, because every reader uses those entries to decide which
		// files it can skip -- and they hide them silently, since the records themselves
		// are intact on disk. FindFullySkippedFiles has the same dependency in the write
		// direction: it derives a file's entry-id range from its index entry, so a short
		// range can make it judge a file fully elided and delete it.
		//
		// The journal files are the authority; this index is a hint. After Initialize
		// every file present is indexed and every entry covers at least the range its
		// file really holds. Cost is one 32-byte header read per sealed file (same order
		// as ComputeRealTotalEventCount, already paid at open), and a full record scan
		// only for a file whose header was never sealed.
		//
		// Files with a sequence above the active one are left alone: OpenNewFile persists
		// CurrentFileSequence before any record can reach the new file, so such a file
		// can only be a header-only leftover of a lost metadata write.
		private bool ReconcileSealedFilesIntoIndex()
		{
			bool indexHealed = false;

			foreach (string filePath in Directory.GetFiles(journalDir, "journal_*.bin"))
			{
				int sequence = ParseFileSequence(filePath);
				if (sequence <= 0 || sequence >= activeFileSequence) continue;

				if (!TryReadFileEntryIdRange(filePath, out long firstEntryId, out long lastEntryId))
					continue;

				indexHealed |= index.WidenOrAddEntry(firstEntryId, sequence, lastEntryId);
			}

			return indexHealed;
		}

		private static int ParseFileSequence(string filePath)
		{
			string fileName = Path.GetFileNameWithoutExtension(filePath);
			int separator = fileName.LastIndexOf('_');
			if (separator < 0 || separator + 1 >= fileName.Length) return 0;

			return int.TryParse(fileName.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int sequence)
				? sequence
				: 0;
		}

		// Entry-id range a journal file really holds. The header is written when the file
		// is sealed and is exact for a file the writer already closed; a file whose header
		// is still zeroed (the process died before its seal) is scanned record by record.
		// The scan stops at the first invalid length or CRC, the same way the readers do,
		// so the range never claims records that no reader could decode.
		private static bool TryReadFileEntryIdRange(string filePath, out long firstEntryId, out long lastEntryId)
		{
			var header = ReadFileHeader(filePath);
			if (header != null && header.EventCount > 0 && header.FirstEntryId > 0 && header.LastEntryId >= header.FirstEntryId)
			{
				firstEntryId = header.FirstEntryId;
				lastEntryId = header.LastEntryId;
				return true;
			}

			return TryScanFileEntryIdRange(filePath, out firstEntryId, out lastEntryId);
		}

		private static bool TryScanFileEntryIdRange(string filePath, out long firstEntryId, out long lastEntryId)
		{
			firstEntryId = 0;
			lastEntryId = 0;

			using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
			{
				long fileLength = fs.Length;
				if (fileLength < HEADER_SIZE) return false;
				fs.Seek(HEADER_SIZE, SeekOrigin.Begin);

				long position = HEADER_SIZE;
				byte[] lenBuf = new byte[4];

				while (position < fileLength)
				{
					int read = fs.Read(lenBuf, 0, 4);
					if (read < 4) break;
					position += 4;

					int recordLen = BitConverter.ToInt32(lenBuf, 0);
					if (recordLen <= 0 || position + recordLen > fileLength) break;

					byte[] recordBody = new byte[recordLen];
					read = fs.Read(recordBody, 0, recordLen);
					if (read < recordLen) break;
					position += recordLen;

					if (!BinaryEventCodec.ValidateCrc(recordBody, recordLen)) break;

					long entryId = BinaryEventCodec.PeekEntryId(recordBody);
					if (firstEntryId == 0) firstEntryId = entryId;
					lastEntryId = entryId;
				}
			}

			return firstEntryId > 0 && lastEntryId >= firstEntryId;
		}

		// Distill: rewrites the journal files in place keeping only the records that
		// shouldKeep(entryId) accepts. Stage 3: two-phase hot-trim.
		//
		// Phase 1 (LOCK-FREE): for each sealed file (FileNumber < activeFileSequence
		// at snapshot time), it is rewritten to `.new` applying shouldKeep. Sealed
		// files are immutable (nothing is appended to them), so this phase can
		// run without taking writeLock — producers keep doing AppendRecord
		// freely on the active file.
		//
		// Phase 2 (UNDER writeLock): commit of the prepared `.new` files (AtomicReplace
		// + SparseIndex update) and processing of the active file (and of any
		// file that got sealed during phase 1 due to rollover). Short
		// window — it only processes the active file, not the large sealed ones.
		//
		// Returns the list of physically removed EntryIds so the caller can
		// clean auxiliary stores (SkipStore, EventElisionStorage).
		//
		// Guarantee: the caller must ensure that shouldKeep returns true for at
		// least one EntryId of the active file (invariant "the last record is not
		// physically elided"). This class does not validate the invariant; it trusts the caller.
		//
		// Snapshot semantics: shouldKeep captures the skipSet at snapshot time. If
		// reactions mark new events as elided during phases 1/2, those do not enter
		// this Distill (the next one will process them).
		internal List<long> Distill(Func<long, bool> shouldKeep)
		{
			if (shouldKeep == null) throw new ArgumentNullException(nameof(shouldKeep));

			var removed = new List<long>();

			// Phase 0: brief lock for an atomic snapshot of activeFileSequence + the list of sealed files.
			int activeSeqAtStart;
			List<int> sealedFileNumbers;
			lock (writeLock)
			{
				if (disposed) throw new ObjectDisposedException(nameof(JournalWriter));
				ThrowIfWriteFailed();
				activeSeqAtStart = activeFileSequence;
				sealedFileNumbers = index.GetAllEntries()
					.Where(e => e.FileNumber < activeSeqAtStart)
					.Select(e => e.FileNumber)
					.ToList();
			}

			// Phase 1: LOCK-FREE. Prepares `.new` for each sealed file.
			var preparedSealed = new List<PreparedDistilledFile>();
			foreach (var fileNumber in sealedFileNumbers)
			{
				var prepared = PrepareFilteredFile(fileNumber, shouldKeep, removed);
				preparedSealed.Add(prepared);
				TestHookBetweenPhase1Files?.Invoke();
			}

			// Phase 2: lock + commit + process the tail (active + any rollover that occurred in phase 1).
			lock (writeLock)
			{
				if (disposed) throw new ObjectDisposedException(nameof(JournalWriter));
				ThrowIfWriteFailed();

				foreach (var prepared in preparedSealed)
				{
					// Defensive: if the original file is no longer in the index (unlikely
					// without another purger), skip it and clean up the orphan `.new`.
					if (index.GetEntryByFileNumber(prepared.FileNumber) == null)
					{
						string newPath = GetJournalFilePath(prepared.FileNumber) + ".new";
						try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
						continue;
					}
					CommitPreparedFile(prepared, isActive: false);
				}

				// Tail: files with FileNumber >= activeSeqAtStart still in the index.
				// May include the former-active one (if there was a rollover) AND the current active one.
				var tailFileNumbers = index.GetAllEntries()
					.Where(e => e.FileNumber >= activeSeqAtStart)
					.Select(e => e.FileNumber)
					.ToList();

				foreach (var fileNumber in tailFileNumbers)
				{
					bool isActive = fileNumber == activeFileSequence;

					if (isActive && activeStream != null)
					{
						activeStream.Flush(flushToDisk: true);
						activeStream.Dispose();
						activeStream = null;
					}

					var prepared = PrepareFilteredFile(fileNumber, shouldKeep, removed);
					CommitPreparedFile(prepared, isActive);
				}

				// Recompute metadata counts from the physical state after Distill.
				long realCount = ComputeRealTotalEventCount();
				metadata.TotalEventCount = realCount;
				// TotalNonSkippedCount is recomputed by the caller with the new SkipStore.
			}
			return removed;
		}

		// Reads filePath, filters with shouldKeep, writes to filePath.new. Lock-free —
		// the caller must guarantee that filePath is sealed (receives no appends) or that
		// the writeLock is held. The CALLER must call CommitPreparedFile under
		// writeLock to make the replacement effective.
		private PreparedDistilledFile PrepareFilteredFile(int fileNumber, Func<long, bool> shouldKeep, List<long> removed)
		{
			string filePath = GetJournalFilePath(fileNumber);
			string newPath = filePath + ".new";

			if (!File.Exists(filePath))
			{
				return new PreparedDistilledFile { FileNumber = fileNumber, ResultsInEmpty = true };
			}

			// Clean up any orphan .new from a previous incomplete Distill.
			try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }

			int survivorCount = 0;
			long newFirstEntryId = 0;
			long newLastEntryId = 0;

			using (var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 262144, FileOptions.SequentialScan))
			using (var output = new FileStream(newPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144))
			{
				byte[] header = new byte[HEADER_SIZE];
				Buffer.BlockCopy(MAGIC, 0, header, 0, 4);
				BitConverter.TryWriteBytes(header.AsSpan(4, 2), FORMAT_VERSION);
				BitConverter.TryWriteBytes(header.AsSpan(6, 4), fileNumber);
				output.Write(header, 0, HEADER_SIZE);

				if (input.Length > HEADER_SIZE)
				{
					input.Seek(HEADER_SIZE, SeekOrigin.Begin);
					byte[] lenBuf = new byte[4];
					while (input.Position < input.Length)
					{
						int read = input.Read(lenBuf, 0, 4);
						if (read < 4) break;

						int bodyLen = BitConverter.ToInt32(lenBuf, 0);
						if (bodyLen <= 0 || input.Position + bodyLen > input.Length) break;

						byte[] body = new byte[bodyLen];
						read = input.Read(body, 0, bodyLen);
						if (read < bodyLen) break;

						if (!BinaryEventCodec.ValidateCrc(body, bodyLen)) break;

						long entryId = BinaryEventCodec.PeekEntryId(body);
						if (shouldKeep(entryId))
						{
							output.Write(lenBuf, 0, 4);
							output.Write(body, 0, bodyLen);
							if (survivorCount == 0) newFirstEntryId = entryId;
							newLastEntryId = entryId;
							survivorCount++;
						}
						else
						{
							removed.Add(entryId);
						}
					}
				}

				if (survivorCount > 0)
				{
					output.Seek(10, SeekOrigin.Begin);
					byte[] hdr = new byte[20];
					int offset = 0;
					BitConverter.TryWriteBytes(hdr.AsSpan(offset, 8), newFirstEntryId); offset += 8;
					BitConverter.TryWriteBytes(hdr.AsSpan(offset, 8), newLastEntryId); offset += 8;
					BitConverter.TryWriteBytes(hdr.AsSpan(offset, 4), survivorCount);
					output.Write(hdr, 0, 20);
				}
				output.Flush(flushToDisk: true);
			}

			if (survivorCount == 0)
			{
				try { File.Delete(newPath); } catch { }
				return new PreparedDistilledFile { FileNumber = fileNumber, ResultsInEmpty = true };
			}

			return new PreparedDistilledFile
			{
				FileNumber = fileNumber,
				ResultsInEmpty = false,
				NewFirstEntryId = newFirstEntryId,
				NewLastEntryId = newLastEntryId,
				NewEventCount = survivorCount
			};
		}

		// Commit of the prepared replacement. Must run under writeLock.
		// For the active file: the caller must have closed activeStream BEFORE.
		private void CommitPreparedFile(PreparedDistilledFile prepared, bool isActive)
		{
			string filePath = GetJournalFilePath(prepared.FileNumber);
			string newPath = filePath + ".new";

			if (prepared.ResultsInEmpty)
			{
				try { if (File.Exists(newPath)) File.Delete(newPath); } catch { }
				if (File.Exists(filePath)) File.Delete(filePath);
				index.RemoveByFileNumber(prepared.FileNumber);

				if (isActive)
				{
					// Defensive case: if the active file ended up empty (should not happen under
					// the caller's invariant), reopen a new file with a clean header.
					OpenNewFile(activeFileSequence);
				}
			}
			else
			{
				if (!File.Exists(filePath))
				{
					// Defensive: if the original was deleted between prepare and commit, move .new.
					File.Move(newPath, filePath);
				}
				else
				{
					atomicOp.AtomicReplace(newPath, filePath);
				}

				// Update SparseIndex: remove the old entry, add a new one with updated first/last.
				// The index ordering is preserved because the per-file ranges remain
				// disjoint and monotonic (Distill only shrinks ranges, it does not interleave them).
				index.RemoveByFileNumber(prepared.FileNumber);
				index.AddEntry(prepared.NewFirstEntryId, prepared.FileNumber, prepared.NewLastEntryId);

				if (isActive)
				{
					activeStream = OpenActiveStream(filePath, FileMode.Open);
					activeStream.Seek(0, SeekOrigin.End);
					activeFirstEntryId = prepared.NewFirstEntryId;
					activeLastEntryId = prepared.NewLastEntryId;
					activeEventCount = prepared.NewEventCount;
					RecreateTwin();
				}
			}
		}

		// Test seam: invoked between the processing of each sealed file in phase 1
		// (lock-free). Tests use it to stall phase 1 and verify that producers
		// can do AppendRecord concurrently. Production never sets it.
		internal Action TestHookBetweenPhase1Files;

		// Computes the exact total event count by reading the EventCount field from every
		// sealed file header (32 bytes per file, no record scanning) plus the in-memory
		// activeEventCount for the open file. This is O(N_files * 32 bytes) — fast even for
		// thousands of files — and is the ground truth that is immune to meta.bin staleness.
		internal long ComputeRealTotalEventCount()
		{
			long total = 0;
			var allEntries = index.GetAllEntries();

			foreach (var entry in allEntries)
			{
				if (entry.FileNumber == activeFileSequence)
				{
					total += activeEventCount;
				}
				else
				{
					string path = GetJournalFilePath(entry.FileNumber);
					var header = ReadFileHeader(path);
					if (header != null) total += header.EventCount;
				}
			}

			return total;
		}

		internal string GetJournalFilePath(int sequence)
		{
			return Path.Combine(journalDir, $"journal_{sequence:D6}.bin");
		}

		internal static JournalFileHeader ReadFileHeader(string filePath)
		{
			if (filePath == null) throw new ArgumentNullException(nameof(filePath));
			if (!File.Exists(filePath)) return null;

			byte[] header = new byte[HEADER_SIZE];
			using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
			{
				if (fs.Read(header, 0, HEADER_SIZE) < HEADER_SIZE) return null;
			}

			if (header[0] != MAGIC[0] || header[1] != MAGIC[1] || header[2] != MAGIC[2] || header[3] != MAGIC[3])
				return null;

			return new JournalFileHeader
			{
				Version = BitConverter.ToUInt16(header, 4),
				FileSequence = BitConverter.ToInt32(header, 6),
				FirstEntryId = BitConverter.ToInt64(header, 10),
				LastEntryId = BitConverter.ToInt64(header, 18),
				EventCount = BitConverter.ToInt32(header, 26)
			};
		}

		// The writer is released deterministically by its owner (the storage, at the
		// actor's GracefulExit): the active file is sealed and the handle closed before
		// that call returns. The finalizer is only a safety net for a writer that was
		// never released, and it performs no I/O: it runs on the GC thread, at a moment
		// of the host's choosing, possibly after the host removed the journal folder and
		// possibly after the stream it would write through was itself finalized. A
		// header it does not seal is exactly the crash shape RecoverActiveFile heals on
		// the next open, so leaving it unsealed loses nothing.
		~JournalWriter()
		{
			Dispose(disposing: false);
		}

		public void Dispose()
		{
			Dispose(disposing: true);
			GC.SuppressFinalize(this);
		}

		private void Dispose(bool disposing)
		{
			if (!disposing)
			{
				disposed = true;
				return;
			}

			lock (writeLock)
			{
				if (disposed) return;
				disposed = true;

				if (activeStream != null)
				{
					// After a failed write the header is not sealed: the counts it would
					// carry are this writer's, and the tail they describe is the one the
					// failure left. An unsealed header is the crash shape the next open heals.
					if (writeFailure != null)
					{
						CloseActiveStreamWithoutWriting();
						return;
					}

					if (activeEventCount > 0)
						UpdateFileHeader();
					activeStream.Flush(flushToDisk: true);
					activeStream.Dispose();
					activeStream = null;
				}
				CloseQuietly(twinStream);
				twinStream = null;
			}
		}

		// Lets go of the journal the way a crash would: the handle is closed and nothing
		// more is written -- no sealed header, no flush. The owner calls it when the actor
		// stops serving after a failed write, so that what the actor's memory got ahead of
		// can never reach the file, and a rebuild opens the journal through the same
		// recovery a restart uses. Idempotent, and a no-op after Dispose.
		internal void Abandon()
		{
			lock (writeLock)
			{
				if (disposed) return;
				disposed = true;
				CloseActiveStreamWithoutWriting();
			}
		}

		private void CloseActiveStreamWithoutWriting()
		{
			CloseQuietly(twinStream);
			twinStream = null;

			FileStream stream = activeStream;
			activeStream = null;
			if (stream == null) return;

			try
			{
				stream.Dispose();
			}
			catch (Exception)
			{
				// Unbuffered, so closing has nothing of ours to write; a store that fails
				// even to close the handle leaves the same tail behind.
			}
		}
	}

	internal sealed class JournalFileHeader
	{
		internal ushort Version { get; set; }
		internal int FileSequence { get; set; }
		internal long FirstEntryId { get; set; }
		internal long LastEntryId { get; set; }
		internal int EventCount { get; set; }
	}

	// Result of Distill's phase 1 (PrepareFilteredFile): describes what the
	// phase 2 commit (CommitPreparedFile) must do with the file. ResultsInEmpty
	// implies deletion of the original (all records were filtered out); otherwise
	// the .new already has the survivors written and only the AtomicReplace remains.
	internal sealed class PreparedDistilledFile
	{
		internal int FileNumber;
		internal bool ResultsInEmpty;
		internal long NewFirstEntryId;
		internal long NewLastEntryId;
		internal int NewEventCount;
	}
}
