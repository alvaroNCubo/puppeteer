using MySql.Data.MySqlClient;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;

namespace Puppeteer.EventSourcing.DB
{
	internal class EventElisionStorageMySQL : EventElisionStorage
	{
		internal EventElisionStorageMySQL(IActorEventJournalClient eventJournalClient, string connectionString)
			: base(eventJournalClient, connectionString)
		{
			CreateTablesIfNotExist();
		}

		private void CreateTablesIfNotExist()
		{
			string sql = $@"
				CREATE TABLE IF NOT EXISTS {EventElisionTable}
				(
					DiaryId BIGINT NOT NULL,
					ReactionId INT NOT NULL,
					Timestamp DATETIME(3) NOT NULL,
					INDEX IX_EventElision_DairyId (DiaryId)
				) ENGINE=InnoDB CHARSET=utf8;

				CREATE TABLE IF NOT EXISTS {EventElisionLastTable}
				(
					ReactionId INT NOT NULL,
					KeyHash BINARY(32) NOT NULL,
					LastKey TEXT NOT NULL,
					DiaryId BIGINT NOT NULL,
					PRIMARY KEY (ReactionId, KeyHash)
				) ENGINE=InnoDB CHARSET=utf8mb4;

				CREATE TABLE IF NOT EXISTS {EventElisionBufferTable}
				(
					DiaryId BIGINT NOT NULL,
					ReactionId INT NOT NULL,
					Timestamp DATETIME(3) NOT NULL,
					INDEX IX_EventElisionBuffer_DairyId (DiaryId)
				) ENGINE=InnoDB CHARSET=utf8;
			";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.ExecuteNonQuery();
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		protected internal override bool IsEventElided(long dairyId)
		{
			if (dairyId <= 0) throw new LanguageException($"DiaryId {dairyId} must be greater than zero.");

			string sql = $"SELECT COUNT(*) FROM {EventElisionTable} WHERE DiaryId = @DiaryId";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@DiaryId", dairyId);
						long count = (long)command.ExecuteScalar();
						return count > 0;
					}
				}
				finally
				{
					connection.Close();
				}
			}
		}

		protected internal override async Task<bool> IsEventElidedAsync(long dairyId)
		{
			if (dairyId <= 0) throw new LanguageException($"DiaryId {dairyId} must be greater than zero.");

			string sql = $"SELECT COUNT(*) FROM {EventElisionTable} WHERE DiaryId = @DiaryId";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@DiaryId", dairyId);
						long count = (long)await command.ExecuteScalarAsync();
						return count > 0;
					}
				}
				finally
				{
					await connection.CloseAsync();
				}
			}
		}

		protected internal override void MarkEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			Elide(dairyIds, reactionId, timestamp, withinTransaction: null);
		}

		// withinTransaction runs first inside the elision's transaction and returns the ids to
		// elide in it, so MarkSupersededByLast commits the key's last with them.
		private void Elide(long[] dairyIds, int reactionId, DateTime timestamp, Func<MySqlConnection, MySqlTransaction, long[]> withinTransaction)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			ArgumentNullException.ThrowIfNull(dairyIds);
			if (dairyIds.Length == 0 && withinTransaction == null) return;

			string journalTable = EventJournalClient.ActorName;

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (MySqlTransaction transaction = connection.BeginTransaction())
				{
					try
					{
						if (withinTransaction != null) dairyIds = withinTransaction(connection, transaction);

						// 0. Clear buffer (rollbacks would leave residue).
						using (MySqlCommand clearCmd = new MySqlCommand($"DELETE FROM {EventElisionBufferTable}", connection, transaction))
						{
							clearCmd.ExecuteNonQuery();
						}

						// 1. Insert into buffer with batched VALUES.
						const int BATCH_SIZE = 1000;
						int totalBatches = (dairyIds.Length + BATCH_SIZE - 1) / BATCH_SIZE;

						StringBuilder sql = new StringBuilder();
						for (int batch = 0; batch < totalBatches; batch++)
						{
							int startIdx = batch * BATCH_SIZE;
							int endIdx = Math.Min(startIdx + BATCH_SIZE, dairyIds.Length);
							int batchCount = endIdx - startIdx;

							sql.Append($"INSERT INTO {EventElisionBufferTable} (DiaryId, ReactionId, Timestamp) VALUES ");

							for (int i = 0; i < batchCount; i++)
							{
								if (i > 0) sql.Append(", ");
								sql.Append($"(@DiaryId{i}, @ReactionId, @Timestamp)");
							}

							using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection, transaction))
							{
								command.Parameters.AddWithValue("@ReactionId", reactionId);
								command.Parameters.AddWithValue("@Timestamp", timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));

								for (int i = 0; i < batchCount; i++)
								{
									command.Parameters.AddWithValue($"@DiaryId{i}", dairyIds[startIdx + i]);
								}

								command.ExecuteNonQuery();
							}

							sql.Clear();
						}

						// 2. Logical commit under the same DB transaction:
						//    (a) copy buffer → EventElision (complete registry with reactionId/timestamp).
						//    (b) UPDATE journal SET Skip = 1 for the buffer's DiaryIds — authoritative
						//        column for rehydration (no LEFT JOIN). Materialize v2 /
						//        Fase 0.5: the Skip column is the data; rehydration reads Skip = 0 without a join.
						string commitSql = $@"
							INSERT INTO {EventElisionTable} (DiaryId, ReactionId, Timestamp)
							SELECT DiaryId, ReactionId, Timestamp FROM {EventElisionBufferTable};
							UPDATE `{journalTable}` SET Skip = 1 WHERE id IN (SELECT DiaryId FROM {EventElisionBufferTable});
						";

						using (MySqlCommand commitCmd = new MySqlCommand(commitSql, connection, transaction))
						{
							commitCmd.ExecuteNonQuery();
						}

						transaction.Commit();
					}
					catch
					{
						transaction.Rollback();
						throw;
					}
				}
			}
		}

		// A recomputable marker names few entries that are already in the journal, so it
		// skips the staging buffer and its explicit transaction: one command carries both
		// writes, wrapped in a single transaction so they commit together with one flush.
		protected internal override void MarkRecomputableEventsAsElidedCore(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			ArgumentNullException.ThrowIfNull(dairyIds);
			if (dairyIds.Length == 0) return;

			StringBuilder values = new StringBuilder();
			StringBuilder ids = new StringBuilder();
			for (int i = 0; i < dairyIds.Length; i++)
			{
				if (i > 0)
				{
					values.Append(", ");
					ids.Append(", ");
				}
				values.Append($"(@DiaryId{i}, @ReactionId, @Timestamp)");
				ids.Append($"@DiaryId{i}");
			}

			string sql = $@"
				START TRANSACTION;
				INSERT INTO {EventElisionTable} (DiaryId, ReactionId, Timestamp) VALUES {values};
				UPDATE `{EventJournalClient.ActorName}` SET Skip = 1 WHERE id IN ({ids});
				COMMIT;";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (MySqlCommand command = new MySqlCommand(sql, connection))
				{
					command.Parameters.AddWithValue("@ReactionId", reactionId);
					command.Parameters.AddWithValue("@Timestamp", timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
					for (int i = 0; i < dairyIds.Length; i++)
					{
						command.Parameters.AddWithValue($"@DiaryId{i}", dairyIds[i]);
					}

					try
					{
						command.ExecuteNonQuery();
					}
					catch
					{
						// A statement that failed leaves the transaction open on this session;
						// it must not go back to the pool that way.
						using (MySqlCommand rollback = new MySqlCommand("ROLLBACK;", connection))
						{
							rollback.ExecuteNonQuery();
						}
						throw;
					}
				}
			}
		}

		// The key's row is read under an update lock, so two marks of one key serialize and
		// the greater last wins whichever commits first.
		protected internal override void MarkSupersededByLastCore(int reactionId, string key, long last, long[] superseded, DateTime timestamp)
		{
			ValidateSupersededByLast(reactionId, key, last, superseded);
			byte[] keyHash = KeyHash(key);

			Elide(superseded, reactionId, timestamp, (connection, transaction) =>
			{
				long current = 0;
				using (MySqlCommand read = new MySqlCommand($"SELECT DiaryId FROM {EventElisionLastTable} WHERE ReactionId = @ReactionId AND KeyHash = @KeyHash FOR UPDATE", connection, transaction))
				{
					read.Parameters.AddWithValue("@ReactionId", reactionId);
					read.Parameters.AddWithValue("@KeyHash", keyHash);
					object value = read.ExecuteScalar();
					if (value != null && value != DBNull.Value) current = Convert.ToInt64(value, CultureInfo.InvariantCulture);
				}

				var elided = new List<long>(superseded.Length + 1);
				elided.AddRange(superseded);
				string write = null;
				if (current == 0)
				{
					write = $"INSERT INTO {EventElisionLastTable} (ReactionId, KeyHash, LastKey, DiaryId) VALUES (@ReactionId, @KeyHash, @LastKey, @DiaryId)";
				}
				else if (current < last)
				{
					write = $"UPDATE {EventElisionLastTable} SET DiaryId = @DiaryId WHERE ReactionId = @ReactionId AND KeyHash = @KeyHash";
					elided.Add(current);
				}
				else if (current > last)
				{
					elided.Add(last);
				}

				if (write != null)
				{
					using (MySqlCommand command = new MySqlCommand(write, connection, transaction))
					{
						command.Parameters.AddWithValue("@ReactionId", reactionId);
						command.Parameters.AddWithValue("@KeyHash", keyHash);
						command.Parameters.AddWithValue("@LastKey", key);
						command.Parameters.AddWithValue("@DiaryId", last);
						command.ExecuteNonQuery();
					}
				}
				return elided.ToArray();
			});
		}

		protected internal override long ReadLast(int reactionId, string key)
		{
			ArgumentNullException.ThrowIfNull(key);
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				connection.Open();
				using (MySqlCommand command = new MySqlCommand($"SELECT DiaryId FROM {EventElisionLastTable} WHERE ReactionId = @ReactionId AND KeyHash = @KeyHash", connection))
				{
					command.Parameters.AddWithValue("@ReactionId", reactionId);
					command.Parameters.AddWithValue("@KeyHash", KeyHash(key));
					object value = command.ExecuteScalar();
					return value == null || value == DBNull.Value ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
				}
			}
		}

		protected internal override async Task MarkEventsAsElidedCoreAsync(long[] dairyIds, int reactionId, DateTime timestamp)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			ArgumentNullException.ThrowIfNull(dairyIds);
			if (dairyIds.Length == 0) return;

			string journalTable = EventJournalClient.ActorName;

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				await connection.OpenAsync();
				using (MySqlTransaction transaction = await connection.BeginTransactionAsync())
				{
					try
					{
						using (MySqlCommand clearCmd = new MySqlCommand($"DELETE FROM {EventElisionBufferTable}", connection, transaction))
						{
							await clearCmd.ExecuteNonQueryAsync();
						}

						const int BATCH_SIZE = 1000;
						int totalBatches = (dairyIds.Length + BATCH_SIZE - 1) / BATCH_SIZE;

						StringBuilder sql = new StringBuilder();
						for (int batch = 0; batch < totalBatches; batch++)
						{
							int startIdx = batch * BATCH_SIZE;
							int endIdx = Math.Min(startIdx + BATCH_SIZE, dairyIds.Length);
							int batchCount = endIdx - startIdx;

							sql.Append($"INSERT INTO {EventElisionBufferTable} (DiaryId, ReactionId, Timestamp) VALUES ");

							for (int i = 0; i < batchCount; i++)
							{
								if (i > 0) sql.Append(", ");
								sql.Append($"(@DiaryId{i}, @ReactionId, @Timestamp)");
							}

							using (MySqlCommand command = new MySqlCommand(sql.ToString(), connection, transaction))
							{
								command.Parameters.AddWithValue("@ReactionId", reactionId);
								command.Parameters.AddWithValue("@Timestamp", timestamp.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));

								for (int i = 0; i < batchCount; i++)
								{
									command.Parameters.AddWithValue($"@DiaryId{i}", dairyIds[startIdx + i]);
								}

								await command.ExecuteNonQueryAsync();
							}
							sql.Clear();
						}

						string commitSql = $@"
							INSERT INTO {EventElisionTable} (DiaryId, ReactionId, Timestamp)
							SELECT DiaryId, ReactionId, Timestamp FROM {EventElisionBufferTable};
							UPDATE `{journalTable}` SET Skip = 1 WHERE id IN (SELECT DiaryId FROM {EventElisionBufferTable});
						";

						using (MySqlCommand commitCmd = new MySqlCommand(commitSql, connection, transaction))
						{
							await commitCmd.ExecuteNonQueryAsync();
						}

						await transaction.CommitAsync();
					}
					catch
					{
						await transaction.RollbackAsync();
						throw;
					}
				}
			}
		}

		protected internal override void GetElidedEventsByReaction(int reactionId, List<long> result)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			ArgumentNullException.ThrowIfNull(result);

			result.Clear();

			string sql = $"SELECT DiaryId FROM {EventElisionTable} WHERE ReactionId = @ReactionId ORDER BY DiaryId";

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
							while (reader.Read())
							{
								result.Add(reader.GetInt64(0));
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

		protected internal override async Task GetElidedEventsByReactionAsync(int reactionId, List<long> result)
		{
			if (reactionId <= 0) throw new LanguageException($"ReactionId {reactionId} must be greater than zero.");
			ArgumentNullException.ThrowIfNull(result);

			result.Clear();

			string sql = $"SELECT DiaryId FROM {EventElisionTable} WHERE ReactionId = @ReactionId ORDER BY DiaryId";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@ReactionId", reactionId);
						using (MySqlDataReader reader = (MySqlDataReader)await command.ExecuteReaderAsync())
						{
							while (await reader.ReadAsync())
							{
								result.Add(reader.GetInt64(0));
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

		protected internal override void GetElidedEventsInRange(long fromDairyId, long toDairyId, HashSet<long> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();

			string sql = $@"
				SELECT DiaryId
				FROM {EventElisionTable}
				WHERE DiaryId >= @FromDairyId AND DiaryId <= @ToDairyId
			";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@FromDairyId", fromDairyId);
						command.Parameters.AddWithValue("@ToDairyId", toDairyId);
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							while (reader.Read())
							{
								result.Add(reader.GetInt64(0));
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

		protected internal override async Task GetElidedEventsInRangeAsync(long fromDairyId, long toDairyId, HashSet<long> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();

			string sql = $@"
				SELECT DiaryId
				FROM {EventElisionTable}
				WHERE DiaryId >= @FromDairyId AND DiaryId <= @ToDairyId
			";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@FromDairyId", fromDairyId);
						command.Parameters.AddWithValue("@ToDairyId", toDairyId);
						using (MySqlDataReader reader = (MySqlDataReader)await command.ExecuteReaderAsync())
						{
							while (await reader.ReadAsync())
							{
								result.Add(reader.GetInt64(0));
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

		// Materialize v2 / Fase 3 — wire verb (d) DameElidedRange. Ordered by
		// (Timestamp, DiaryId) from EventElision.Timestamp (no new table, no
		// MarkingOrder autoincrement — signed 2026-05-13 PM).
		protected internal override void ReadElisionMarkersInRange(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();

			string sql = $@"
				SELECT DiaryId, ReactionId, Timestamp
				FROM {EventElisionTable}
				WHERE DiaryId >= @FromDairyId AND DiaryId <= @ToDairyId
				ORDER BY Timestamp, DiaryId";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					connection.Open();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@FromDairyId", fromDairyId);
						command.Parameters.AddWithValue("@ToDairyId", toDairyId);
						using (MySqlDataReader reader = command.ExecuteReader())
						{
							while (reader.Read())
							{
								result.Add(new MaterializationElisionMarker(
									reader.GetInt64(0),
									reader.GetInt32(1),
									reader.GetDateTime(2)));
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

		protected internal override async Task ReadElisionMarkersInRangeAsync(long fromDairyId, long toDairyId, List<MaterializationElisionMarker> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			if (fromDairyId <= 0) throw new LanguageException($"fromDairyId {fromDairyId} must be greater than zero.");
			if (toDairyId <= 0) throw new LanguageException($"toDairyId {toDairyId} must be greater than zero.");
			if (fromDairyId > toDairyId) throw new LanguageException($"fromDairyId {fromDairyId} must be less than or equal to toDairyId {toDairyId}.");

			result.Clear();

			string sql = $@"
				SELECT DiaryId, ReactionId, Timestamp
				FROM {EventElisionTable}
				WHERE DiaryId >= @FromDairyId AND DiaryId <= @ToDairyId
				ORDER BY Timestamp, DiaryId";

			using (MySqlConnection connection = new MySqlConnection(ConnectionString))
			{
				try
				{
					await connection.OpenAsync();
					using (MySqlCommand command = new MySqlCommand(sql, connection))
					{
						command.Parameters.AddWithValue("@FromDairyId", fromDairyId);
						command.Parameters.AddWithValue("@ToDairyId", toDairyId);
						using (MySqlDataReader reader = (MySqlDataReader)await command.ExecuteReaderAsync())
						{
							while (await reader.ReadAsync())
							{
								result.Add(new MaterializationElisionMarker(
									reader.GetInt64(0),
									reader.GetInt32(1),
									reader.GetDateTime(2)));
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
	}
}
