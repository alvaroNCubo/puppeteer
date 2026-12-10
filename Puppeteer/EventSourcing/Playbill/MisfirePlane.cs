using System;
using System.Collections.Generic;
using Puppeteer.EventSourcing.DB;

namespace Puppeteer.EventSourcing.Playbill
{
	// The durable half of the misfire plane: the runtime's verdicts on verbs that
	// were enacted and then failed, held as a Playbill under a schema name the
	// engine reserves.
	//
	// A Playbill rather than a store of its own, because the two answer the same
	// shape of question -- "what else is known about the entry at this id" -- and
	// need the same storage to answer it in: the actor's own database or directory,
	// keyed by EntryId, partitioned per actor. A parallel store would duplicate four
	// backends to hold a narrower version of the same record.
	//
	// What separates this schema from an author's is only who writes it. An author's
	// records what the presentation knew when the verb was invoked; this one records
	// what the runtime observed when it failed. Both are evidence ABOUT an entry,
	// which is exactly why neither belongs inside it: the journal holds what the
	// actor could have uttered in its own voice, and a verdict is not such an
	// utterance -- it is the runtime speaking about the actor.
	internal sealed class MisfirePlane
	{
		private readonly Playbill playbill;
		private readonly IPuppeteerLogger logger;
		private readonly string actorName;
		private readonly string declarations;

		internal MisfirePlane(DatabaseType dbType, string connectionString, string actorName, IPuppeteerLogger logger)
		{
			ArgumentNullException.ThrowIfNull(connectionString);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorName);
			ArgumentNullException.ThrowIfNull(logger);

			this.logger = logger;
			this.actorName = actorName;
			this.declarations = BuildDeclarations();

			// The Playbill runs the backend-orthogonal pre-parser itself, so the raw
			// connection string is what it expects -- engine-level keys included.
			this.playbill = new Playbill(dbType, connectionString, actorName, logger);
			this.playbill.RegisterReservedSchema(Playbill.MisfireSchemaName, this.declarations);
		}

		// EntryId is the record's key, so it is not one of the fields. Neither is the
		// actor name: a playbill belongs to one actor by construction.
		private static string BuildDeclarations()
		{
			var builder = new PlaybillSchemaBuilder();
			builder.Required<DateTime>("occurredAt");
			builder.Required<string>("exceptionType");
			builder.Required<string>("message");
			builder.Required<string>("commandErrorLine");
			builder.Required<string>("stackTrace");
			return builder.BuildDeclarations();
		}

		// Recording a verdict must never fail the command that produced it: the caller
		// already holds the exception, and losing the forensic copy is the lesser harm
		// next to turning a domain failure into a storage failure. The plane is
		// best-effort at the crash boundary anyway -- it is written after the exclusive
		// section, not in the same durable step as the entry -- so a swallowed write is
		// the same kind of gap the design already declares.
		internal void Record(Misfire misfire)
		{
			ArgumentNullException.ThrowIfNull(misfire);

			try
			{
				// Write-if-absent. The plane holds what the live run observed at an entry,
				// once: replay never writes here, and a verdict that reaches a replica
				// twice over its channel must not throw on the second arrival (a playbill
				// record is unique per EntryId). A verdict already held is never
				// overwritten -- what a later run would put here is judged against it
				// instead (ActorHandler.JudgeAgainstTheRecord).
				if (playbill.ReadRecord(misfire.EntryId) != null) return;

				var values = new Parameters(declarations);
				values["occurredAt", typeof(DateTime)] = misfire.OccurredAt;
				values["exceptionType", typeof(string)] = misfire.ExceptionType;
				values["message", typeof(string)] = misfire.Message;
				values["commandErrorLine", typeof(string)] = misfire.CommandErrorLine;
				values["stackTrace", typeof(string)] = misfire.StackTrace;

				playbill.WriteReservedRecord(misfire.EntryId, Playbill.MisfireSchemaName, values);
			}
			catch (Exception e)
			{
				logger.Error(
					$"Failed to record the misfire verdict for EntryId={misfire.EntryId}. The journal entry and the propagated exception are unaffected.",
					e);
			}
		}

		internal bool TryRead(long entryId, out Misfire misfire)
		{
			misfire = null;
			if (entryId <= 0) return false;

			var record = playbill.ReadRecord(entryId);
			// The entry may carry an author's playbill record instead. That is not this
			// plane's record, and answering with it would be worse than answering
			// nothing.
			if (record == null || !Playbill.IsReservedSchemaName(record.Value.SchemaName)) return false;

			misfire = Rebuild(entryId, playbill.ReadRecordAsParameters(entryId));
			return true;
		}

		// The entries the plane holds a verdict for, in one read. A replay asks "does the
		// record say this act failed" once per entry it re-executes, and answering each
		// time from the store would put a store read on the hot path of every entry that
		// succeeds; the ids are small and read once, the full verdict only when needed.
		internal void CollectEntryIds(HashSet<long> result)
		{
			ArgumentNullException.ThrowIfNull(result);

			foreach (var (entryId, _) in playbill.ReadRecordsForSchema(Playbill.MisfireSchemaName))
			{
				result.Add(entryId);
			}
		}

		internal void ReadAfter(long afterEntryId, List<Misfire> result)
		{
			ArgumentNullException.ThrowIfNull(result);

			var selected = new List<long>();
			foreach (var (entryId, _) in playbill.ReadRecordsForSchema(Playbill.MisfireSchemaName))
			{
				if (entryId > afterEntryId) selected.Add(entryId);
			}

			selected.Sort();
			foreach (long entryId in selected)
			{
				result.Add(Rebuild(entryId, playbill.ReadRecordAsParameters(entryId)));
			}
		}

		private Misfire Rebuild(long entryId, Parameters values)
		{
			return new Misfire(
				actorName,
				entryId,
				ValueOf<DateTime>(values, "occurredAt"),
				ValueOf<string>(values, "exceptionType"),
				ValueOf<string>(values, "message"),
				ValueOf<string>(values, "commandErrorLine"),
				ValueOf<string>(values, "stackTrace"));
		}

		private static T ValueOf<T>(Parameters values, string name)
		{
			foreach (Parameter parameter in values)
			{
				if (string.Equals(parameter.Name, name, StringComparison.Ordinal)) return parameter.GetValue<T>();
			}

			throw new LanguageException($"The misfire record does not carry the field '{name}'.");
		}
	}
}
