using System.Runtime.CompilerServices;

// Same policy as the other transport adapters: the producer configuration
// mapping stays internal, and only the test assembly that checks it directly
// gets the friend grant.
[assembly: InternalsVisibleTo("UnitTestPuppeteerKafka")]
