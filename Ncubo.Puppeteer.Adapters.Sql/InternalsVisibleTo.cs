using System.Runtime.CompilerServices;

// The backends kept the visibility they had inside the core: internal, because a
// custom backend is not an extension point the framework offers. Their tests
// construct them directly -- escaping rules, actor-name validation and follower
// rehydration are properties of a concrete backend, not of the facade in front of
// it -- so the friend grant travels with the code it covers.
[assembly: InternalsVisibleTo("UnitTestPuppeteer")]
