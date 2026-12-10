using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Puppeteer;

namespace Choreography.Theater
{
	// The roles a host plays: a PerformanceV2 or a Stage. Declaring and staging a role is
	// the same on both; only where its verbs then execute differs (IVerbHost).
	internal sealed class PlayedRoles
	{
		private readonly List<Role> roles = new List<Role>();
		private readonly object gate = new object();

		// Every domain a role knows must be one the host loads: a role selects verbs over
		// repertoires the actor already has, it never brings a repertoire of its own.
		internal void Add(string host, Assembly[] loaded, Role[] attach)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(host);
			ArgumentNullException.ThrowIfNull(loaded);
			ArgumentNullException.ThrowIfNull(attach);

			foreach (Role role in attach)
			{
				ArgumentNullException.ThrowIfNull(role);
				if (role.IsStaged) throw new LanguageException($"Role '{role.Name}' is a staged copy. Declare the role, not the result of As<>() or Via<>().");
				foreach (Role facet in role.Facets) Role.RequireParameterless(facet.GetType());

				foreach (Assembly domain in role.Domains)
				{
					if (Array.IndexOf(loaded, domain) < 0)
					{
						throw new LanguageException($"{host} does not load domain '{domain.GetName().Name}', which role '{role.Name}' requires.");
					}
				}

				lock (gate) roles.Add(role);
			}
		}

		internal IReadOnlyList<Role> All
		{
			get { lock (gate) return roles.ToArray(); }
		}

		// A fresh, unstaged copy of the declared TRole: declared on its own or as a facet of
		// a composed role. The copy is made from the declared role's concrete type, so asking
		// for a base type of a hierarchy dispatches the derived role's overrides.
		internal TRole Fresh<TRole>(string host) where TRole : Role
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(host);

			Role declared;
			lock (gate) declared = roles.SelectMany(r => r.Facets).OfType<TRole>().FirstOrDefault();
			if (declared == null)
			{
				throw new LanguageException($"{host} has no role '{typeof(TRole).Name}'. Declare it with Plays<{typeof(TRole).Name}>() or through a role that composes it.");
			}
			return (TRole)declared.Fresh();
		}
	}
}
