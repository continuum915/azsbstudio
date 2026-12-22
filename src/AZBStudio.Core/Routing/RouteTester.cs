using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Routing;

/// <summary>How one subscription treated the test message.</summary>
/// <param name="MatchedRule">The first rule that matched, or null.</param>
/// <param name="Reason">Why it matched or didn't (for no match, the reason from the first rule).</param>
public sealed record SubscriptionEvaluation(
    EntityPath Subscription,
    FilterOutcome Outcome,
    string? MatchedRule,
    string Reason,
    IReadOnlyList<(string Rule, FilterResult Result)> Rules);

/// <summary>Where a copy of the message comes to rest, and how it got there.</summary>
/// <param name="Via">Entities passed through before <see cref="Destination"/>, starting with the send target.</param>
/// <param name="Problem">Set when the copy is lost on the way (missing target, loop, too many hops).</param>
public sealed record RouteLanding(EntityPath Destination, IReadOnlyList<EntityPath> Via, string? Problem = null)
{
    public bool IsLost => Problem is not null;
}

public sealed record RouteTestResult(
    EntityPath Target,
    IReadOnlyList<RouteLanding> Landings,
    IReadOnlyList<SubscriptionEvaluation> Evaluations)
{
    public int LandsCount => Landings.Count(l => !l.IsLost);

    /// <summary>True when any filter couldn't be evaluated locally, so the result is a best guess.</summary>
    public bool HasUnknowns => Evaluations.Any(e => e.Outcome == FilterOutcome.Unknown);

    /// <summary>The target was added by name, so it may have subscriptions this app can't see.</summary>
    public bool IsPartial { get; init; }

    public string Summary => LandsCount switch
    {
        0 when IsPartial && Landings.Count == 0 => "Not known: this key can't list the topic's subscriptions",
        0 when Landings.Count > 0 => "Lost on the way",
        0 => "Nothing matches, so this message would be dropped",
        1 => "Lands in 1 place",
        var n => $"Lands in {n} places",
    };
}

/// <summary>Walks a test message through topics, subscriptions and forwards.</summary>
internal static class RouteTester
{
    public static RouteTestResult Run(RoutingGraph graph, EntityPath target, TestMessage message)
    {
        var landings = new List<RouteLanding>();
        var evaluations = new List<SubscriptionEvaluation>();
        Arrive(graph, target, message, [], 0, landings, evaluations, topLevel: true);
        return new RouteTestResult(target, landings, evaluations) { IsPartial = graph.Find(target)?.Settings?.AddedByName == true };
    }

    private static void Arrive(
        RoutingGraph graph,
        EntityPath at,
        TestMessage message,
        List<EntityPath> via,
        int forwards,
        List<RouteLanding> landings,
        List<SubscriptionEvaluation> evaluations,
        bool topLevel)
    {
        // Only auto-forwards count as hops; a topic handing a message to its subscriptions doesn't.
        if (forwards > RoutingGraph.MaxHops)
        {
            landings.Add(new RouteLanding(at, via, $"More than {RoutingGraph.MaxHops} forward hops; Service Bus drops it"));
            return;
        }

        if (via.Contains(at))
        {
            landings.Add(new RouteLanding(at, via, "Forward loop"));
            return;
        }

        var entity = graph.Find(at);
        if (entity is null)
        {
            landings.Add(new RouteLanding(at, via, $"'{at}' doesn't exist"));
            return;
        }

        var here = new List<EntityPath>(via) { at };
        switch (entity.Settings)
        {
            case TopicSettings:
                foreach (var sub in graph.SubscriptionsOf(at.Name))
                {
                    var eval = Evaluate(sub, message);
                    if (topLevel || evaluations.All(e => e.Subscription != sub.Path))
                    {
                        evaluations.Add(eval);
                    }

                    if (eval.Outcome == FilterOutcome.NoMatch)
                    {
                        continue;
                    }

                    var rule = (sub.Settings as SubscriptionSettings)?.Rules.FirstOrDefault(r => r.Name == eval.MatchedRule);
                    var copy = SqlFilter.ApplyAction(rule?.Action, message);
                    Arrive(graph, sub.Path, copy, here, forwards, landings, evaluations, topLevel: false);
                }

                break;

            case ReceivableSettings r when EntitySettings.NormalizeForwardTarget(r.ForwardTo) is { } next:
                var nextPath = graph.FindTopLevel(next)?.Path ?? EntityPath.Queue(next);
                Arrive(graph, nextPath, message, here, forwards + 1, landings, evaluations, topLevel: false);
                break;

            default:
                landings.Add(new RouteLanding(at, via));
                break;
        }
    }

    private static SubscriptionEvaluation Evaluate(EntityDescriptor sub, TestMessage message)
    {
        var rules = (sub.Settings as SubscriptionSettings)?.Rules ?? [];
        if (sub.Settings?.AddedByName == true)
        {
            return new SubscriptionEvaluation(sub.Path, FilterOutcome.Unknown, null, "Its rules aren't known: this key can't read them", []);
        }

        if (rules.Count == 0)
        {
            return new SubscriptionEvaluation(sub.Path, FilterOutcome.NoMatch, null, "Has no rules", []);
        }

        var results = rules.Select(r => (r.Name, FilterEvaluator.Evaluate(r.Filter, message))).ToList();
        var match = results.FirstOrDefault(r => r.Item2.Outcome == FilterOutcome.Match);
        if (match.Name is not null)
        {
            return new SubscriptionEvaluation(sub.Path, FilterOutcome.Match, match.Name, match.Item2.Reason, results);
        }

        var unknown = results.FirstOrDefault(r => r.Item2.Outcome == FilterOutcome.Unknown);
        if (unknown.Name is not null)
        {
            return new SubscriptionEvaluation(sub.Path, FilterOutcome.Unknown, unknown.Name, unknown.Item2.Reason, results);
        }

        return new SubscriptionEvaluation(sub.Path, FilterOutcome.NoMatch, null, results[0].Item2.Reason, results);
    }
}
