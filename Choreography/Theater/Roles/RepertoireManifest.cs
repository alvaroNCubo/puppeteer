using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Puppeteer;
using Puppeteer.EventSourcing.DB;

namespace Choreography.Theater
{
	// Prepares the memory a repertoire's verbs run over (the slots its upgrade keeps), so a
	// manifest can resolve verb bodies without the host that normally runs that upgrade.
	public interface IRepertoireMemory
	{
		void Prepare(PerformanceV2 performance);
	}

	// An assembly opts in to being read as a repertoire. Nothing scans an assembly that
	// does not carry it. The memory type has a public parameterless constructor.
	[AttributeUsage(AttributeTargets.Assembly)]
	public sealed class PuppeteerRepertoireAttribute : Attribute
	{
		public PuppeteerRepertoireAttribute(Type memory)
		{
			ArgumentNullException.ThrowIfNull(memory);
			if (!typeof(IRepertoireMemory).IsAssignableFrom(memory))
			{
				throw new ArgumentException($"'{memory.Name}' does not implement {nameof(IRepertoireMemory)}.", nameof(memory));
			}
			Memory = memory;
		}

		public Type Memory { get; }
	}

	// The explanation of a repertoire without a host and without a journal: a scratch
	// in-memory Performance prepares the memory, plays every role and reacts with every
	// reaction definition, and explains itself. Only types are read and constructed --
	// declarations, never a verb -- so what it reports is what the declarations say, the
	// same thing a Performance that plays them would report before its first act.
	public static class RepertoireManifest
	{
		public static RepertoireExplanation Explain(Assembly assembly)
		{
			ArgumentNullException.ThrowIfNull(assembly);

			PuppeteerRepertoireAttribute optIn = assembly.GetCustomAttribute<PuppeteerRepertoireAttribute>();
			if (optIn == null)
			{
				throw new LanguageException($"Assembly '{assembly.GetName().Name}' is not a repertoire. Mark it with [assembly: PuppeteerRepertoire(typeof(...))].");
			}
			IRepertoireMemory memory = (IRepertoireMemory)Activator.CreateInstance(optIn.Memory);
			return Explain(assembly.GetTypes(), memory);
		}

		public static RepertoireExplanation Explain(IEnumerable<Type> types, IRepertoireMemory memory)
		{
			ArgumentNullException.ThrowIfNull(types);
			ArgumentNullException.ThrowIfNull(memory);

			List<Type> candidates = types.Where(t => !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) != null).ToList();
			Role[] roles = candidates.Where(t => typeof(Role).IsAssignableFrom(t)).Select(t => (Role)Activator.CreateInstance(t)).ToArray();
			// Reactions written for any host -- a PerformanceV2 or a Stage -- are explained the
			// same way: the definition drives Reactions.DefineReaction whatever its host type.
			IReactionDefinition[] definitions = candidates.Where(t => typeof(IReactionDefinition).IsAssignableFrom(t)).Select(t => (IReactionDefinition)Activator.CreateInstance(t)).ToArray();
			Assembly[] domains = roles.SelectMany(r => r.Domains).Distinct().ToArray();

			using PerformanceV2 scratch = new PerformanceV2("repertoire_manifest_" + Guid.NewGuid().ToString("N").Substring(0, 8), domains);
			scratch.ConfigureStorage(DatabaseType.IN_MEMORY, "memory");
			scratch.Start();
			memory.Prepare(scratch);
			scratch.Plays(roles);
			scratch.Install(definitions);
			return scratch.ExplainRepertoire();
		}
	}
}
