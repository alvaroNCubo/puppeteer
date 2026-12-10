using System;
using System.Collections.Generic;
using Puppeteer;
using Puppeteer.EventSourcing.DB;
using Puppeteer.EventSourcing.Playbill;

namespace Ncubo.Puppeteer.Adapters.Sql
{
	// The host's single entry point into this adapter. Registration is explicit
	// and idempotent: call it once during start-up, before any storage is
	// configured, and DatabaseType.SQLServer / DatabaseType.MySQL become
	// available to the Diary, the Playbill and the fleet-wide actor listing.
	//
	// Nothing here is discovered by reflection. An adapter that installs itself
	// behind the host's back makes the reachable backend set depend on which
	// assemblies happen to be loaded, which is neither inspectable by a reader
	// nor visible to a trimmer.
	public static class SqlStorageAdapters
	{
		public static void Register()
		{
			StorageProviderRegistry.Register(DatabaseType.SQLServer, new SqlServerStorageProvider());
			StorageProviderRegistry.Register(DatabaseType.MySQL, new MySqlStorageProvider());
		}
	}

	internal sealed class SqlServerStorageProvider : IStorageProvider
	{
		public DiaryStorage CreateDiaryStorage(IActorEventJournalClient eventJournalClient, string connectionString)
		{
			ArgumentNullException.ThrowIfNull(eventJournalClient);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);

			return new DiaryStorageSQLServer(eventJournalClient, connectionString);
		}

		public PlaybillStore CreatePlaybillStore(string actorName, string connectionString, IPuppeteerLogger logger)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorName);
			ArgumentNullException.ThrowIfNull(connectionString);
			ArgumentNullException.ThrowIfNull(logger);

			return new PlaybillStoreSQLServer(actorName, connectionString, logger);
		}

		public IEnumerable<string> GetActorsToLoad(string connectionString, double minimumContributionPercent)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);

			return DiaryStorageSQLServer.GetActorsToLoad(connectionString, minimumContributionPercent);
		}
	}

	internal sealed class MySqlStorageProvider : IStorageProvider
	{
		public DiaryStorage CreateDiaryStorage(IActorEventJournalClient eventJournalClient, string connectionString)
		{
			ArgumentNullException.ThrowIfNull(eventJournalClient);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);

			return new DiaryStorageMySQL(eventJournalClient, connectionString);
		}

		public PlaybillStore CreatePlaybillStore(string actorName, string connectionString, IPuppeteerLogger logger)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorName);
			ArgumentNullException.ThrowIfNull(connectionString);
			ArgumentNullException.ThrowIfNull(logger);

			return new PlaybillStoreMySQL(actorName, connectionString, logger);
		}

		public IEnumerable<string> GetActorsToLoad(string connectionString, double minimumContributionPercent)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);

			return DiaryStorageMySQL.GetActorsToLoad(connectionString, minimumContributionPercent);
		}
	}
}
