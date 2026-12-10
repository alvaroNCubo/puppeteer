using System.Runtime.CompilerServices;

// The transports and the StageManager kept the visibility they had inside the
// core: internal, because a concrete transport is not an extension point the
// framework offers -- a host picks one, it does not write one. Their tests
// drive them directly (queue lifecycle, channel resume, handshake framing are
// properties of a concrete transport, not of the abstraction in front of it),
// so the friend grant travels with the code it covers.
[assembly: InternalsVisibleTo("UnitTestChoreography")]
