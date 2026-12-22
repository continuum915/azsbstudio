using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Routing;

public enum EdgeKind
{
    /// <summary>Auto-forward (ForwardTo).</summary>
    Forward,

    /// <summary>Dead-lettered messages forwarded (ForwardDeadLetteredMessagesTo).</summary>
    DeadLetter,
}

/// <summary>Something that sends messages to an entity: a queue or subscription forwarding here.</summary>
public sealed record InboundEdge(EntityPath Source, EdgeKind Kind);

public enum ChainEnd
{
    /// <summary>The last hop holds messages (no further forward).</summary>
    Holds,

    /// <summary>The forward target doesn't exist.</summary>
    Missing,

    /// <summary>The chain visits an entity it already passed through.</summary>
    Loop,

    /// <summary>More than <see cref="RoutingGraph.MaxHops"/> forwards; Service Bus drops the message.</summary>
    TooManyHops,
}

/// <summary>Where a forward chain goes, hop by hop. <see cref="Hops"/> starts with the first target.</summary>
public sealed record ForwardChain(IReadOnlyList<string> Hops, ChainEnd End, string? MissingTarget = null)
{
    public bool IsEmpty => Hops.Count == 0 && End == ChainEnd.Holds;

    public bool IsBroken => End != ChainEnd.Holds;
}

/// <summary>A subscription's routing: its rules, where it forwards, and where its dead letters go.</summary>
public sealed record SubscriptionRoute(
    EntityPath Subscription,
    IReadOnlyList<RuleSettings> Rules,
    ForwardChain Forward,
    ForwardChain DeadLetter);

public enum ProblemSeverity
{
    Warning,
    Error,
}

public sealed record RoutingProblem(EntityPath Entity, ProblemSeverity Severity, string Message);

/// <summary>
/// The namespace's routing: who forwards where, what each subscription filters on, and what's broken.
/// Built from cached entity settings, so it works offline and costs no extra calls.
/// </summary>
public sealed class RoutingGraph
{
    /// <summary>Service Bus allows at most four auto-forward hops.</summary>
    public const int MaxHops = 4;

    /// <summary>Dead-letter counts at or above this are reported as build-up.</summary>
    public const long DeadLetterThreshold = 1;

    private readonly Dictionary<string, EntityDescriptor> _topLevel = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<EntityDescriptor>> _subscriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<InboundEdge>> _inbound = new(StringComparer.OrdinalIgnoreCase);

    public RoutingGraph(IEnumerable<EntityDescriptor> entities)
    {
        ArgumentNullException.ThrowIfNull(entities);
        foreach (var e in entities)
        {
            switch (e.Path.Kind)
            {
                case EntityKind.Queue or EntityKind.Topic:
                    _topLevel[e.Path.Name] = e;
                    break;
                case EntityKind.Subscription:
                    if (!_subscriptions.TryGetValue(e.Path.Topic!, out var list))
                    {
                        _subscriptions[e.Path.Topic!] = list = [];
                    }

                    list.Add(e);
                    break;
            }

            if (e.Settings is ReceivableSettings r)
            {
                AddInbound(r.ForwardTo, e.Path, EdgeKind.Forward);
                AddInbound(r.ForwardDeadLetteredMessagesTo, e.Path, EdgeKind.DeadLetter);
            }
        }

        foreach (var list in _subscriptions.Values)
        {
            list.Sort((a, b) => string.Compare(a.Path.Name, b.Path.Name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public bool Exists(string name) => _topLevel.ContainsKey(name);

    /// <summary>Every queue and topic, in no particular order.</summary>
    public IEnumerable<EntityDescriptor> TopLevel => _topLevel.Values;

    /// <summary>Queue and topic names, sorted, for forward-target suggestions.</summary>
    public IReadOnlyList<string> TopLevelNames => [.. _topLevel.Keys.Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Queues and subscriptions that forward to this queue or topic, sorted by path.</summary>
    public IReadOnlyList<InboundEdge> Inbound(string name) =>
        _inbound.TryGetValue(name, out var list)
            ? [.. list.OrderBy(e => e.Kind).ThenBy(e => e.Source.ToString(), StringComparer.OrdinalIgnoreCase)]
            : [];

    public IReadOnlyList<EntityDescriptor> SubscriptionsOf(string topic) =>
        _subscriptions.TryGetValue(topic, out var list) ? list : [];

    /// <summary>Follows ForwardTo (or the dead-letter forward, for the first hop) from an entity.</summary>
    public ForwardChain Follow(EntityPath start, EdgeKind firstEdge = EdgeKind.Forward)
    {
        var settings = Find(start)?.Settings as ReceivableSettings;
        var first = firstEdge == EdgeKind.Forward ? settings?.ForwardTo : settings?.ForwardDeadLetteredMessagesTo;
        return FollowFrom(EntitySettings.NormalizeForwardTarget(first), start.Kind == EntityKind.Queue ? start.Name : null);
    }

    /// <summary>Follows a chain from a named target (a queue or topic) onward.</summary>
    public ForwardChain FollowFrom(string? target, string? origin = null)
    {
        var hops = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (origin is not null)
        {
            visited.Add(origin);
        }

        while (target is not null)
        {
            if (hops.Count >= MaxHops)
            {
                return new ForwardChain(hops, ChainEnd.TooManyHops);
            }

            if (!_topLevel.TryGetValue(target, out var entity))
            {
                hops.Add(target);
                return new ForwardChain(hops, ChainEnd.Missing, target);
            }

            hops.Add(entity.Path.Name);
            if (!visited.Add(entity.Path.Name))
            {
                return new ForwardChain(hops, ChainEnd.Loop);
            }

            // A topic fans out through its subscriptions; the chain view stops there.
            target = entity.Settings is QueueSettings q ? EntitySettings.NormalizeForwardTarget(q.ForwardTo) : null;
        }

        return new ForwardChain(hops, ChainEnd.Holds);
    }

    /// <summary>Per-subscription routes for a topic.</summary>
    public IReadOnlyList<SubscriptionRoute> Routes(string topic) =>
        [.. SubscriptionsOf(topic).Select(s => new SubscriptionRoute(
            s.Path,
            (s.Settings as SubscriptionSettings)?.Rules ?? [],
            Follow(s.Path, EdgeKind.Forward),
            Follow(s.Path, EdgeKind.DeadLetter)))];

    /// <summary>Simulates sending a message to a queue or topic.</summary>
    public RouteTestResult Test(EntityPath target, TestMessage message) => RouteTester.Run(this, target, message);

    /// <summary>
    /// Broken forwards, forward loops, subscriptions that can never receive, and dead-letter build-up
    /// (when counts are supplied).
    /// </summary>
    public IReadOnlyList<RoutingProblem> Problems(Func<EntityPath, EntityRuntimeCounts?>? counts = null)
    {
        var problems = new List<RoutingProblem>();
        var all = _topLevel.Values.Concat(_subscriptions.Values.SelectMany(l => l));
        foreach (var e in all)
        {
            if (e.Settings is ReceivableSettings r)
            {
                var fwd = EntitySettings.NormalizeForwardTarget(r.ForwardTo);
                if (fwd is not null && !_topLevel.ContainsKey(fwd))
                {
                    problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Error, $"Forwards to '{fwd}', which doesn't exist"));
                }
                else if (fwd is not null)
                {
                    var chain = Follow(e.Path);
                    if (chain.End == ChainEnd.Loop)
                    {
                        problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Error, $"Forward loop: {string.Join(" → ", chain.Hops)}"));
                    }
                    else if (chain.End == ChainEnd.TooManyHops)
                    {
                        problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Error, $"Forward chain is longer than {MaxHops} hops"));
                    }
                    else if (chain.End == ChainEnd.Missing)
                    {
                        problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Error, $"Forward chain ends at '{chain.MissingTarget}', which doesn't exist"));
                    }
                }

