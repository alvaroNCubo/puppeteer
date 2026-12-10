using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Puppeteer.EventSourcing.Playbill;

namespace Puppeteer.EventSourcing.DB
{
	// One backend family behind a single DatabaseType: the actor's journal, the
	// Performance's operational evidence, and the fleet-wide listing that answers
	// which actors a host should load. The three travel together because they are
	// answered by the SAME backend against the SAME connection string, and because
	// each concrete family already builds its own siblings internally.
	//
	// The seam exists so the portable core can name a backend it does not contain.
	// A backend that needs a database driver drags that driver into every assembly
	// that references the core, and the core is meant to run where no such driver
	// exists -- a browser sandbox, a phone, a small device. Hoisting the contract
	// here and leaving the implementation in an adapter keeps the reference graph
	// honest: the core depends on the shape of a storage backend, never on a
	// particular one.
	//
	// The in-core backends (in-memory, file system, plain text) are NOT routed
	// through the registry. They carry no external dependency, so there is nothing
	// to remove and no reason to make their availability a runtime question.
	internal interface IStorageProvider
	{
		DiaryStorage CreateDiaryStorage(IActorEventJournalClient eventJournalClient, string connectionString);

		PlaybillStore CreatePlaybillStore(string actorName, string connectionString, IPuppeteerLogger logger);

		IEnumerable<string> GetActorsToLoad(string connectionString, double minimumContributionPercent);
	}

	// Registration is explicit: a host references an adapter and calls its public
	// registration entry point during start-up. Nothing scans for adapters, so the
	// set of reachable backends is exactly the set the host chose to link, and a
	// trimmer or an ahead-of-time compiler can see that choice.
	internal static class StorageProviderRegistry
	{
		private static readonly ConcurrentDictionary<DatabaseType, IStorageProvider> providers =
			new ConcurrentDictionary<DatabaseType, IStorageProvider>();

		// Idempotent by design. A host may register during start-up while a test
		// fixture registers again per class; re-registering the same backend must
		// be a no-op rather than a race or a throw.
		internal static void Register(DatabaseType dbType, IStorageProvider provider)
		{
			ArgumentNullException.ThrowIfNull(provider);

			providers[dbType] = provider;
		}

		internal static bool TryGet(DatabaseType dbType, out IStorageProvider provider)
		{
			return providers.TryGetValue(dbType, out provider);
		}

		// Asking for a backend nobody registered is a configuration mistake with a
		// single fix, so the message carries the fix rather than the symptom.
		internal static IStorageProvider Require(DatabaseType dbType)
		{
			if (providers.TryGetValue(dbType, out IStorageProvider provider))
				return provider;

			throw new LanguageException(
				$"No storage provider is registered for DatabaseType '{dbType}'. The SQLServer and MySQL backends " +
				"ship in the Ncubo.Puppeteer.Adapters.Sql assembly so that the core carries no database driver: " +
				"reference that assembly and call SqlStorageAdapters.Register() once during host start-up, before " +
				"any storage is configured.");
		}
	}
}
