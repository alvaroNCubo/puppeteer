using System;
using System.Collections.Generic;
using Puppeteer;
using Puppeteer.EventSourcing.Follower;

namespace Choreography.Theater
{
	// A Reaction declared as a type, the way a Role declares verbs: the type can be read,
	// reflected and reused, while each host that observes it holds its own Reaction over
	// its own journal. THost is the surface the reaction is written for -- PerformanceV2,
	// or StageManagerV2 -- and that host's Reacts<T>() is the only one that accepts it.
	//
	// The reaction itself is written with the same fluent API an on-the-fly reaction uses
	// (Reactions.DefineReaction), so both forms produce the same engine Reaction and
	// nothing downstream tells them apart. The engine's Reaction is not generic, so the
	// two names do not collide.
	//
	// A concrete reaction has a public parameterless constructor: a host takes it with
	// Reacts<T>(), and a manifest creates it again without any host.
	public abstract class Reaction<THost> : IReactionDefinition where THost : class
	{
		private readonly List<VerbExpectation> expectations = new List<VerbExpectation>();
		private bool defined;

		protected Reaction()
		{
			Name = GetType().Name;
		}

		public string Name { get; }

		public IReadOnlyList<VerbExpectation> Expectations => expectations;

		protected abstract void Define(ReactionModeBuilder reaction);

		internal void DefineOn(ReactionModeBuilder reaction)
		{
			ArgumentNullException.ThrowIfNull(reaction);
			Define(reaction);
			defined = true;
		}

		void IReactionDefinition.DefineOn(ReactionModeBuilder reaction) => DefineOn(reaction);

		// The verb a Seek is meant to recognise, named through the compiler. The role is
		// created as a declaration only to name the verb; nothing is staged or performed.
		internal void Expect<TRole>(string seek, Func<TRole, Verb> verb) where TRole : Role, new()
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(seek);
			ArgumentNullException.ThrowIfNull(verb);

			Verb expected = verb(new TRole());
			if (expected == null || expected.Role == null)
			{
				throw new LanguageException($"Reaction '{Name}': the verb expected by Seek '{seek}' must be a verb property of role '{typeof(TRole).Name}'.");
			}
			AddExpectation(new VerbExpectation(seek, expected.Role.Name, expected.Name));
		}

		// Expectations describe the declaration, so they are fixed once a host installed it.
		internal void AddExpectation(VerbExpectation expectation)
		{
			ArgumentNullException.ThrowIfNull(expectation);
			if (defined) throw new LanguageException($"Reaction '{Name}' is already installed on a host; declare what its Seeks expect in its constructor.");
			expectations.Add(expectation);
		}
	}

	public sealed record VerbExpectation(string Seek, string Role, string Verb);

	public static class PerformanceReactionExpectations
	{
		// The verb a Seek is meant to recognise, named through the compiler. Offered for the
		// hosts that play roles: a PerformanceV2 here, a StageManagerV2 next to it.
		public static void Expects<TRole>(this Reaction<PerformanceV2> reaction, string seek, Func<TRole, Verb> verb) where TRole : Role, new()
		{
			ArgumentNullException.ThrowIfNull(reaction);
			reaction.Expect(seek, verb);
		}
	}
}
