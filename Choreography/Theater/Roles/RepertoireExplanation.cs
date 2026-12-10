using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Puppeteer;
using Puppeteer.EventSourcing;
using Puppeteer.EventSourcing.Follower;

namespace Choreography.Theater
{
	// What a Performance can recognise in what it can do. Three sources meet here:
	//   - the verbs of the roles it plays, known before any of them is performed;
	//   - the Actions its journal holds that no declared verb accounts for (the commands
	//     written on the fly with Using(...).Perform*);
	//   - the Seeks of every Reaction it holds, declared as a type or on the fly.
	// For each Seek it reports which of those the Seek's patterns recognise, and which
	// parameter each $-capture reads, as decided by the matcher that decides it for the
	// journal. A Seek keeps its label: the label says what the author meant, the
	// explanation says what the patterns actually recognise.
	public sealed record RepertoireExplanation(
		string Performance,
		IReadOnlyList<DeclaredVerb> Verbs,
		IReadOnlyList<UndeclaredAction> UndeclaredActions,
		IReadOnlyList<ExplainedReaction> Reactions)
	{
		private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
		{
			WriteIndented = true,
			PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
			DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
		};

		public string ToJson()
		{
			return JsonSerializer.Serialize(this, JsonOptions);
		}
	}

	// A verb of a played role. ActionId is set once the verb has been performed and its
	// Action is in the journal.
	public sealed record DeclaredVerb(string Role, string Verb, string Kind, string Parameters, string Body, int? ActionId);

	public sealed record UndeclaredAction(int ActionId, string Parameters, string Body);

	public sealed record ExplainedReaction(string Name, bool Declared, IReadOnlyList<ExplainedSeek> Seeks);

	// Recognises lists what the Seek's patterns recognise; Undecided lists what the matcher
	// could not decide statically, with its reason (typically a capture over a value the
	// body computes, which needs an Eval parameter); Expects lists the verbs the definition said
	// the Seek is meant to recognise, with whether it does.
	public sealed record ExplainedSeek(
		string Label,
		IReadOnlyList<string> OnMatch,
		IReadOnlyList<Recognised> Recognises,
		IReadOnlyList<Undecided> Undecided,
		IReadOnlyList<ExpectationCheck> Expects);

	// Source is "Role.Verb" for a declared verb, "Action #n" for an undeclared one. Each
	// capture maps to "@parameter" when it reads one, or to the value it holds otherwise.
	public sealed record Recognised(string Source, IReadOnlyDictionary<string, string> Captures);

	public sealed record Undecided(string Source, string Reason);

	public sealed record ExpectationCheck(string Verb, string Status);

	public partial class PerformanceV2
	{
		public RepertoireExplanation ExplainRepertoire()
		{
			return RepertoireExplainer.Explain(Name, actorV2.Handler, actorV2.Reactions, Roles, Definitions);
		}
	}

