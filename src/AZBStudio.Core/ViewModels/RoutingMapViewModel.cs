using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Routing;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>A row in the "Routing problems" list.</summary>
public sealed record ProblemRow(EntityLink Entity, string Message, bool IsError)
{
    public string SeverityLabel => IsError ? "Broken" : "Warning";
}

/// <summary>A subscription line in a topic's map section: its filter and where it forwards.</summary>
public sealed record MapLine(EntityLink Entity, string Filter, IReadOnlyList<EntityLink> Chain, string? Problem)
{
    public bool HasFilter => Filter.Length > 0;

    public bool HasChain => Chain.Count > 0;

    public bool HasProblem => Problem is not null;
}

/// <summary>A topic or forwarding queue on the map, with its inbound sources and outbound lines.</summary>
public sealed record MapSection(EntityLink Head, IReadOnlyList<EntityLink> Sources, IReadOnlyList<MapLine> Lines)
{
    public bool HasSources => Sources.Count > 0;

    public bool HasLines => Lines.Count > 0;
}

/// <summary>
/// The namespace routing map: a problems list first, then every topic with its subscriptions'
/// filters and forward chains, then queues that forward. Text, not a graph, so it scales to 500+ entities.
/// </summary>
public sealed partial class RoutingMapViewModel : ViewModelBase
{
    private readonly Action<EntityPath>? _navigate;

    public RoutingMapViewModel(
        RoutingGraph graph,
        IEnumerable<EntityDescriptor> entities,
        Func<EntityPath, EntityRuntimeCounts?>? counts = null,
        Action<EntityPath>? navigate = null,
        MassTransitTopology? massTransit = null,
        Func<EntityPath, bool>? isShown = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(entities);
        _navigate = navigate;
        var mt = massTransit ?? new MassTransitTopology(graph);
        IsMassTransit = mt.IsDetected;

        // Hidden entities (see HiddenEntityRules) get no section, line or problem of their own. Links to them
        // from shown entities stay, so a forward chain still reads end to end.
        var shown = isShown ?? (_ => true);
        Problems = [.. mt.Problems(graph, counts).Where(p => shown(p.Entity)).Select(p => new ProblemRow(Link(p.Entity), p.Message, p.Severity == ProblemSeverity.Error))];

        var everything = entities.ToList();
        var all = everything.Where(e => shown(e.Path)).ToList();
        HiddenCount = everything.Count(e => e.Path.Kind is EntityKind.Queue or EntityKind.Topic or EntityKind.Subscription) -
            all.Count(e => e.Path.Kind is EntityKind.Queue or EntityKind.Topic or EntityKind.Subscription);
        var sections = new List<MapSection>();
        foreach (var topic in all.Where(e => e.Path.Kind == EntityKind.Topic).OrderBy(e => e.Path.Name, StringComparer.OrdinalIgnoreCase))
        {
            var lines = graph.Routes(topic.Path.Name).Where(r => shown(r.Subscription)).Select(r => new MapLine(
                Link(r.Subscription, r.Subscription.Name, note: mt.Consumer(r.Subscription) is not null ? "MassTransit consumer" : mt.TopicForwardOf(r.Subscription) is not null ? "MassTransit polymorphic publish" : string.Empty),
                r.Rules.Count == 0 ? "no rules" : string.Join("  or  ", r.Rules.Select(rule => rule.Filter.Kind switch
                {
                    FilterKind.True => "all messages",
                    FilterKind.False => "never",
                    _ => rule.Filter.Describe(),
                })),
                Chain(graph, r.Forward),
                ChainProblem(r.Forward))).ToList();
            var topicNote = mt.TypeOfTopic(topic.Path.Name) is { } urn ? $"MassTransit · {urn.ShortName}" : string.Empty;
            sections.Add(new MapSection(Link(topic.Path, note: topicNote), Sources(graph, topic.Path.Name), lines));
        }

        Topics = sections;

        var queues = new List<MapSection>();
        foreach (var queue in all.Where(e => e.Path.Kind == EntityKind.Queue).OrderBy(e => e.Path.Name, StringComparer.OrdinalIgnoreCase))
        {
            var forward = graph.Follow(queue.Path);
            var dead = graph.Follow(queue.Path, EdgeKind.DeadLetter);
            var sources = Sources(graph, queue.Path.Name);
            if (forward.IsEmpty && dead.IsEmpty && sources.Count == 0)
            {
                QuietQueueCount++;
                continue;
            }

            var lines = new List<MapLine>();
            if (!forward.IsEmpty)
            {
                lines.Add(new MapLine(Link(queue.Path, "forwards"), string.Empty, Chain(graph, forward), ChainProblem(forward)));
            }

            if (!dead.IsEmpty)
            {
                lines.Add(new MapLine(Link(queue.Path, "dead letters"), string.Empty, Chain(graph, dead), ChainProblem(dead)));
            }

            var queueNote = mt.SideQueue(queue.Path.Name) is { } side
                ? $"MassTransit {(side.Kind == EndpointQueueKind.Error ? "error" : "skipped")} queue"
                : mt.IsEndpoint(queue.Path.Name) ? "MassTransit receive endpoint" : string.Empty;
            queues.Add(new MapSection(Link(queue.Path, note: queueNote), sources, lines));
        }

        Queues = queues;
    }

