using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Puppeteer
{
	// The engine's metrics, published the way Choreography publishes its own
	// (ChoreographyDiagnostics): one Meter named after the framework, plain
	// System.Diagnostics.Metrics instruments, no dependency on any APM. A host that
	// wants them in its APM subscribes to the "Puppeteer" meter (OpenTelemetry
	// AddMeter("Puppeteer"), dotnet-counters, ...); with no listener the instruments
	// record nothing and cost a branch.
	//
	// They report the journal conditions an operator has to act on, beside the log and
	// console reports that announce each of them.
	internal static class PuppeteerDiagnostics
	{
		internal const string FrameworkSourceName = "Puppeteer";
		internal const string ActorNameTag = "puppeteer.actor.name";

		internal static readonly Meter FrameworkMeter = new Meter(FrameworkSourceName);

		// The local buffer's volume fell below its free-space floor and journal writes
		// wait for space: one count per pause, and how many actors are paused now.
		internal static readonly Counter<long> JournalWritePauses =
			FrameworkMeter.CreateCounter<long>("puppeteer.journal.write_pauses_total", unit: "{pauses}");
		internal static readonly UpDownCounter<long> JournalWritesPaused =
			FrameworkMeter.CreateUpDownCounter<long>("puppeteer.journal.writes_paused", unit: "{actors}");

		// A local buffer failed a write, was emptied into the canonical store and retired.
		internal static readonly Counter<long> JournalBufferBypasses =
			FrameworkMeter.CreateCounter<long>("puppeteer.journal.buffer_bypasses_total", unit: "{bypasses}");

		// An actor stopped serving because a journal write failed (fail-stop).
		internal static readonly Counter<long> ActorStops =
			FrameworkMeter.CreateCounter<long>("puppeteer.actor.stops_total", unit: "{stops}");

		// One copy of a FileSystem journal's active segment failed a write and was replaced
		// from the other one: a hardware error the journal survived.
		internal static readonly Counter<long> JournalCopiesLost =
			FrameworkMeter.CreateCounter<long>("puppeteer.journal.copies_lost_total", unit: "{copies}");

		// A journal was found damaged inside (a record failing its checksum with records
		// after it) and was not read past the damage.
		internal static readonly Counter<long> JournalsDamaged =
			FrameworkMeter.CreateCounter<long>("puppeteer.journal.damaged_total", unit: "{journals}");

		internal static KeyValuePair<string, object> ActorTag(string actorName) =>
			new KeyValuePair<string, object>(ActorNameTag, actorName);

		// A condition an operator has to act on, announced on the actor's logger and on the
		// console (which an injected logger may not reach). Reporting never becomes a second
		// failure: a logger or a console that throws is ignored. A null cause reports an
		// all-clear (Debug) rather than an error.
		internal static void ReportToOperator(IPuppeteerLogger logger, string headline, string message, Exception cause)
		{
			ArgumentNullException.ThrowIfNull(logger);
			ArgumentNullException.ThrowIfNull(headline);
			ArgumentNullException.ThrowIfNull(message);

			try
			{
				if (cause == null) logger.Debug($"[{headline}] {message}");
				else logger.Error($"[{headline}] {message}", cause);
			}
			catch (Exception)
			{
				System.Diagnostics.Debug.WriteLine($"[{headline}] {message}");
			}

			try
			{
				Console.Error.WriteLine($"[Puppeteer {headline}] {message}");
			}
			catch (Exception)
			{
				// The console may be unavailable on the host; the logger already has the report.
			}
		}
	}
}