                var dlq = EntitySettings.NormalizeForwardTarget(r.ForwardDeadLetteredMessagesTo);
                if (dlq is not null && !_topLevel.ContainsKey(dlq))
                {
                    problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Error, $"Dead letters go to '{dlq}', which doesn't exist"));
                }
            }

            if (e.Settings is SubscriptionSettings { AddedByName: not true } s)
            {
                if (s.Rules.Count == 0)
                {
                    problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Warning, "Has no rules, so it never receives messages"));
                }
                else if (s.Rules.All(rule => rule.Filter.Kind == FilterKind.False))
                {
                    problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Warning, "Only has FALSE filters, so it never receives messages"));
                }
            }

            if (counts?.Invoke(e.Path) is { } c && c.DeadLetter >= DeadLetterThreshold && e.Path.Kind != EntityKind.Topic)
            {
                problems.Add(new RoutingProblem(e.Path, ProblemSeverity.Warning, $"{c.DeadLetter:N0} dead-lettered {(c.DeadLetter == 1 ? "message" : "messages")}"));
            }
        }

        foreach (var topic in _topLevel.Values.Where(t => t.Path.Kind == EntityKind.Topic && t.Settings?.AddedByName != true))
        {
            if (SubscriptionsOf(topic.Path.Name).Count == 0)
            {
                problems.Add(new RoutingProblem(topic.Path, ProblemSeverity.Warning, "Has no subscriptions, so messages sent here are dropped"));
            }
        }

        return [.. problems
            .OrderByDescending(p => p.Severity)
            .ThenBy(p => p.Entity.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Message, StringComparer.Ordinal)];
    }

    /// <summary>The path of a queue or topic by name, or null if there's none.</summary>
    public EntityPath? FindTopLevelPath(string name) => _topLevel.TryGetValue(name, out var e) ? e.Path : null;

    public EntityDescriptor? Find(EntityPath path) => path.Kind switch
    {
        EntityKind.Queue or EntityKind.Topic => _topLevel.GetValueOrDefault(path.Name),
        EntityKind.Subscription => SubscriptionsOf(path.Topic!).FirstOrDefault(s => string.Equals(s.Path.Name, path.Name, StringComparison.OrdinalIgnoreCase)),
        _ => null,
    };

    internal EntityDescriptor? FindTopLevel(string name) => _topLevel.GetValueOrDefault(name);

    private void AddInbound(string? target, EntityPath source, EdgeKind kind)
    {
        var name = EntitySettings.NormalizeForwardTarget(target);
        if (name is null)
        {
            return;
        }

        if (!_inbound.TryGetValue(name, out var list))
        {
            _inbound[name] = list = [];
        }

        list.Add(new InboundEdge(source, kind));
    }
}
