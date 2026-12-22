using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;

namespace AZBStudio.Core.Capture;

public enum TailSourceKind
{
    /// <summary>A topic, through a temporary subscription: complete.</summary>
    Copy,

    /// <summary>The entity itself, by peeking: best effort.</summary>
    Peek,

    /// <summary>The endpoint's MassTransit _error queue, by peeking.</summary>
    Error,

    /// <summary>The endpoint's MassTransit _skipped queue, by peeking.</summary>
    Skipped,
}

/// <summary>One place a live tail reads.</summary>
/// <param name="Kind">How it's read, and what a message from it means.</param>
/// <param name="Path">The topic to copy, or the queue or subscription to peek.</param>
/// <param name="RulesFrom">For a copy: the subscription whose rules it uses. Null copies everything.</param>
public sealed record TailSource(TailSourceKind Kind, EntityPath Path, EntityPath? RulesFrom = null);

/// <summary>
/// What watching an entity live reads. A fast consumer empties a queue between two peeks, so a queue that topics
/// forward to is also watched at those topics, through copies of the subscriptions that feed it. A MassTransit
/// endpoint brings its _error and _skipped queues, which show how each message ended.
/// </summary>
public sealed record TailPlan(IReadOnlyList<TailSource> Sources, string? Problem = null, int FeedCount = 0)
{
    /// <summary>Each copied topic adds a subscription and a reader, so an endpoint with a hundred types is cut off here.</summary>
    public const int MaxFeeds = 25;

    public static TailPlan For(EntityPath path, RoutingGraph graph, MassTransitTopology topology, ConnectionProfile profile, bool copyFeeds = true)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(topology);
        ArgumentNullException.ThrowIfNull(profile);
        switch (path.Kind)
        {
            case EntityKind.Topic when profile.IsReadOnly:
                return Refused("Read-only profile: watching a topic adds a temporary subscription, so it's turned off.");
            case EntityKind.Topic:
                return new TailPlan([new TailSource(TailSourceKind.Copy, path)]);
            case EntityKind.Subscription when !profile.IsReadOnly:
                return new TailPlan([new TailSource(TailSourceKind.Copy, EntityPath.TopicPath(path.Topic!), path)]);
            case EntityKind.Subscription:
                return ForwardOf(graph, path) is { } next
                    ? Refused($"{path.Name} forwards everything to {next} on arrival, so there's nothing to peek. Watch {next} instead.")
                    : new TailPlan([new TailSource(TailSourceKind.Peek, path)]);
            case EntityKind.Queue:
                return ForQueue(path, graph, topology, profile, copyFeeds);
            default:
                return Refused("Only queues, topics and subscriptions can be watched.");
        }
    }

    private static TailPlan ForQueue(EntityPath path, RoutingGraph graph, MassTransitTopology topology, ConnectionProfile profile, bool copyFeeds)
    {
        if (ForwardOf(graph, path) is { } next)
        {
            return Refused($"{path.Name} forwards everything to {next} on arrival, so there's nothing to peek. Watch {next} instead.");
        }

        List<EntityPath> feeds = profile.IsReadOnly
            ? []
            : [.. graph.Inbound(path.Name).Where(e => e.Kind == EdgeKind.Forward && e.Source.Kind == EntityKind.Subscription).Select(e => e.Source)];
        var sources = new List<TailSource>();
        if (CanPeek(graph, path))
        {
            sources.Add(new TailSource(TailSourceKind.Peek, path));
        }

        if (copyFeeds)
        {
            sources.AddRange(feeds.Take(MaxFeeds).Select(f => new TailSource(TailSourceKind.Copy, EntityPath.TopicPath(f.Topic!), f)));
        }

        if (sources.Count == 0)
        {
            return Refused("Partitioned queues can't be watched by peeking: each partition numbers its messages separately, so new ones can't be followed.") with { FeedCount = feeds.Count };
        }

        foreach (var side in topology.SideQueuesOf(path.Name))
        {
            var queue = EntityPath.Queue(side.Queue);
            if (CanPeek(graph, queue) && ForwardOf(graph, queue) is null)
            {
                sources.Add(new TailSource(side.Kind == EndpointQueueKind.Error ? TailSourceKind.Error : TailSourceKind.Skipped, queue));
            }
        }

        return new TailPlan(sources, FeedCount: feeds.Count);
    }

    private static TailPlan Refused(string problem) => new([], problem);

    private static bool CanPeek(RoutingGraph graph, EntityPath queue) => graph.Find(queue)?.Settings is not QueueSettings { EnablePartitioning: true };

    private static string? ForwardOf(RoutingGraph graph, EntityPath path) =>
        EntitySettings.NormalizeForwardTarget((graph.Find(path)?.Settings as ReceivableSettings)?.ForwardTo);
}
