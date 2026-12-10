using System.Runtime.CompilerServices;

// Same policy as the networking adapter: the concrete transport is not an
// extension point, so its channel, stream and endpoint wrappers stay internal
// and only the test assembly that drives them directly gets the friend grant.
[assembly: InternalsVisibleTo("UnitTestPuppeteerIroh")]
