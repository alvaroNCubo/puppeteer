using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("UnitTestPuppeteer")]
[assembly: InternalsVisibleTo("Lab02BytesPerEvent")]
[assembly: InternalsVisibleTo("Lab04Tell")]
[assembly: InternalsVisibleTo("UnitTestChoreography")]
[assembly: InternalsVisibleTo("Choreography")]
[assembly: InternalsVisibleTo("UnitTestEShopOnPuppeteer")]
// The SQL Server / MySQL storage backends. They derive from the internal storage
// abstractions (DiaryStorage, PlaybillStore, EventElisionStorage, ...) and plug
// into the internal provider registry, so they need the same visibility they had
// while they lived here. The grant -- rather than a public storage SPI -- is what
// lets the drivers leave the core without turning "which backends exist" into
// published surface: a custom backend is still not an extension point, it is
// still a recompile, and the only thing that changed is which assembly holds it.
[assembly: InternalsVisibleTo("Ncubo.Puppeteer.Adapters.Sql")]

// The networked hosting adapter, which carries the StageManager. A Stage
// replicates the Performance's operational evidence, and the raw record and
// schema hooks it drives on the Playbill are internal -- replication is a
// framework concern, not something a host writes by hand.
[assembly: InternalsVisibleTo("Ncubo.Puppeteer.Adapters.Sockets")]
// The HTTP adapter reads the PerformError an exception carries (PerformError.TryFind).
[assembly: InternalsVisibleTo("Ncubo.Puppeteer.Adapters")]

[assembly: InternalsVisibleTo("UnitTestGrzybekOnPuppeteer")]

// The published labs of Papers 2 and 5, which live in the puppeteer-papers repository
// and build against a clone of the public mirror beside it. They are those papers'
// measuring instruments, so a reader who follows their README has to be able to compile
// them, and three of these were granted here until a port dropped them.
//
// BenchPaper2Bdn is the one that needs saying twice. It sweeps CompiledModePolicy over
// both engines, which is the comparison Paper 2 exists to make, and since the policy's
// setter became internal a friend grant is the only route to it. That is the route
// Actor.cs names: "writable only inside the framework and its friend test assemblies,
// because choosing the engine by hand is a test affordance". Production is untouched --
// Automatic remains the default and a V2 parametric command still compiles.
[assembly: InternalsVisibleTo("BenchPaper2Bdn")]
[assembly: InternalsVisibleTo("Lab05L3InprocSymmetric")]
[assembly: InternalsVisibleTo("Lab05L4PassiveConsumer")]
[assembly: InternalsVisibleTo("Lab05L5Offline")]
