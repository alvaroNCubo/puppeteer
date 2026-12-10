namespace Choreography.Theater
{
	// The kind of act a Verb performs. It belongs to the verb's definition, so the
	// caller never chooses between command and query at the call site.
	public enum VerbKind
	{
		Command,
		Query,
		CheckThenCommand
	}
}
