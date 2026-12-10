using System.Runtime.CompilerServices;

// Same policy as the other transport adapters: the topology and the
// subscription stay internal, and only the test assembly that checks them
// directly gets the friend grant.
[assembly: InternalsVisibleTo("UnitTestPuppeteerRabbitMq")]
