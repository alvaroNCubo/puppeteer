using MySql.Data.MySqlClient;
using Puppeteer;
using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing.DB
{
	internal class DiaryStorageMySQL : DiaryStorage
	{
		// Set once the pre-existing diary's bare tables have been considered, so the
		// adoption stays off the rehydration path (CreateDiary re-runs on every replay).
		private bool legacyGlobalTablesAdopted;

		private readonly string mySqlWriteScriptCommand;
		private readonly string mySqlWriteDefineCommand;
		private readonly string mySqlWriteInvocationCommand;
		// Phase 6 of the Action refactor: dropped mySqlWriteActionCommand and
		// mySqlWriteNewActionCommand. The
		// post-refactor write API is WriteScriptEntry / WriteDefineEntry /
		// WriteInvocationEntry / WriteDefineWithFirstInvocation.

		// Requires AllowMultipleStatements = true in the MySQL connection string: "Server=...;Database=...;AllowMultipleStatements=true;..."
		internal DiaryStorageMySQL(IActorEventJournalClient eventJournalClient, string connectionString) : base(eventJournalClient, connectionString)
		{
			StorageActorName.ValidateSqlIdentifier(Name, "MySQL");

			mySqlWriteScriptCommand = $"insert into `{Name}` (id, OccurredAt, Script) values (@id, @OccurredAt, @Script)";

			// Define rows: script = canonical sentence, action = actionId,
			// arguments = NULL. The first invocation lives in a separate
			// Invocation row.
			mySqlWriteDefineCommand = $"INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@EntryId, @OccurredAt, @DefineStatementText, @ActionID, NULL)";

			// Invocation rows: script = NULL, action = actionId, arguments = args.
			mySqlWriteInvocationCommand = $"INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@EntryId, @OccurredAt, NULL, @ActionID, @Arguments)";

			eventElisionStorage = new EventElisionStorageMySQL(eventJournalClient, connectionString);
			eventMaterializationStorage = new EventMaterializationStorageMySQL(eventJournalClient, connectionString);
			materializationCheckpointStorage = new MaterializationCheckpointStorageMySQL(eventJournalClient, connectionString);
		}

		// A diary written before the tables beside the journal were named after the actor
		// carries them under their bare names. Creating the per-actor tables empty would
		// leave every Reaction with a zero cursor and replay the whole journal - for a
		// reaction with an emit Action, re-emitting the entire history. So the first start
		// against a PRE-EXISTING diary adopts what the bare tables hold.
		//
		// Two guards keep the adoption from inventing history. It runs only when the
		// journal table already existed - a brand-new actor joining a database other actors
		// already use must start at zero, not inherit their cursors - and only into a
		// per-actor table that is still empty, so it can never run twice or overwrite live
		// rows.
		//
		// What is copied, and why the rest is not:
		//  - The DiaryId-keyed tables are filtered through THIS actor's journal, so a row is
		//    adopted only when the actor owns the entry it points at. In the ordinary
		//    one-actor database that is exact.
		//  - The reaction registry and the destination registry cannot be attributed at all
		//    - that missing attribution is the defect being fixed - so they are copied
		//    whole. Where the database held one actor that is exact; where two actors had
		//    already collapsed onto a shared cursor, both inherit that cursor, which for the
		//    actor that never ran is where it already stood.
		//  - The staging buffers hold nothing between operations.
		//  - Follower is left alone: its rows are read through a column its own legacy
		//    provisioning did not name the same way, so an automatic copy would be a guess.
		//    A follower that resumes from zero re-reads the journal and catches up.
		private void AdoptLegacyGlobalTables()
		{
			if (legacyGlobalTablesAdopted) return;
			legacyGlobalTablesAdopted = true;

			(string Legacy, string PerActor, string Columns, bool JournalFiltered)[] adoptions =
			{
				("Reaction", ReactionTable, "Id, Reaction", false),
				("ReactionCheckpoint", ReactionCheckpointTable, "ReactionId, Pattern, DiaryId, ConfirmedDiaryId", false),
				("ReactionFrontier", ReactionFrontierTable, "ReactionId, HighWater, ClosedFrontier", false),
				("MaterializationCheckpoint", StorageActorName.TableFor(Name, "MaterializationCheckpoint"),
					"Destination, RegisteredAtEntryId, LastConfirmedEntryId, RegisteredAt, ConfirmedAt", false),
				("EventElision", EventElisionTable, "DiaryId, ReactionId, Timestamp", true),
				("EventMaterialization", StorageActorName.TableFor(Name, "EventMaterialization"),
					"DiaryId, ReactionId, Destination, Timestamp", true),
			};

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();

				foreach (var adoption in adoptions)
				{
					if (!TableExists(connection, adoption.Legacy)) continue;
					if (!TableIsEmpty(connection, adoption.PerActor)) continue;

					// No column of these tables shares a name with a journal column, so the
					// filtered copy needs no aliasing.
					string copy = adoption.JournalFiltered
						? $"INSERT INTO `{adoption.PerActor}` ({adoption.Columns}) SELECT {adoption.Columns} " +
						  $"FROM `{adoption.Legacy}` src INNER JOIN `{Name}` j ON j.id = src.DiaryId"
						: $"INSERT INTO `{adoption.PerActor}` ({adoption.Columns}) SELECT {adoption.Columns} FROM `{adoption.Legacy}`";

					using (MySqlCommand command = new MySqlCommand(copy, connection))
					{
						command.ExecuteNonQuery();
					}
				}
			}
		}

		private static bool TableExists(MySqlConnection connection, string tableName)
		{
			using (MySqlCommand command = new MySqlCommand(
				"SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @TableName", connection))
			{
				command.Parameters.AddWithValue("@TableName", tableName);
				return Convert.ToInt64(command.ExecuteScalar()) > 0;
			}
		}

		private static bool TableIsEmpty(MySqlConnection connection, string tableName)
		{
			using (MySqlCommand command = new MySqlCommand($"SELECT COUNT(*) FROM (SELECT 1 FROM `{tableName}` LIMIT 1) probe", connection))
			{
				return Convert.ToInt64(command.ExecuteScalar()) == 0;
			}
		}

		private async Task<bool> CreateDiaryAsync(String diaryName)
		{
			StringBuilder statement = new StringBuilder();
			bool created = false;

			statement
				.Append("SELECT count(TABLE_NAME) alreadyexists FROM information_schema.TABLES WHERE TABLE_NAME = ")
				.Append('\'').Append(diaryName).Append('\'')
				.Append(" AND TABLE_SCHEMA in (SELECT DATABASE());");

			statement
				.Append("create table IF NOT EXISTS `").Append(diaryName).Append('`')
				.Append('(')
				.Append("	id BIGINT NOT NULL,")
				.Append("	OccurredAt DATETIME(3) NOT NULL,")
				.Append("	Script TEXT NULL,")
				.Append("	Action INT NULL,")
				.Append("	Arguments TEXT NULL,")
				.Append("	Skip TINYINT(1) NOT NULL DEFAULT 0,")
				.Append("	PRIMARY KEY (id)")
				.Append(") ENGINE=InnoDB CHARSET=utf8;");

			// Phase 6 of the Action refactor: dropped CREATE TABLE _ACTION.
			// Action definitions live in the journal as Define records.

			statement.Append($@"
				create table IF NOT EXISTS `{FollowerTable}`
				(
					FollowerId INT NOT NULL,
					DiaryId BIGINT NOT NULL,
					Description VARCHAR(45) NULL,
					PRIMARY KEY (FollowerId)
				) ENGINE=InnoDB CHARSET=utf8;
			");

			statement.Append($@"
				CREATE TABLE IF NOT EXISTS `{ReactionTable}` (
					Id INT NOT NULL AUTO_INCREMENT,
					Reaction TEXT NOT NULL,
					ReactionHash BINARY(32) GENERATED ALWAYS AS (UNHEX(SHA2(Reaction, 256))) STORED,
					PRIMARY KEY (Id),
					UNIQUE KEY UQ_Reaction_ReactionHash (ReactionHash)
				) ENGINE=InnoDB CHARSET=utf8;"
			);

			statement
				.Append($@"CREATE TABLE IF NOT EXISTS `{ReactionCheckpointTable}` (
					ReactionId INT NOT NULL,
					Pattern INT NOT NULL,
					DiaryId BIGINT NOT NULL DEFAULT 0,
					ConfirmedDiaryId BIGINT NOT NULL DEFAULT 0,
					PRIMARY KEY (ReactionId, Pattern)
				) ENGINE=InnoDB CHARSET=utf8;");

			// Resume optimization (checkpoint redesign, step 2): two global cursors per
			// reaction (read-front + closed-frontier) for coverage resume.
			statement
				.Append($@"CREATE TABLE IF NOT EXISTS `{ReactionFrontierTable}` (
					ReactionId INT NOT NULL,
					HighWater BIGINT NOT NULL DEFAULT 0,
					ClosedFrontier BIGINT NOT NULL DEFAULT 0,
					PRIMARY KEY (ReactionId)
				) ENGINE=InnoDB CHARSET=utf8;");

			string sql = statement.ToString();
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				await connection.OpenAsync();
				using (MySqlCommand command = new MySqlCommand(sql, connection))
				using (DbDataReader reader = await command.ExecuteReaderAsync())
				{
					await reader.ReadAsync();
					created = reader.GetInt32(0) == 0;

					await reader.CloseAsync();
				}
				await connection.CloseAsync();
			}

			if (!created) AdoptLegacyGlobalTables();

			return created;
		}

		private bool CreateDiary(String diaryName)
		{
			StringBuilder statement = new StringBuilder();
			bool created = false;

			statement
				.Append("SELECT count(TABLE_NAME) alreadyexists FROM information_schema.TABLES WHERE TABLE_NAME = ")
				.Append('\'').Append(diaryName).Append('\'')
				.Append(" AND TABLE_SCHEMA in (SELECT DATABASE());");

			statement
				.Append("create table IF NOT EXISTS `").Append(diaryName).Append('`')
				.Append('(')
				.Append("	id BIGINT NOT NULL,")
				.Append("	OccurredAt DATETIME(3) NOT NULL,")
				.Append("	Script TEXT NULL,")
				.Append("	Action INT NULL,")
				.Append("	Arguments TEXT NULL,")
				.Append("	Skip TINYINT(1) NOT NULL DEFAULT 0,")
				.Append("	PRIMARY KEY (id)")
				.Append(")	ENGINE=InnoDB CHARSET=utf8;");

			// Schema validation: if the actor's table already existed with an
			// old schema (pre-rename), CREATE TABLE IF NOT EXISTS is a
			// no-op and the next SELECT with d.OccurredAt / d.Action /
			// d.Arguments throws MySqlException 'Unknown column ...' that the
			// RehydrateFromEvent catch silenced with Console.WriteLine,
			// leaving the actor with CurrentEntryId=0 and an apparently
			// empty journal. Here we
			// inspect the real columns and throw immediately with the
			// actionable ALTER TABLE.

			// Phase 6 of the Action refactor: dropped CREATE TABLE _ACTION.
			// Action definitions live in the journal as Define records.

			statement.Append($@"
				create table IF NOT EXISTS `{FollowerTable}`
				(
					FollowerId INT NOT NULL,
					DiaryId BIGINT NOT NULL,
					Description VARCHAR(45) NULL,
					PRIMARY KEY (FollowerId)
				) ENGINE=InnoDB CHARSET=utf8;
			");

			statement.Append($@"
				CREATE TABLE IF NOT EXISTS `{ReactionTable}` (
					Id INT NOT NULL AUTO_INCREMENT,
					Reaction TEXT NOT NULL,
					ReactionHash BINARY(32) GENERATED ALWAYS AS (UNHEX(SHA2(Reaction, 256))) STORED,
					PRIMARY KEY (Id),
					UNIQUE KEY UQ_Reaction_ReactionHash (ReactionHash)
				) ENGINE=InnoDB CHARSET=utf8;"
			);

			statement.Append($@"
				CREATE TABLE IF NOT EXISTS `{ReactionCheckpointTable}` (
					ReactionId INT NOT NULL,
					Pattern INT NOT NULL,
					DiaryId BIGINT NOT NULL DEFAULT 0,
					ConfirmedDiaryId BIGINT NOT NULL DEFAULT 0,
					PRIMARY KEY (ReactionId, Pattern)
				) ENGINE=InnoDB CHARSET=utf8;"
			);

			// Resume optimization (checkpoint redesign, step 2): two global cursors per reaction.
			statement.Append($@"
				CREATE TABLE IF NOT EXISTS `{ReactionFrontierTable}` (
					ReactionId INT NOT NULL,
					HighWater BIGINT NOT NULL DEFAULT 0,
					ClosedFrontier BIGINT NOT NULL DEFAULT 0,
					PRIMARY KEY (ReactionId)
				) ENGINE=InnoDB CHARSET=utf8;"
			);

			string sql = statement.ToString();
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					using (DbDataReader reader = command.ExecuteReader())
					{
						reader.Read();
						created = reader.GetInt32(0) == 0;

						reader.Close();
					}
				}
				finally
				{
					connection.Close();
				}
			}

			if (!created)
			{
				ValidateExistingSchemaOrThrow(diaryName);
				AdoptLegacyGlobalTables();
			}

			return created;
		}

		// Inspects `information_schema.COLUMNS` to detect pre-existing actor
		// tables with the older legacy schema (FechaHora,
		// NOT NULL Ip/User/Script, without Action/Arguments). If a mismatch is found,
		// throw LanguageException with the ALTER TABLE script ready to run.
		// Called only when created==false (the table already existed).
		private void ValidateExistingSchemaOrThrow(string tableName)
		{
			var columns = new Dictionary<string, (string DataType, string IsNullable)>(StringComparer.OrdinalIgnoreCase);
			string sql = $@"
				SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE
				FROM information_schema.COLUMNS
				WHERE TABLE_NAME = '{tableName}'
				  AND TABLE_SCHEMA = (SELECT DATABASE())";

			using (var connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (var command = new MySqlCommand(sql, connection))
				using (var reader = command.ExecuteReader())
				{
					while (reader.Read())
					{
						columns[reader.GetString(0)] = (reader.GetString(1), reader.GetString(2));
					}
				}
			}

			var issues = new List<string>();
			var alters = new List<string>();

			if (columns.ContainsKey("FechaHora") && !columns.ContainsKey("OccurredAt"))
			{
				issues.Add("column 'FechaHora' should be renamed to 'OccurredAt'");
				alters.Add($"ALTER TABLE `{tableName}` CHANGE COLUMN `FechaHora` `OccurredAt` DATETIME(3) NOT NULL;");
			}
			if (!columns.ContainsKey("Action"))
			{
				issues.Add("column 'Action' is missing");
				alters.Add($"ALTER TABLE `{tableName}` ADD COLUMN `Action` INT NULL AFTER `Script`;");
			}
			if (!columns.ContainsKey("Arguments"))
			{
				issues.Add("column 'Arguments' is missing");
				alters.Add($"ALTER TABLE `{tableName}` ADD COLUMN `Arguments` TEXT NULL AFTER `Action`;");
			}
			if (columns.TryGetValue("Script", out var scriptCol) && scriptCol.IsNullable.Equals("NO", StringComparison.OrdinalIgnoreCase))
			{
				issues.Add("column 'Script' must allow NULL");
				alters.Add($"ALTER TABLE `{tableName}` MODIFY COLUMN `Script` TEXT NULL;");
			}

			if (issues.Count == 0) return;

			var msg = new StringBuilder();
			msg.Append("MySQL table `").Append(tableName).Append("` has a schema from an older Puppeteer version and is not compatible with the current package. ");
			msg.Append("Detected issues: ").AppendJoin("; ", issues).Append(". ");
			msg.Append("Run the following migration on the actor's database before starting:\n");
			foreach (var alter in alters) msg.Append("  ").Append(alter).Append('\n');
			msg.Append("After running these statements (and the equivalent rename `DairyId`→`EntryId` on the `Follower` table if present), restart the consumer.");

			throw new LanguageException(msg.ToString());
		}

		// Phase 6 of the Action refactor: dropped LoadSingleAction +
		// LoadActionsWithExitStatus (sync + async). The lateral _ACTION table is
		// gone; Define entries in the journal populate the cache via
		// AddKnownActionFromDefine.


		// A missing journal table means an empty journal, not an error: the replication of a
		// buffered journal asks for this head before the first rehydration, and it is the
		// rehydration that creates the table. Probing information_schema instead of catching
		// the aggregate's failure keeps a genuine connectivity or permission error propagating.
		protected internal override long LastJournaledEntryId()
		{
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();

				using (MySqlCommand exists = new MySqlCommand(
					"SELECT count(TABLE_NAME) FROM information_schema.TABLES WHERE TABLE_NAME = @TableName AND TABLE_SCHEMA in (SELECT DATABASE())",
					connection))
				{
					exists.Parameters.AddWithValue("@TableName", Name);
					object found = exists.ExecuteScalar();
					if (found == null || found == DBNull.Value || Convert.ToInt64(found) == 0) return 0;
				}

				using (MySqlCommand command = new MySqlCommand($"SELECT COALESCE(MAX(id), 0) FROM `{Name}`", connection))
				{
					object result = command.ExecuteScalar();
					return (result == null || result == DBNull.Value) ? 0 : Convert.ToInt64(result);
				}
			}
		}

		protected internal override long RehydrateFromEvent(IActorEventJournalClient client, long afterEntryId = 0)
		{
			ArgumentNullException.ThrowIfNull(client);

			client.IsNew = CreateDiary(this.Name);

			bool canContinueReplay = false;
			long lastId = afterEntryId;
			long delta = 0;
			bool shouldExit = false;
			int leaderInitializationCount = 0;
			long journaledHead = 0;

			// Forward replay: events in ascending id order.
			string orderByClause = "ORDER BY d.id ASC";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();

					// Materialize v2 / Phase 0.5: the journal's Skip column is authoritative
					// for rehydration. Replaces LEFT JOIN EventElision with WHERE d.Skip = 0.
					// EventElisionStorageMySQL.MarkEventsAsElided sets Skip = 1 transactionally.
					//
					// The head travels with the count instead of in a query of its own. The
					// replay must hand back the last entry id the journal ever ISSUED, gaps
					// included, and the scan below cannot see the seats it filters out. Same
					// range, same PK scan, same single round trip: the filter moves from the
					// WHERE clause into the aggregate, so one row now answers both "how many
					// are there to reproduce" and "how far does the journal reach".
					string sqlCount = $@"
						SELECT CAST(COALESCE(SUM(CASE WHEN d.Skip = 0 THEN 1 ELSE 0 END), 0) AS SIGNED) Cantidad,
						       CAST(COALESCE(MAX(d.id), 0) AS SIGNED) JournaledHead
						FROM `{base.Name}` d
						WHERE d.id > {lastId}";
					using (MySqlCommand command = new MySqlCommand(sqlCount, connection))
					using (DbDataReader reader = command.ExecuteReader())
					{
						reader.Read();
						long totalRecords = reader.GetInt64(0);
						journaledHead = reader.GetInt64(1);
						client.BeginJournalReplay(totalRecords);
						reader.Close();
					}
				}
				finally
				{
					connection.Close();
				}
			}

			try
			{
				int fails = 0;
				// Seed the scan cursor at the resume point, not 0. When the follower
				// starts already at head, the first scan (d.id > afterEntryId) returns
				// no rows and the row loop never assigns entryId; leaving it at 0 makes
				// delta = lastId - entryId = afterEntryId != 0, which is misread as
				// forward progress and rewinds lastId to 0 on the next pass, re-replaying
				// the whole journal. Seeded at afterEntryId, an empty first scan yields
				// delta == 0 and the loop exits with the cursor unchanged.
				long entryId = afterEntryId;

				while (!shouldExit && (canContinueReplay = client.CanContinueReplay(entryId)))
				{
					// Phase 5 of the Action refactor: legacy LoadActionsWithExitStatus
					// (pre-load the _ACTION lateral table) is dropped. Define entries
					// in the journal populate the cache via AddKnownActionFromDefine
					// in entry-id order — Define always precedes Invocation by
					// construction (atomic write + monotonic ordering).

					string sql = $@"SELECT d.Id, d.OccurredAt, d.Script, d.Action, d.Arguments
							FROM `{base.Name}` d
							WHERE d.Skip = 0 AND d.id > {lastId}
							{orderByClause}";

					using (MySqlConnection connection = new MySqlConnection(ConnectionString))
					{
						try
						{
							connection.Open();

							using (MySqlCommand command = new MySqlCommand(sql, connection))
							using (DbDataReader reader = command.ExecuteReader())
							{
								try
								{
									bool exitRead = false;
									int attempts = 5;
									while (!exitRead && attempts > 0 && (canContinueReplay = client.CanContinueReplay(entryId)))
									{
										try
										{
											while (reader.Read() && (canContinueReplay = client.CanContinueReplay(entryId)))
											{

												fails = 0;

												entryId = reader.GetInt64(0);

												DateTime occurredAt = reader.GetDateTime(1);

												bool scriptIsNull = reader.IsDBNull(2);
												bool actionIsNull = reader.IsDBNull(3);

												// Phase 4 of the Action refactor: process Define rows.
												if (!scriptIsNull && !actionIsNull)
												{
													int defineActionId = reader.GetInt32(3);
													string defineStatementText = reader.GetString(2);
													client.AddKnownActionFromDefine(defineActionId, defineStatementText);
													continue;
												}

												if (scriptIsNull)
												{
													int actionId = reader.GetInt32(3);

													// Phase 5: legacy LoadSingleAction recovery lookup
													// dropped — Define entries in the journal populate
													// the cache by construction.

													string arguments = reader.GetString(4);

												var actionData = base.EventDataPool.RentAction();
													actionData.EntryId = entryId;
													actionData.OccurredAt = occurredAt;
													actionData.ActionId = actionId;
													actionData.Arguments = arguments;

													client.ReplayEvent(actionData);
												}
												else
												{
													string script = reader.GetString(2);

													var scriptData = base.EventDataPool.RentScript();
													scriptData.EntryId = entryId;
													scriptData.OccurredAt = occurredAt;
													scriptData.Script = script;

													client.ReplayEvent(scriptData);
												}
											}
											exitRead = true;
										}
										catch (MySqlException mysqlException)
										{
											attempts--;
											fails++;
											// Goes through IPuppeteerLogger.Error instead of Console.WriteLine: with
											// the default ConsoleLogger it goes to stderr (Console.Error) with prefix
											// [Puppeteer ERROR], and hosts that injected Serilog/MEL/NLog
											// via Performance.Logger(...) capture it too. Before the
											// log4net->IPuppeteerLogger refactor this was invisible on stderr.
											Logger.Error($"RehydrateFromEvent retry {fails} on actor '{base.Name}'. type:{mysqlException.GetType()} error:{mysqlException.Message}", mysqlException);
										}
									}
								}
								catch (Exception e)
								{
									Logger.Error($"RehydrateFromEvent inner block failure on actor '{base.Name}'. type:{e.GetType()} error:{e.Message}", e);
								}
								finally
								{
									reader.Close();
								}
							}
						}
						finally
						{
							connection.Close();
						}
					}

					delta = lastId - entryId;
					lastId = entryId;

					if (delta == 0)
					{
						const bool AT_LEAST_IS_NECESSARY_ONE_MORE_TIME = false;
						if (leaderInitializationCount < 1)
						{
							client.EndJournalReplay(forcedToEnd: !canContinueReplay);
							shouldExit = AT_LEAST_IS_NECESSARY_ONE_MORE_TIME;
							leaderInitializationCount++;
						}
						else
						{
							shouldExit = delta == 0;
						}
					}
					else
					{
						shouldExit = delta == 0;
					}
				}
			}
			catch (Exception e)
			{
				// Goes through IPuppeteerLogger.Error: with the default ConsoleLogger it goes to
				// Console.Error (stderr) with prefix [Puppeteer ERROR]. If the host
				// injected a logger (Serilog/MEL/NLog) via Performance.Logger(...),
				// it also receives it there. The swallow-and-continue is kept to
				// allow transient failures not to abort the actor — the caller
				// (EventSourcingStorage) sees lastId = afterEntryId and continues with
				// partial state; the log is the only evidence of the failure.
				Logger.Error($"RehydrateFromEvent outer block failure on actor '{base.Name}'. type:{e.GetType()} error:{e.Message}", e);
			}

			// Close the cursor over the seats the scan filtered out. Applied on the
			// partial-state path too: a replay that gave up halfway leaves the actor
			// short of state, and re-issuing an id the journal already holds would put
			// a second record under it on top of that.
			return Int64.Max(lastId, journaledHead);
		}

		protected internal override Task<long> RehydrateFromEventAsync(long afterEntryId)
		{
			return Task.FromResult(RehydrateFromEvent(afterEntryId));
		}

		protected internal override long GetLastProcessedEntryId(int followerId)
		{
			string sql = $"SELECT DiaryId FROM `{FollowerTable}` WHERE FollowerId = {followerId}";
			long result = 0;
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							result = reader.GetInt64("DiaryId");
						}
						reader.Close();
					}
				}
				finally
				{
					connection.Close();
				}
			}
			return result;
		}

		protected internal override void SaveLastProcessedEntryId(int followerId, long lastEntryId)
		{
			if (followerId <= 0) throw new LanguageException("Follower Id must be upper than zero");
			if (lastEntryId <= 0) throw new LanguageException($"Last processed entry id '{lastEntryId}' must be greater than zero");

			long lastProcessedEntryId = EventJournalClient.GetLastProcessedEntryId(followerId);
			if (lastEntryId > lastProcessedEntryId)
			{
				string sql;
				if (lastProcessedEntryId != 0)
					sql = $"UPDATE `{FollowerTable}` SET DiaryId = {lastEntryId} WHERE FollowerId = {followerId}";
				else
					sql = $"INSERT INTO `{FollowerTable}` (FollowerId, DiaryId, Description) VALUES ({followerId}, {lastEntryId}, '{EventJournalClient.ActorName} Follower')";

				using (MySqlConnection connection = new MySqlConnection(ConnectionString))
				{
					try
					{
						connection.Open();
						using (MySqlCommand command = new MySqlCommand(sql, connection))
						{
							command.CommandType = CommandType.Text;
							command.ExecuteNonQuery();
						}
					}
					finally
					{
						connection.Close();
					}
				}
			}
		}

		protected internal override async Task WriteScriptEntryAsync(long entryId, string script, DateTime now)
		{
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();

					string sql = mySqlWriteScriptCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@id", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
						command.Parameters.AddWithValue("@Script", script);

						await command.ExecuteNonQueryAsync();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteScriptCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing in MySQL the Script to the Diary: [" + mySqlWriteScriptCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteScriptCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					await connection.CloseAsync();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeScriptRecord(entryId, script, now);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		// Phase 6 of the Action refactor: dropped WriteActionEntryAsync +
		// WriteNewActionEntryAsync overrides. Use WriteInvocationEntryAsync /
		// WriteDefineEntryAsync / WriteDefineWithFirstInvocationAsync.

		protected internal override void WriteScriptEntry(long entryId, string script, DateTime now)
		{
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();

					string sql = mySqlWriteScriptCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@id", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
						command.Parameters.AddWithValue("@Script", script);

						command.ExecuteNonQuery();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteScriptCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing in MySQL the Script to the Diary: [" + mySqlWriteScriptCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteScriptCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					connection.Close();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeScriptRecord(entryId, script, now);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		// Phase 6 of the Action refactor: dropped WriteActionEntry and
		// WriteNewActionEntry overrides. The post-cutover write API is
		// WriteScriptEntry / WriteDefineEntry / WriteInvocationEntry /
		// WriteDefineWithFirstInvocation.

		// Phase 3 of the Action refactor (project_puppeteer_action_refactor_plan.md):
		// new write APIs for the post-cutover path. WriteDefineEntry inserts a row
		// in the journal with `script` populated by the canonical Define sentence
		// and `action` populated by actionId — the post-cutover discriminator
		// (script != NULL ∧ action != NULL → Define). NO INSERT into the lateral
		// _ACTION table — that is the legacy WriteNewActionEntry's job, and
		// Phase 6 drops the table entirely. Replay silently skips Define rows in
		// Phase 3 (see the discriminator update in RehydrateFromEvent).
		protected internal override void WriteDefineEntry(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			ArgumentNullException.ThrowIfNull(defineStatementText);

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();

					string sql = mySqlWriteDefineCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@EntryId", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@DefineStatementText", defineStatementText);
						command.Parameters.AddWithValue("@ActionID", actionId);

						command.ExecuteNonQuery();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteDefineCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing Define entry in MySQL: [" + mySqlWriteDefineCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteDefineCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					connection.Close();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeDefineRecord(actionId, defineStatementText, entryId, now);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		protected internal override async Task WriteDefineEntryAsync(int actionId, string defineStatementText, long entryId, DateTime now)
		{
			ArgumentNullException.ThrowIfNull(defineStatementText);

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();

					string sql = mySqlWriteDefineCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@EntryId", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@DefineStatementText", defineStatementText);
						command.Parameters.AddWithValue("@ActionID", actionId);

						await command.ExecuteNonQueryAsync();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteDefineCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing Define entry async in MySQL: [" + mySqlWriteDefineCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteDefineCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					await connection.CloseAsync();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeDefineRecord(actionId, defineStatementText, entryId, now);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		// WriteInvocationEntry inserts an invocation row in the journal:
		// script = NULL, action = actionId, arguments = args. Phase 6 of the
		// Action refactor dropped the legacy WriteActionEntry — this is the
		// only path for invocations post-cutover.
		protected internal override void WriteInvocationEntry(int actionId, long entryId, DateTime now, string arguments)
		{
			ArgumentNullException.ThrowIfNull(arguments);

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();

					string sql = mySqlWriteInvocationCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@EntryId", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@ActionID", actionId);
						command.Parameters.AddWithValue("@Arguments", arguments);

						command.ExecuteNonQuery();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteInvocationCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing Invocation entry in MySQL: [" + mySqlWriteInvocationCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteInvocationCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					connection.Close();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeInvocationRecord(actionId, entryId, now, arguments);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		protected internal override async Task WriteInvocationEntryAsync(int actionId, long entryId, DateTime now, string arguments)
		{
			ArgumentNullException.ThrowIfNull(arguments);

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();

					string sql = mySqlWriteInvocationCommand;

					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@EntryId", entryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@ActionID", actionId);
						command.Parameters.AddWithValue("@Arguments", arguments);

						await command.ExecuteNonQueryAsync();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{mySqlWriteInvocationCommand} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception("Error writing Invocation entry async in MySQL: [" + mySqlWriteInvocationCommand + "]. " + e.Message);
				}
				catch (Exception e)
				{
					Logger.Error($@"sql:{mySqlWriteInvocationCommand} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					await connection.CloseAsync();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] record = EncodeInvocationRecord(actionId, entryId, now, arguments);
				OnRecordWritten.Invoke(entryId, record);
			}
		}

		// Phase 4 atomic write — see DiaryStorage.cs for the contract. Wraps the
		// two INSERTs in an explicit BEGIN/COMMIT pair so the pair is transactional
		// — either both rows land in the journal or neither does.
		protected internal override void WriteDefineWithFirstInvocation(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			ArgumentNullException.ThrowIfNull(defineStatementText);
			ArgumentNullException.ThrowIfNull(arguments);

			string sql = $@"
					BEGIN;
					INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@DefineEntryId, @OccurredAt, @DefineStatementText, @ActionID, NULL);
					INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@InvocationEntryId, @OccurredAt, NULL, @ActionID, @Arguments);
					COMMIT;";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@DefineEntryId", defineEntryId);
						command.Parameters.AddWithValue("@InvocationEntryId", invocationEntryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@DefineStatementText", defineStatementText);
						command.Parameters.AddWithValue("@ActionID", actionId);
						command.Parameters.AddWithValue("@Arguments", arguments);

						command.ExecuteNonQuery();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"WriteDefineWithFirstInvocation actionId:{actionId} defineEntryId:{defineEntryId} invocationEntryId:{invocationEntryId} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception($"Error writing Define+Invocation atomic in MySQL (actionId={actionId}). {e.Message}");
				}
				catch (Exception e)
				{
					Logger.Error($@"WriteDefineWithFirstInvocation actionId:{actionId} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					connection.Close();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] defineRecord = EncodeDefineRecord(actionId, defineStatementText, defineEntryId, now);
				byte[] invocationRecord = EncodeInvocationRecord(actionId, invocationEntryId, now, arguments);
				OnRecordWritten.Invoke(defineEntryId, defineRecord);
				OnRecordWritten.Invoke(invocationEntryId, invocationRecord);
			}
		}

		protected internal override async Task WriteDefineWithFirstInvocationAsync(int actionId, string defineStatementText, long defineEntryId, long invocationEntryId, DateTime now, string arguments)
		{
			ArgumentNullException.ThrowIfNull(defineStatementText);
			ArgumentNullException.ThrowIfNull(arguments);

			string sql = $@"
					BEGIN;
					INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@DefineEntryId, @OccurredAt, @DefineStatementText, @ActionID, NULL);
					INSERT INTO `{Name}` (id, occurredAt, script, action, arguments) VALUES (@InvocationEntryId, @OccurredAt, NULL, @ActionID, @Arguments);
					COMMIT;";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@DefineEntryId", defineEntryId);
						command.Parameters.AddWithValue("@InvocationEntryId", invocationEntryId);
						command.Parameters.AddWithValue("@OccurredAt", now);
						command.Parameters.AddWithValue("@DefineStatementText", defineStatementText);
						command.Parameters.AddWithValue("@ActionID", actionId);
						command.Parameters.AddWithValue("@Arguments", arguments);

						await command.ExecuteNonQueryAsync();
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"WriteDefineWithFirstInvocationAsync actionId:{actionId} defineEntryId:{defineEntryId} invocationEntryId:{invocationEntryId} type:{e.GetType()} error:{e.Message}", e);
					throw new Exception($"Error writing Define+Invocation atomic async in MySQL (actionId={actionId}). {e.Message}");
				}
				catch (Exception e)
				{
					Logger.Error($@"WriteDefineWithFirstInvocationAsync actionId:{actionId} type:{e.GetType()} error:{e.Message}", e);
					throw;
				}
				finally
				{
					await connection.CloseAsync();
				}
			}

			if (OnRecordWritten != null)
			{
				byte[] defineRecord = EncodeDefineRecord(actionId, defineStatementText, defineEntryId, now);
				byte[] invocationRecord = EncodeInvocationRecord(actionId, invocationEntryId, now, arguments);
				OnRecordWritten.Invoke(defineEntryId, defineRecord);
				OnRecordWritten.Invoke(invocationEntryId, invocationRecord);
			}
		}

		internal override void ChangePrimaryKey()
		{
			Debug.WriteLine("Mysql tables doesn't need any change.");
		}

		protected internal override MemoryStream Archive(DateTime startDate, DateTime endDate)
		{
			IEnumerable<string> actorsNames = ListActorNames(Name);
			if (actorsNames == null) return null;

			//ClearZipStream();
			MemoryStream compressedFileForArchive = new MemoryStream();
			ZipArchive archive = new ZipArchive(compressedFileForArchive, ZipArchiveMode.Create, false);

			StringBuilder insertString = new StringBuilder();

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				insertString.Append("USE ");
				insertString.Append(connection.Database);
				insertString.AppendLine(";");

				try
				{
					connection.Open();
					foreach (var aName in actorsNames)
					{
						msDairyPeriodRangeToExport = new MemoryStream();
						swDairyPeriodRangeToExport = new StreamWriter(msDairyPeriodRangeToExport, Encoding.UTF8);


						var fileName = aName + "-" + endDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "_bak.sql";
						string sql = $"SELECT OccurredAt, Script, Skip, Id FROM `{aName}` WHERE OccurredAt >= '{startDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}' AND OccurredAt < '{endDate.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}' AND Skip = 1 ORDER BY id";
						using (MySqlCommand command = new MySqlCommand(sql, connection))
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							if (!reader.HasRows) continue;

							command.CommandTimeout = 60;
							while (reader.Read())
							{
								DateTime occurredAt = reader.GetDateTime(0);
								string script = reader.GetString(1);

								byte skip = Convert.ToByte(reader.GetBoolean(2));
								int id = reader.GetInt32(3);

								insertString.Append("INSERT INTO ");
								insertString.Append(aName);
								insertString.Append("(id, OccurredAt, Script, Skip) ");
								insertString.Append("VALUES (");
								insertString.Append(id);
								insertString.Append(',');
								insertString.Append("STR_TO_DATE('"); insertString.Append(occurredAt); insertString.Append("','%m/%d/%Y %h:%i:%s %p')");   //STR_TO_DATE('4/23/2019 9:37:16 AM','%m/%d/%Y %h:%i:%s %p')
								insertString.Append(',');
								insertString.Append("'" + EscapeScriptForSqlBackup(script) + "'");
								insertString.Append(',');
								insertString.Append(skip);
								insertString.AppendLine(");");

								swDairyPeriodRangeToExport.Write(insertString);
								swDairyPeriodRangeToExport.Flush();

								insertString.Clear();
							}
							reader.Close();

							if (msDairyPeriodRangeToExport != null) SaveTempFileToZip(archive, fileName);
						}

					}
				}
				finally
				{
					connection.Close();
					archive.Dispose();
					compressedFileForArchive.Dispose();
				}
			}

			return compressedFileForArchive;
		}

		// Escapes a journaled Script so it survives a single-quoted MySQL string literal in the
		// '.sql' backup AND the matching restore. The backslash MUST be escaped FIRST, then the
		// quote: a journaled Script may legitimately carry a backslash-escaped quote (\'), which the
		// Lexer accepts. Escaping the quote first leaves the original backslash untouched, so on
		// restore MySQL un-escapes \\ -> \ and then meets a bare ' that prematurely terminates the
		// literal, truncating the value and spilling its tail into the surrounding SQL. Escaping the
		// backslash first emits \\\', which MySQL decodes back to \' -> the script round-trips
		// unchanged. This mirrors the canonical MySQL rule in LiteralString.Write.
		internal static string EscapeScriptForSqlBackup(string script)
		{
			if (script == null) throw new ArgumentNullException(nameof(script));
			return script.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\"", "\\\"");
		}

		protected override internal IEnumerable<string> ListActorNames(string name)
		{
			List<string> actors = new List<string>();

			var existActor = CheckIfNewTable(name);
			if (existActor && name != "general")
			{
				actors.Add(name);
			}
			else if (CheckIfNewTable("general"))
			{
				using (MySqlConnection connection = new MySqlConnection(ConnectionString))
				{
					StringBuilder sql = new StringBuilder();

					sql.Append("SELECT TABLE_NAME FROM ");
					sql.Append(connection.Database);
					sql.Append(".INFORMATION_SCHEMA.TABLES WHERE (TABLE_NAME LIKE 'C%' AND TABLE_NAME NOT LIKE 'C%[_]%')");
					try
					{
						connection.Open();
						using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection))
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							while (reader.Read())
							{
								actors.Add(reader.GetString(0));
							}
							reader.Close();
						}
					}
					finally
					{
						connection.Close();
					}
				}
			}

			return actors;
		}

		private bool CheckIfNewTable(string tableName)
		{
			bool isNewTable = true;
			string sql = $"SELECT 1 FROM `{tableName}` LIMIT 1";
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						var dataReader = command.ExecuteReader();
						dataReader.Close();
					}
				}
				catch
				{
					isNewTable = false;
				}
				finally
				{
					connection.Close();
				}
			}

			return isNewTable;
		}

		protected internal override void Trim(DateTime trimmedDown)
		{
			IEnumerable<string> actorsNames = ListActorNames(Name);

			StringBuilder sql = new StringBuilder();
			const string POSTFIX = "_$OLD";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					foreach (var aName in actorsNames)
					{
						bool needsTrim = NeedsTrim(aName, trimmedDown);

						if (needsTrim)
						{
							/*BUILD THE RENAME SCRIPT*/
							sql.Append("RENAME TABLE ");
							sql.Append(aName);
							sql.Append(" TO ");
							sql.Append(aName);
							sql.Append(POSTFIX);
							sql.Append(';');

							using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection))
							{
								command.ExecuteNonQuery();
							}

							sql.Clear();

							CreateDiary(aName);

							/*BUILD THE CREATE TABLE, INDEXES AND DATA SCRIPT*/
							sql.Append("INSERT INTO ");
							sql.Append('`');
							sql.Append(aName);
							sql.Append('`');
							sql.Append("(id, OccurredAt, Script, Skip) ");
							sql.Append(" SELECT id, OccurredAt, Script, Skip FROM ");
							sql.Append('`');
							sql.Append(aName);
							sql.Append(POSTFIX);
							sql.Append('`');
							sql.Append(" WHERE (Skip = 0");
							sql.Append(" AND OccurredAt < '");
							sql.Append(trimmedDown.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
							sql.Append("') OR OccurredAt >= '");
							sql.Append(trimmedDown.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
							sql.Append("' ORDER BY id;");

							/*BUILD THE DROP TABLE SCRIPT*/
							sql.AppendLine();
							sql.Append("DROP TABLE ");
							sql.Append(aName);
							sql.Append(POSTFIX);
							sql.Append(';');

							using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection))
							{
								command.CommandTimeout = 200;
								command.CommandType = CommandType.Text;
								command.ExecuteNonQuery();
							}
						}
					}
				}
				catch (MySqlException e)
				{
					Logger.Error($@"sql:{sql} type:{e.GetType()} error:{e.Message}", e);

					throw new Exception("Error writing in MySQL the Script to the Diary: [" + sql + "]. " + e.Message);
				}
				finally
				{
					connection.Close();
					sql.Clear();
				}
			}
		}

		private bool NeedsTrim(string aName, DateTime trimmedDown)
		{
			bool needsTrim = false;

			string sql = $"SELECT * FROM `{aName}` WHERE Skip = 1 AND OccurredAt > '{trimmedDown.ToString("yyyy-M-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}' LIMIT 1;";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							needsTrim = true;
						}
						reader.Close();
					}
				}
				catch
				{
				}
				finally
				{
					connection.Close();
				}
			}

			return needsTrim;
		}

		protected internal static IEnumerable<string> GetActorsToLoad(string connectionString, double minimumContributionPercent)
		{
			if (minimumContributionPercent < 0 && minimumContributionPercent > 100) throw new ArgumentNullException(nameof(minimumContributionPercent));

			List<int> accumulatedPerDay = new List<int>();
			List<string> result = new List<string>(); ;


			string statement = "SELECT DATEDIFF(CURDATE(), OccurredAt) As Dias, COUNT(*) As CuentasPorDia FROM accountsLRU GROUP BY DATEDIFF(CURDATE(), OccurredAt) ORDER BY Dias ASC;";
			using (MySqlConnection connection = new MySqlConnection(connectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(statement, connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							var accountsPerDay = reader.GetInt32(1);
							accumulatedPerDay.Add(accountsPerDay);
						}
						reader.Close();
					}

					int topAccountsToLoad = CalculateMaxActorsToLoad(accumulatedPerDay, minimumContributionPercent);

					statement = $"SELECT Cuenta, OccurredAt, DATEDIFF(CURDATE(), OccurredAt) As Dias FROM accountsLRU ORDER BY Dias Asc LIMIT {topAccountsToLoad};";

					using (MySqlCommand command = new MySqlCommand(statement, connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							result.Add(reader.GetString(0));
						}
						reader.Close();
					}

				}
				finally
				{
					connection.Close();
				}
			}

			return result;
		}

		protected internal override long GetOrCreateReactionId(string formattedReaction)
		{
			ArgumentNullException.ThrowIfNull(formattedReaction);

			// The registry id is a surrogate for the reaction's textual form, scoped to
			// this database — it is not the journal's EntryId, which the actor assigns.
			// The database engine assigns it (AUTO_INCREMENT), so N concurrent claimants
			// (e.g. N cues starting together on a fresh diary) can never collide on the
			// primary key. The unique index on the text's hash makes the claim
			// get-or-create: when two claimants race to register the SAME reaction, the
			// loser's INSERT is rejected as a duplicate and the retry re-reads the row
			// the winner created.
			//
			// The lookup seeks that same unique index — a fixed 32-byte key computed by
			// the engine with the same expression as the stored column, covering (the
			// secondary index carries the primary key) — instead of scanning full texts.
			const int DUPLICATE_KEY = 1062;
			const int maxAttempts = 4;

			string selectSql = $"SELECT Id FROM `{ReactionTable}` WHERE ReactionHash = UNHEX(SHA2(@FormattedReaction, 256))";
			string insertSql = $"INSERT INTO `{ReactionTable}` (Reaction) VALUES (@FormattedReaction)";

			for (int attempt = 1; ; attempt++)
			{
				long existingId = 0;

				using (MySqlConnection connection = new MySqlConnection(ConnectionString))
				{
					try
					{
						connection.Open();

						using (MySqlCommand command = new MySqlCommand(selectSql, connection))
						{
							command.Parameters.AddWithValue("@FormattedReaction", formattedReaction);
							using (MySqlDataReader reader = command.ExecuteReader())
							{
								if (reader.Read())
								{
									existingId = reader.GetInt32("Id");
								}
								reader.Close();
							}
						}

						if (existingId != 0)
						{
							return existingId;
						}

						// Does not exist: insert and let the engine assign the id.
						using (MySqlCommand command = new MySqlCommand(insertSql, connection))
						{
							command.Parameters.AddWithValue("@FormattedReaction", formattedReaction);
							command.ExecuteNonQuery();
							return command.LastInsertedId;
						}
					}
					catch (MySqlException error) when (error.Number == DUPLICATE_KEY && attempt < maxAttempts)
					{
						// Another claimant registered this same reaction first: re-read its row.
					}
					finally
					{
						connection.Close();
					}
				}
			}
		}

		// PHASE 5A: two-phase checkpoint - returns tuple (detected, confirmed) in a single access
		protected internal override (long detected, long confirmed) GetReactionCheckpoint(long reactionId, int seekLevel)
		{
			if (reactionId <= 0) throw new LanguageException("Reaction Id must be upper than zero");
			if (seekLevel < 0) throw new LanguageException($"SeekLevel '{seekLevel}' must be zero or greater");

			string sql = $"SELECT IFNULL(DiaryId, 0), IFNULL(ConfirmedDiaryId, 0) FROM `{ReactionCheckpointTable}` WHERE ReactionId = @ReactionId AND Pattern = @Pattern";
			long detected = 0;
			long confirmed = 0;

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@ReactionId", reactionId);
						command.Parameters.AddWithValue("@Pattern", seekLevel);
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							if (reader.Read())
							{
								detected = reader.GetInt64(0);
								confirmed = reader.GetInt64(1);
							}
							reader.Close();
						}
					}
				}
				finally
				{
					connection.Close();
				}
			}

			return (detected, confirmed);
		}

		// Resume optimization (step 2): two global cursors per reaction (read-front +
		// closed-frontier). MySQL is a "local journal" backend (Job/Cue row of the matrix) ->
		// resume by re-reading [closed, high-water]; does not use a snapshot.
		protected internal override (long highWater, long closedFrontier) GetReactionFrontier(long reactionId)
		{
			if (reactionId <= 0) throw new LanguageException("Reaction Id must be upper than zero");

			string sql = $"SELECT IFNULL(HighWater, 0), IFNULL(ClosedFrontier, 0) FROM `{ReactionFrontierTable}` WHERE ReactionId = @ReactionId";
			long highWater = 0;
			long closedFrontier = 0;

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@ReactionId", reactionId);
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							if (reader.Read())
							{
								highWater = reader.GetInt64(0);
								closedFrontier = reader.GetInt64(1);
							}
							reader.Close();
						}
					}
				}
				finally
				{
					connection.Close();
				}
			}

			return (highWater, closedFrontier);
		}

		protected internal override void SaveReactionFrontier(long reactionId, long highWater, long closedFrontier)
		{
			if (reactionId <= 0) throw new LanguageException("Reaction Id must be upper than zero");
			if (highWater < 0) throw new LanguageException($"HighWater '{highWater}' must be zero or greater");
			if (closedFrontier < 0) throw new LanguageException($"ClosedFrontier '{closedFrontier}' must be zero or greater");

			string sql = $@"INSERT INTO `{ReactionFrontierTable}` (ReactionId, HighWater, ClosedFrontier)
				VALUES (@ReactionId, @HighWater, @ClosedFrontier)
				ON DUPLICATE KEY UPDATE HighWater = @HighWater, ClosedFrontier = @ClosedFrontier";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@ReactionId", reactionId);
						command.Parameters.AddWithValue("@HighWater", highWater);
						command.Parameters.AddWithValue("@ClosedFrontier", closedFrontier);
						command.ExecuteNonQuery();
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		// PHASE 5A: only save Confirmed after PerformCommand executes successfully.
		protected internal override void SaveReactionConfirmedCheckpoint(long reactionId, int seekLevel, long entryId)
		{
			if (reactionId <= 0) throw new LanguageException("Reaction Id must be upper than zero");
			if (seekLevel < 0) throw new LanguageException($"SeekLevel '{seekLevel}' must be zero or greater");
			if (entryId <= 0) throw new LanguageException($"Entry id '{entryId}' must be greater than zero");

			var (detected, currentConfirmed) = GetReactionCheckpoint(reactionId, seekLevel);

			if (entryId > currentConfirmed)
			{
				string sql;
				if (detected != 0)
				{
					sql = $"UPDATE `{ReactionCheckpointTable}` SET ConfirmedDiaryId = @ConfirmedDiaryId WHERE ReactionId = @ReactionId AND Pattern = @Pattern";
				}
				else
				{
					sql = $"INSERT INTO `{ReactionCheckpointTable}` (ReactionId, Pattern, DiaryId, ConfirmedDiaryId) VALUES (@ReactionId, @Pattern, @ConfirmedDiaryId, @ConfirmedDiaryId)";
				}

				using (MySqlConnection connection = new MySqlConnection(ConnectionString))
				{
					try
					{
						connection.Open();
						using (MySqlCommand command = new MySqlCommand(sql, connection))
						{
							command.Parameters.AddWithValue("@ReactionId", reactionId);
							command.Parameters.AddWithValue("@Pattern", seekLevel);
							command.Parameters.AddWithValue("@ConfirmedDiaryId", entryId);
							command.ExecuteNonQuery();
						}
					}
					finally
					{
						connection.Close();
					}
				}
			}
		}

		// DEPRECATED: Kept for compatibility, returns Detected
		protected internal override long GetReactionLastProcessedEntryId(long reactionId, int pattern)
		{
			var (detected, _) = GetReactionCheckpoint(reactionId, pattern);
			return detected; // Return only Detected for compatibility
		}

		// DEPRECATED: Kept for compatibility, saves both (detected = confirmed = lastEntryId)
		protected internal override void SaveReactionLastProcessedEntryId(long reactionId, int pattern, long lastEntryId)
		{
			if (pattern < 0) throw new LanguageException("Pattern must be zero or upper");
			if (reactionId <= 0) throw new LanguageException("Reaction Id must be upper than zero");
			if (lastEntryId <= 0) throw new LanguageException($"Last processed entry id '{lastEntryId}' must be greater than zero");

			var (detected, _) = GetReactionCheckpoint(reactionId, pattern);
			if (lastEntryId > detected)
			{
				string sql;
				if (detected != 0)
					sql = $"UPDATE `{ReactionCheckpointTable}` SET DiaryId = @DiaryId, ConfirmedDiaryId = @DiaryId WHERE ReactionId = @ReactionId AND Pattern = @Pattern";
				else
					sql = $"INSERT INTO `{ReactionCheckpointTable}` (ReactionId, Pattern, DiaryId, ConfirmedDiaryId) VALUES (@ReactionId, @Pattern, @DiaryId, @DiaryId)";

				using (MySqlConnection connection = new MySqlConnection(ConnectionString))
				{
					try
					{
						connection.Open();
						using (MySqlCommand command = new MySqlCommand(sql, connection))
						{
							command.Parameters.AddWithValue("@ReactionId", reactionId);
							command.Parameters.AddWithValue("@Pattern", pattern);
							command.Parameters.AddWithValue("@DiaryId", lastEntryId);
							command.ExecuteNonQuery();
						}
					}
					finally
					{
						connection.Close();
					}
				}
			}
		}

		protected internal override bool MarkEventsAsElidedWithCheckpoint(Follower.CheckpointCommit commit)
		{
			ArgumentNullException.ThrowIfNull(commit);

			long reactionId = commit.ReactionId;
			long[] eventIds = commit.EventIds;
			DateTime timestamp = commit.Timestamp;
			Follower.CheckpointVector newCheckpoint = commit.CheckpointVector;

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (MySqlTransaction transaction = connection.BeginTransaction())
				{
					try
					{
						// Lexicographic comparison: allow matches that share events.
						bool isGreater = false;
						for (int seekLevel = 0; seekLevel < newCheckpoint.SeekCount; seekLevel++)
						{
							long newEntryId = newCheckpoint.Get(seekLevel);

							string checkSql = $"SELECT IFNULL(DiaryId, 0) FROM `{ReactionCheckpointTable}` WHERE ReactionId = @ReactionId AND Pattern = @Pattern";
							long currentEntryId = 0;

							using (MySqlCommand checkCmd = new MySqlCommand(checkSql, connection, transaction))
							{
								checkCmd.Parameters.AddWithValue("@ReactionId", reactionId);
								checkCmd.Parameters.AddWithValue("@Pattern", seekLevel);
								var result = checkCmd.ExecuteScalar();
								if (result != null && result != DBNull.Value)
								{
									currentEntryId = Convert.ToInt64(result);
								}
							}

							if (newEntryId > currentEntryId)
							{
								isGreater = true;
								break; // First differing level and greaterThan
							}
							else if (newEntryId < currentEntryId)
							{
								transaction.Rollback();
								return false; // First differing level and lessThan
							}
							// If equal, continue
						}

						if (!isGreater)
						{
							transaction.Rollback();
							return false; // All equal or lessThan
						}

						foreach (long eventId in eventIds)
						{
							string insertElisionSql = $@"
								INSERT IGNORE INTO `{EventElisionTable}` (DiaryId, ReactionId, Timestamp)
								VALUES (@DiaryId, @ReactionId, @Timestamp)";

							using (MySqlCommand insertCmd = new MySqlCommand(insertElisionSql, connection, transaction))
							{
								insertCmd.Parameters.AddWithValue("@DiaryId", eventId);
								insertCmd.Parameters.AddWithValue("@ReactionId", reactionId);
								insertCmd.Parameters.AddWithValue("@Timestamp", timestamp);
								insertCmd.ExecuteNonQuery();
							}
						}

						// Phase 5A: save ONLY Detected (Confirmed is saved after PerformCommand succeeds).
						for (int seekLevel = 0; seekLevel < newCheckpoint.SeekCount; seekLevel++)
						{
							long newDetected = newCheckpoint.Get(seekLevel);

							string upsertCheckpointSql = $@"
								INSERT INTO `{ReactionCheckpointTable}` (ReactionId, Pattern, DiaryId, ConfirmedDiaryId)
								VALUES (@ReactionId, @Pattern, @DiaryId, 0)
								ON DUPLICATE KEY UPDATE DiaryId = @DiaryId";

							using (MySqlCommand upsertCmd = new MySqlCommand(upsertCheckpointSql, connection, transaction))
							{
								upsertCmd.Parameters.AddWithValue("@ReactionId", reactionId);
								upsertCmd.Parameters.AddWithValue("@Pattern", seekLevel);
								upsertCmd.Parameters.AddWithValue("@DiaryId", newDetected);
								upsertCmd.ExecuteNonQuery();
							}
						}

						transaction.Commit();
						return true;
					}
					catch
					{
						transaction.Rollback();
						throw;
					}
				}
			}
		}

		// Stage 5 of the Distill refactor. Replaces the throw NotImplementedException
		// inherited from the base. Physically materializes the elisions accumulated in
		// EventElision: deletes the rows of `{Name}` whose ids are in EventElision
		// (together with their entries in EventElision), except the record with MAX(id) —
		// invariant "the last record is never physically elided".
		//
		// Semantics: single transaction. If it fails, full rollback.
		// ActorHandler's outer rwLock already serializes with WriteScriptEntry /
		// MarkEventsAsElidedWithCheckpoint, so the SET of IDs to delete cannot
		// change while we run.
		//
		// EventElision serves a single actor — the "one actor per database" principle
		// (see memory project_actor_per_db_principle.md) guarantees that all the rows
		// of the table belong to this actor. The INNER JOIN with `{Name}` is defensive
		// (avoids affecting rows without a corresponding journal entry) not necessary for
		// cross-actor isolation.
		protected internal override void Distill()
		{
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (MySqlTransaction transaction = connection.BeginTransaction())
				{
					try
					{
						// Snapshot of the max id (preserved for the invariant).
						long maxId;
						string maxIdSql = $"SELECT COALESCE(MAX(id), 0) FROM `{Name}`";
						using (MySqlCommand cmd = new MySqlCommand(maxIdSql, connection, transaction))
						{
							object result = cmd.ExecuteScalar();
							maxId = (result == null || result == DBNull.Value) ? 0 : Convert.ToInt64(result);
						}

						if (maxId == 0)
						{
							// Empty journal, nothing to distill.
							transaction.Commit();
							return;
						}

						// Capture IDs to remove in a temporary table. It has three advantages:
						//  - Allows the DELETE on `{Name}` without the MySQL restriction "can't
						//    delete from table referenced in subquery".
						//  - The set is computed only once (consistency between the two DELETEs).
						//  - Bounds to IDs present in OUR journal, so an orphan marker whose
						//    journal row is already gone cannot drive a delete.
						using (MySqlCommand cmd = new MySqlCommand(
							$@"CREATE TEMPORARY TABLE _distill_ids_{Name} (id BIGINT PRIMARY KEY) ENGINE=Memory;
							INSERT INTO _distill_ids_{Name}
							SELECT j.id FROM `{Name}` j
							INNER JOIN `{EventElisionTable}` e ON j.id = e.DiaryId
							WHERE j.id <> @MaxId;", connection, transaction))
						{
							cmd.Parameters.AddWithValue("@MaxId", maxId);
							cmd.ExecuteNonQuery();
						}

						using (MySqlCommand cmd = new MySqlCommand(
							$@"DELETE FROM `{EventElisionTable}`
							WHERE DiaryId IN (SELECT id FROM _distill_ids_{Name});

							DELETE FROM `{Name}`
							WHERE id IN (SELECT id FROM _distill_ids_{Name});

							DROP TEMPORARY TABLE _distill_ids_{Name};", connection, transaction))
						{
							cmd.ExecuteNonQuery();
						}

						transaction.Commit();
					}
					catch
					{
						try { transaction.Rollback(); } catch { }
						throw;
					}
				}
			}
		}

		// Paper 5 / Materialize v2 — Phase 2. Read raw records (without filtering Skip).
		// Layer 1 of the wire (records alone, without elision markers or checkpoints —
		// those come in Phase 3 via (c)+(d)). Distinction by column: Script != NULL
		// AND Action IS NULL = Script entry; Script != NULL AND Action != NULL = Define;
		// Script IS NULL AND Action != NULL = Invocation.
		protected internal override void ReadRecordsAfter(long afterEntryId, List<MaterializationRecord> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (afterEntryId < 0) throw new LanguageException($"afterEntryId {afterEntryId} must be zero or greater.");

			result.Clear();

			string sql = $@"
				SELECT d.id, d.OccurredAt, d.Script, d.Action, d.Arguments
				FROM `{Name}` d
				WHERE d.id > @afterId
				ORDER BY d.id ASC";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@afterId", afterEntryId);
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							while (reader.Read())
							{
								result.Add(MapRowToRecord(reader));
							}
						}
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		protected internal override async Task ReadRecordsAfterAsync(long afterEntryId, List<MaterializationRecord> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (afterEntryId < 0) throw new LanguageException($"afterEntryId {afterEntryId} must be zero or greater.");

			result.Clear();

			string sql = $@"
				SELECT d.id, d.OccurredAt, d.Script, d.Action, d.Arguments
				FROM `{Name}` d
				WHERE d.id > @afterId
				ORDER BY d.id ASC";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@afterId", afterEntryId);
						using (MySqlDataReader reader = (MySqlDataReader)await command.ExecuteReaderAsync())
						{
							while (await reader.ReadAsync())
							{
								result.Add(MapRowToRecord(reader));
							}
						}
					}
				}
				finally
				{
					await connection.CloseAsync();
				}
			}
		}

		// Materialize v2 / Phase 3 — wire verb (c) DameCheckpointsHasta.
		// Atomic snapshot of the reactions registry from the Reaction table (global
		// schema per DB: Id INT PK, Reaction TEXT). One row per (formattedReaction).
		protected internal override void ReadReactionRegistry(List<MaterializationReactionDefinition> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			result.Clear();

			string sql = $"SELECT Id, Reaction FROM `{ReactionTable}` ORDER BY Id";
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							long id = reader.GetInt32(0);
							string reactionText = reader.GetString(1);
							result.Add(new MaterializationReactionDefinition(id, reactionText));
						}
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		// Atomic snapshot of checkpoints. ReactionCheckpoint table (ReactionId,
		// Pattern, DiaryId, ConfirmedDiaryId). 'DiaryId' is the Detected field
		// (legacy naming); 'ConfirmedDiaryId' is Confirmed.
		protected internal override void ReadReactionCheckpoints(List<MaterializationReactionCheckpoint> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			result.Clear();

			string sql = $"SELECT ReactionId, Pattern, DiaryId, ConfirmedDiaryId FROM `{ReactionCheckpointTable}` ORDER BY ReactionId, Pattern";
			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					using (MySqlDataReader reader = command.ExecuteReader())
					{
						while (reader.Read())
						{
							long reactionId = reader.GetInt32(0);
							int seekLevel = reader.GetInt32(1);
							long detected = reader.GetInt64(2);
							long confirmed = reader.GetInt64(3);
							result.Add(new MaterializationReactionCheckpoint(reactionId, seekLevel, detected, confirmed));
						}
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		private static MaterializationRecord MapRowToRecord(MySqlDataReader reader)
		{
			long entryId = reader.GetInt64(0);
			DateTime occurredAt = reader.GetDateTime(1);
			string script = reader.IsDBNull(2) ? null : reader.GetString(2);
			int? actionId = reader.IsDBNull(3) ? null : reader.GetInt32(3);
			string arguments = reader.IsDBNull(4) ? null : reader.GetString(4);

			// Discriminator per Phase 6 of the Action refactor:
			//   script != NULL ∧ action IS NULL  → Script entry
			//   script != NULL ∧ action != NULL  → Define entry
			//   script IS NULL ∧ action != NULL  → Invocation entry
			if (script != null && actionId == null)
			{
				return new MaterializationRecord(
					entryId, MaterializationRecordKind.Script, occurredAt,
					script, 0, null, null);
			}
			if (script != null && actionId != null)
			{
				return new MaterializationRecord(
					entryId, MaterializationRecordKind.Define, occurredAt,
					null, actionId.Value, null, script);
			}
			if (script == null && actionId != null)
			{
				return new MaterializationRecord(
					entryId, MaterializationRecordKind.Invocation, occurredAt,
					null, actionId.Value, arguments, null);
			}

			throw new LanguageException($"Journal row id={entryId} has inconsistent Script/Action shape (both NULL).");
		}

	}

}