	// The explanation of any host that plays roles and reacts: a PerformanceV2 or a Stage.
	internal static class RepertoireExplainer
	{
		internal static RepertoireExplanation Explain(string hostName, ActorHandler handler, IEnumerable<Reaction> hostReactions,
			IReadOnlyList<Role> roles, IReadOnlyList<IReactionDefinition> declared)
		{
			ArgumentNullException.ThrowIfNull(hostName);
			ArgumentNullException.ThrowIfNull(handler);
			ArgumentNullException.ThrowIfNull(hostReactions);
			ArgumentNullException.ThrowIfNull(roles);
			ArgumentNullException.ThrowIfNull(declared);

			List<(DeclaredVerb Entry, string Declarations)> verbs = new List<(DeclaredVerb, string)>();
			HashSet<Type> seenRoles = new HashSet<Type>();
			IReadOnlyList<ActorHandler.CommandCacheEntry> actions = handler.JournaledActions();
			HashSet<int> accounted = new HashSet<int>();

			foreach (Role role in roles.SelectMany(r => r.Facets))
			{
				if (!seenRoles.Add(role.GetType())) continue;
				foreach (Verb verb in role.Verbs)
				{
					string declarations = Parameters.CanonicalDeclarationsToParametersString(verb.ParametersText);
					string canonical = handler.CanonicalBody(verb.Body, declarations);
					ActorHandler.CommandCacheEntry action = canonical == null ? null : actions.FirstOrDefault(a => a.Script == canonical);
					if (action != null) accounted.Add(action.Id);
					verbs.Add((new DeclaredVerb(role.Name, verb.Name, verb.Kind.ToString(), verb.ParametersText, verb.Body, action?.Id), declarations));
				}
			}

			List<UndeclaredAction> undeclared = actions
				.Where(a => !accounted.Contains(a.Id))
				.Select(a => new UndeclaredAction(a.Id, a.ParameterDeclarations, a.Script.TrimEnd()))
				.ToList();

			Dictionary<string, IReactionDefinition> definitions = declared.ToDictionary(d => d.Name, StringComparer.Ordinal);

			List<ExplainedReaction> reactions = new List<ExplainedReaction>();
			foreach (Reaction reaction in hostReactions)
			{
				definitions.TryGetValue(reaction.Name, out IReactionDefinition definition);
				List<ExplainedSeek> seeks = new List<ExplainedSeek>();
				foreach (ReactionEngine seek in reaction.ReactionEnginesOrEmpty)
				{
					List<Recognised> recognised = new List<Recognised>();
					List<Undecided> undecided = new List<Undecided>();

					foreach ((DeclaredVerb verb, string declarations) in verbs)
					{
						Explain(handler, seek, verb.Role + "." + verb.Verb, verb.Body, declarations, recognised, undecided);
					}
					foreach (UndeclaredAction action in undeclared)
					{
						Explain(handler, seek, "Action #" + action.ActionId.ToString(CultureInfo.InvariantCulture), action.Body, action.Parameters, recognised, undecided);
					}

					List<ExpectationCheck> expects = definition == null
						? new List<ExpectationCheck>()
						: definition.Expectations
							.Where(e => string.Equals(e.Seek, seek.PatternDescription, StringComparison.Ordinal))
							.Select(e => Check(e, verbs, recognised))
							.ToList();

					seeks.Add(new ExplainedSeek(seek.PatternDescription, OnMatchTexts(seek), recognised, undecided, expects));
				}

				foreach (VerbExpectation orphan in definition?.Expectations.Where(e => seeks.All(s => s.Label != e.Seek)) ?? Enumerable.Empty<VerbExpectation>())
				{
					throw new LanguageException($"Reaction '{reaction.Name}' expects verb '{orphan.Role}.{orphan.Verb}' at Seek '{orphan.Seek}', but it declares no Seek with that label.");
				}

				reactions.Add(new ExplainedReaction(reaction.Name, definition != null, seeks));
			}

			return new RepertoireExplanation(hostName, verbs.Select(v => v.Entry).ToList(), undeclared, reactions);
		}

		private static void Explain(ActorHandler handler, ReactionEngine seek, string source, string body, string declarations,
			List<Recognised> recognised, List<Undecided> undecided)
		{
			VerbRecognition recognition = handler.RecognizeVerb(seek, body, declarations);
			if (recognition.Refusal != null)
			{
				undecided.Add(new Undecided(source, recognition.Refusal));
				return;
			}
			if (!recognition.Admitted) return;

			Dictionary<string, string> captures = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (CaptureBinding binding in recognition.Captures)
			{
				captures[binding.Capture] = binding.Parameter != null
					? "@" + binding.Parameter
					: Convert.ToString(binding.Value, CultureInfo.InvariantCulture) ?? "null";
			}
			recognised.Add(new Recognised(source, captures));
		}

		private static ExpectationCheck Check(VerbExpectation expectation, List<(DeclaredVerb Entry, string Declarations)> verbs, List<Recognised> recognised)
		{
			string name = expectation.Role + "." + expectation.Verb;
			if (!verbs.Any(v => v.Entry.Role == expectation.Role && v.Entry.Verb == expectation.Verb))
			{
				return new ExpectationCheck(name, "role not played by this performance");
			}
			return new ExpectationCheck(name, recognised.Any(r => r.Source == name) ? "recognised" : "NOT recognised by the Seek's patterns");
		}

		private static IReadOnlyList<string> OnMatchTexts(ReactionEngine seek)
		{
			List<string> texts = new List<string>();
			for (int i = 0; i < seek.Patterns.Count; i++) texts.Add(seek.Patterns[i].Text);
			return texts;
		}
	}
}
