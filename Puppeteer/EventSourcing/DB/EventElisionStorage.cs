using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing.DB
{
	internal abstract class EventElisionStorage
	{
		protected readonly string ConnectionString;
		protected readonly IActorEventJournalClient EventJournalClient;

		// Named after the actor, exactly as the journal table is: a database may host
		// many actors and this table is keyed by DiaryId - that actor's OWN EntryId,
		// which restarts at 1 in each journal - with no actor column to tell two apart.
		// See DiaryStorage for the invariant this protects.
		protected readonly string EventElisionTable;
		protected readonly string EventElisionBufferTable;
		// The keys' lasts of Many().ExceptLast() (see MarkSupersededByLast).
		protected readonly string EventElisionLastTable;

		protected EventElisionStorage(IActorEventJournalClient eventJournalClient, string connectionString)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);
			ArgumentNullException.ThrowIfNull(eventJournalClient);

			this.EventJournalClient = eventJournalClient;
			this.ConnectionString = connectionString;

			this.EventElisionTable = StorageActorName.TableFor(eventJournalClient.ActorName, "EventElision");
			this.EventElisionBufferTable = StorageActorName.TableFor(eventJournalClient.ActorName, "EventElisionBuffer");
			this.EventElisionLastTable = StorageActorName.TableFor(eventJournalClient.ActorName, "EventElisionLast");
		}
		protected internal abstract bool IsEventElided(long dairyId);
		protected internal abstract Task<bool> IsEventElidedAsync(long dairyId);
		protected internal abstract void MarkEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp);
		protected internal abstract Task MarkEventsAsElidedCoreAsync(long[] dairyIds, int reactionId, DateTime timestamp);

		// Every marker this store records passes here, so the elision generation counts
		// them all whatever the backend and whoever marks.
		protected internal void MarkEventsAsElided(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			MarkEventsAsElidedCore(dairyIds, reactionId, timestamp);
			NoteEventsElided();
		}

		protected internal async Task MarkEventsAsElidedAsync(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			await MarkEventsAsElidedCoreAsync(dairyIds, reactionId, timestamp).ConfigureAwait(false);
			NoteEventsElided();
		}

		// A marker that replay recomputes from the journal: the entries it names are
		// already durable, and replaying them emits the same marker again. Losing it in
		// a crash costs one more replay of those entries, never a wrong state, so a
		// backend may record it without the durability MarkEventsAsElided promises.
		// The default records it durably.
		protected internal void MarkRecomputableEventsAsElided(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			MarkRecomputableEventsAsElidedCore(dairyIds, reactionId, timestamp);
			NoteEventsElided();
		}

		protected internal virtual void MarkRecomputableEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			MarkEventsAsElidedCore(dairyIds, reactionId, timestamp);
		}

		// Whether a Distill has anything to remove. The generation grows with every marker
		// recorded through this instance, including the ones a backend writes inside a
		// checkpoint transaction (see NoteEventsElided's callers). A Distill captures it when
		// it starts and records it when it ends, so a marker that lands while it runs keeps
		// the store dirty. Before the first Distill of this instance the state is unknown
		// (distilledGeneration starts below any generation), so the first Distill after a
		// start or a rehydration always runs.
		//
		// A Distill never removes the journal's last entry; an elided last entry waits for
		// a later Distill once newer entries exist. pendingTailEntryId remembers it, so the
		// store reads dirty again as soon as the journal grows past it.
		//
		// The count is per instance: a marker another process writes into a shared store
		// is not seen here. A host whose reactions run elsewhere forces the run
		// (DistillCommand.EvenIfNothingElided).
		private long elisionGeneration;
		private long distilledGeneration = -1;
		private long pendingTailEntryId;

		internal long ElisionGeneration => Interlocked.Read(ref elisionGeneration);

		internal void NoteEventsElided()
		{
			Interlocked.Increment(ref elisionGeneration);
		}

		internal void RecordDistilled(long generationAtStart, long pendingTail)
		{
			if (generationAtStart < 0) throw new ArgumentOutOfRangeException(nameof(generationAtStart));
			if (pendingTail < 0) throw new ArgumentOutOfRangeException(nameof(pendingTail));

			Interlocked.Exchange(ref pendingTailEntryId, pendingTail);
			Interlocked.Exchange(ref distilledGeneration, generationAtStart);
		}

		internal bool NothingToDistill(long currentEntryId)
		{
			if (Interlocked.Read(ref elisionGeneration) != Interlocked.Read(ref distilledGeneration)) return false;

			long pendingTail = Interlocked.Read(ref pendingTailEntryId);
			return pendingTail == 0 || currentEntryId <= pendingTail;
		}

		// Many().ExceptLast(). One mark per bucket (reactionId, key) and pass: the
		// members the pass saw superseded are elided, and its latest member is recorded as
		// the key's LAST. A last is not elided: replay still reads it. What retires it is a
		// later last of the same key, so the store keeps, per (reactionId, key), only the
		// greatest last it has seen and elides every other one. Max is commutative, so the
		// marks resolve the same in any order, and re-applying one (a pass re-read after a
		// crash) changes nothing. Nothing about a key lives in the Reaction between passes:
		// a key that goes quiet costs one row here and holds no cursor back.
		//
		// The mark is atomic: its superseded members, its last, and the retirement of the
		// key's previous last are durable together or not at all.
		//
		// Like every marker, it counts for Distill (see NoteEventsElided).
		protected internal void MarkSupersededByLast(int reactionId, string key, long last, long[] superseded, DateTime timestamp)
		{
			MarkSupersededByLastCore(reactionId, key, last, superseded, timestamp);
			NoteEventsElided();
		}

		protected internal abstract void MarkSupersededByLastCore(int reactionId, string key, long last, long[] superseded, DateTime timestamp);

		// The key's current last, or 0 if the key has none yet.
		protected internal abstract long ReadLast(int reactionId, string key);

		// A key's identity in the stores: the SHA-256 of its text. A last then costs a fixed
		// size wherever it is kept, whatever the values its key carries, and two keys share a
		// last only if their texts are equal.
		protected static byte[] KeyHash(string key)
		{
			ArgumentNullException.ThrowIfNull(key);
			return SHA256.HashData(Encoding.UTF8.GetBytes(key));
		}

		protected static void ValidateSupersededByLast(int reactionId, string key, long last, long[] superseded)
		{
			ArgumentNullException.ThrowIfNull(key);
			ArgumentNullException.ThrowIfNull(superseded);
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			if (last <= 0) throw new LanguageException($"The last entry {last} of key '{key}' must be greater than zero.");
			foreach (long id in superseded)
			{
				if (id <= 0 || id >= last)
					throw new LanguageException($"Entry {id} cannot be superseded by entry {last}: a superseded entry precedes the last one of its key.");
			}
		}

		protected internal abstract void GetElidedEventsByReaction(int reactionId, List<long> result);
		protected internal abstract Task GetElidedEventsByReactionAsync(int reactionId, List<long> result);
		protected internal abstract void GetElidedEventsInRange(long fromDairyId, long toDairyId, HashSet<long> result);
		protected internal abstract Task GetElidedEventsInRangeAsync(long fromDairyId, long toDairyId, HashSet<long> result);

		// Paper 5 / Materialize v2 — Fase 3. Wire verb (d) DameElidedRange.
		// Reads elision markers in the range [fromDairyId, toDairyId] inclusive,
		// ordered by (Timestamp, DiaryId) — the temporal marking order
		// comes from EventElision.Timestamp with DiaryId as a deterministic tie-break.
		// No new table and no MarkingOrder autoincrement (decision signed
		// 2026-05-13 PM: "do not create new concepts").
		protected internal virtual void ReadElisionMarkersInRange(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			throw new NotImplementedException($"{GetType().Name} has not adopted ReadElisionMarkersInRange yet (Materialize v2 Fase 3).");
		}

		protected internal virtual Task ReadElisionMarkersInRangeAsync(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			throw new NotImplementedException($"{GetType().Name} has not adopted ReadElisionMarkersInRangeAsync yet (Materialize v2 Fase 3).");
		}
	}
}