    public IReadOnlyList<ProblemRow> Problems { get; }

    /// <summary>The namespace has MassTransit's topology (message-type topics, endpoint subscriptions, error queues).</summary>
    public bool IsMassTransit { get; }

    public bool HasProblems => Problems.Count > 0;

    public string ProblemsTitle => Problems.Count switch
    {
        0 => "No routing problems",
        1 => "1 routing problem",
        var n => $"{n} routing problems",
    };

    public IReadOnlyList<MapSection> Topics { get; }

    public bool HasTopics => Topics.Count > 0;

    public IReadOnlyList<MapSection> Queues { get; }

    public bool HasQueues => Queues.Count > 0;

    public int QuietQueueCount { get; }

    /// <summary>Entities left off the map by the hide rules.</summary>
    public int HiddenCount { get; }

    public bool HasHidden => HiddenCount > 0;

    public string HiddenText => HiddenCount == 1
        ? "1 hidden entity isn't on the map."
        : $"{HiddenCount:N0} hidden entities aren't on the map.";

    public string QuietQueuesText => QuietQueueCount == 0
        ? string.Empty
        : $"{QuietQueueCount} more {(QuietQueueCount == 1 ? "queue doesn't" : "queues don't")} forward and nothing forwards to {(QuietQueueCount == 1 ? "it" : "them")}.";

    [RelayCommand]
    private void Open(EntityLink? link)
    {
        if (link is { IsMissing: false })
        {
            _navigate?.Invoke(link.Path);
        }
    }

    private static EntityLink Link(EntityPath path, string? label = null, string note = "", bool missing = false) =>
        new(path, label ?? (path.Kind == EntityKind.Subscription ? $"{path.Topic} / {path.Name}" : path.Name), note, missing);

    private static List<EntityLink> Sources(RoutingGraph graph, string name) =>
        [.. graph.Inbound(name).Select(e => Link(e.Source, note: e.Kind == EdgeKind.DeadLetter ? "dead letters" : string.Empty))];

    private static List<EntityLink> Chain(RoutingGraph graph, ForwardChain chain) =>
        [.. chain.Hops.Select((hop, i) =>
        {
            var missing = chain.End == ChainEnd.Missing && i == chain.Hops.Count - 1;
            return Link(graph.FindTopLevelPath(hop) ?? EntityPath.Queue(hop), missing: missing);
        })];

    private static string? ChainProblem(ForwardChain chain) => chain.End switch
    {
        ChainEnd.Missing => $"'{chain.MissingTarget}' doesn't exist",
        ChainEnd.Loop => "forward loop",
        ChainEnd.TooManyHops => $"more than {RoutingGraph.MaxHops} hops",
        _ => null,
    };
}
