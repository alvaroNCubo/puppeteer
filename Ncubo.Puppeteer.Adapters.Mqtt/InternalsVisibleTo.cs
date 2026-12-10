using System.Runtime.CompilerServices;

// Same policy as the other transport adapters: the channel, the connection and
// the channel store stay internal, and only the test assembly that drives them
// directly gets the friend grant.
[assembly: InternalsVisibleTo("UnitTestPuppeteerMqtt")]
