using AZBStudio.Core.Entities;
using AZBStudio.Core.Routing;

namespace AZBStudio.Core.MassTransit;

/// <summary>A topic named after a message type by MassTransit's default entity name formatter.</summary>
public sealed record MessageTopic(EntityPath Topic, MessageUrn Urn);

/// <summary>
/// A subscription MassTransit created for a receive endpoint: it sits on a message topic and forwards
/// everything to the endpoint's queue. <see cref="Urn"/> is null when the topic name isn't a type name.
/// </summary>
public sealed record ConsumerSubscription(EntityPath Subscription, string Queue, MessageUrn? Urn);

/// <summary>A subscription that forwards one message topic to another (MassTransit's polymorphic publish).</summary>
public sealed record TopicForward(EntityPath Subscription, string TargetTopic);

public enum EndpointQueueKind
{
    /// <summary>"name_error": messages whose consumer threw after all retries.</summary>
    Error,

    /// <summary>"name_skipped": messages that arrived with no consumer for their type.</summary>
    Skipped,
}

/// <summary>An error or skipped queue next to a receive endpoint.</summary>
public sealed record EndpointSideQueue(string Queue, string Endpoint, EndpointQueueKind Kind);

/// <summary>
/// Recognises MassTransit's Service Bus topology in a namespace: one topic per message type
/// ("Namespace/TypeName"), a subscription per consuming endpoint that forwards to the endpoint's queue,
/// and "_error" and "_skipped" queues beside each endpoint. Built from the routing graph, so it costs no calls.
/// </summary>
public sealed class MassTransitTopology
{
    /// <summary>Service Bus subscription names are capped at 50 characters, so MassTransit shortens long endpoint names.</summary>
    private const int MaxSubscriptionName = 50;

    private readonly Dictionary<string, MessageTopic> _topics = new(StringComparer.OrdinalIgnoreCase);
    // Keyed by path text: Service Bus names are case-insensitive.
    private readonly Dictionary<string, ConsumerSubscription> _consumers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<ConsumerSubscription>> _byQueue = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TopicForward> _topicForwards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EndpointSideQueue> _sideQueues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<EndpointSideQueue>> _sideQueuesByEndpoint = new(StringComparer.OrdinalIgnoreCase);

    public static MassTransitTopology Empty { get; } = new(new RoutingGraph([]));

    public MassTransitTopology(RoutingGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var topLevel = graph.TopLevel.ToList();
        foreach (var topic in topLevel.Where(e => e.Path.Kind == EntityKind.Topic))
        {
            if (MessageUrn.FromTopicName(topic.Path.Name) is { } urn)
            {
                _topics[topic.Path.Name] = new MessageTopic(topic.Path, urn);
            }
        }

        foreach (var topic in topLevel.Where(e => e.Path.Kind == EntityKind.Topic))
        {
            var messageTopic = _topics.GetValueOrDefault(topic.Path.Name);
            foreach (var sub in graph.SubscriptionsOf(topic.Path.Name))
            {
                var target = EntitySettings.NormalizeForwardTarget((sub.Settings as SubscriptionSettings)?.ForwardTo);
                if (target is null || graph.FindTopLevelPath(target) is not { } targetPath)
                {
                    continue;
                }

                if (targetPath.Kind == EntityKind.Topic)
                {
                    if (messageTopic is not null && _topics.ContainsKey(targetPath.Name))
                    {
                        _topicForwards[sub.Path.ToString()] = new TopicForward(sub.Path, targetPath.Name);
                    }

                    continue;
                }

                var namedForQueue = string.Equals(sub.Path.Name, targetPath.Name, StringComparison.OrdinalIgnoreCase)
                    || (sub.Path.Name.Length >= MaxSubscriptionName - 10 && targetPath.Name.Length > MaxSubscriptionName
                        && targetPath.Name.StartsWith(sub.Path.Name[..(MaxSubscriptionName - 10)], StringComparison.OrdinalIgnoreCase));
                if (messageTopic is null && !namedForQueue)
                {
                    continue;
                }

                var consumer = new ConsumerSubscription(sub.Path, targetPath.Name, messageTopic?.Urn);
                _consumers[sub.Path.ToString()] = consumer;
                if (!_byQueue.TryGetValue(targetPath.Name, out var list))
                {
                    _byQueue[targetPath.Name] = list = [];
                }

                list.Add(consumer);
            }
        }

        foreach (var queue in topLevel.Where(e => e.Path.Kind == EntityKind.Queue))
        {
            var name = queue.Path.Name;
            foreach (var (suffix, kind) in new[] { ("_error", EndpointQueueKind.Error), ("_skipped", EndpointQueueKind.Skipped) })
            {
                if (name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    var endpoint = name[..^suffix.Length];
                    if (graph.FindTopLevelPath(endpoint) is { Kind: EntityKind.Queue } endpointPath)
                    {
                        var side = new EndpointSideQueue(name, endpointPath.Name, kind);
                        _sideQueues[name] = side;
                        if (!_sideQueuesByEndpoint.TryGetValue(endpointPath.Name, out var sides))
                        {
                            _sideQueuesByEndpoint[endpointPath.Name] = sides = [];
                        }

                        sides.Add(side);
                    }
                }
            }
        }
    }

    /// <summary>True when anything in the namespace looks like MassTransit.</summary>
    public bool IsDetected => _topics.Count > 0 || _consumers.Count > 0 || _sideQueues.Count > 0;

    public IReadOnlyCollection<MessageTopic> MessageTopics => _topics.Values;

    /// <summary>The message type a topic carries, or null when its name isn't "Namespace/TypeName".</summary>
    public MessageUrn? TypeOfTopic(string topic) => _topics.TryGetValue(topic, out var t) ? t.Urn : null;

    public ConsumerSubscription? Consumer(EntityPath subscription) => _consumers.GetValueOrDefault(subscription.ToString());

    public TopicForward? TopicForwardOf(EntityPath subscription) => _topicForwards.GetValueOrDefault(subscription.ToString());

    /// <summary>The subscriptions delivering to a receive endpoint queue, sorted by topic.</summary>
    public IReadOnlyList<ConsumerSubscription> ConsumersOf(string queue) =>
        _byQueue.TryGetValue(queue, out var list)
            ? [.. list.OrderBy(c => c.Subscription.Topic, StringComparer.OrdinalIgnoreCase)]
            : [];

    /// <summary>The message types a receive endpoint gets through topic subscriptions.</summary>
    public IReadOnlyList<MessageUrn> TypesConsumedBy(string queue) =>
        [.. ConsumersOf(queue).Select(c => c.Urn).OfType<MessageUrn>().Distinct()];

    public bool IsEndpoint(string queue) => _byQueue.ContainsKey(queue) || _sideQueuesByEndpoint.ContainsKey(queue);

    public EndpointSideQueue? SideQueue(string queue) => _sideQueues.GetValueOrDefault(queue);

    public IReadOnlyList<EndpointSideQueue> SideQueuesOf(string endpoint) =>
        _sideQueuesByEndpoint.TryGetValue(endpoint, out var list) ? [.. list.OrderBy(s => s.Kind)] : [];

    /// <summary>
    /// Message types likely to be sent to an entity: the topic's own type, or for a receive endpoint
    /// the types its subscriptions deliver.
    /// </summary>
    public IReadOnlyList<MessageUrn> TypesFor(EntityPath target) => target.Kind switch
    {
        EntityKind.Topic => TypeOfTopic(target.Name) is { } urn ? [urn] : [],
        EntityKind.Queue => SideQueue(target.Name) is { } side ? TypesConsumedBy(side.Endpoint) : TypesConsumedBy(target.Name),
        EntityKind.Subscription => TypeOfTopic(target.Topic!) is { } urn ? [urn] : [],
        _ => [],
    };

    /// <summary>
    /// The graph's routing problems plus MassTransit ones: error and skipped queues holding messages
    /// (when counts are supplied). Sorted like <see cref="RoutingGraph.Problems"/>.
    /// </summary>
    public IReadOnlyList<RoutingProblem> Problems(RoutingGraph graph, Func<EntityPath, EntityRuntimeCounts?>? counts = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var problems = graph.Problems(counts).ToList();
        if (counts is not null)
        {
            foreach (var side in _sideQueues.Values)
            {
                var path = EntityPath.Queue(side.Queue);
                if (counts(path) is { Active: > 0 } c)
                {
                    var what = side.Kind == EndpointQueueKind.Error ? "faulted" : "skipped";
                    problems.Add(new RoutingProblem(path, ProblemSeverity.Warning, $"{c.Active:N0} {what} MassTransit {(c.Active == 1 ? "message" : "messages")} from {side.Endpoint}"));
                }
            }
        }

        return [.. problems
            .OrderByDescending(p => p.Severity)
            .ThenBy(p => p.Entity.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Message, StringComparer.Ordinal)];
    }

    /// <summary>One line describing an entity's MassTransit role, or null when it has none.</summary>
    public string? Describe(EntityPath path)
    {
        switch (path.Kind)
        {
            case EntityKind.Topic when TypeOfTopic(path.Name) is { } urn:
                return $"MassTransit message topic for {urn.FullName} ({urn.Value}).";
            case EntityKind.Subscription when Consumer(path) is { } c:
                return $"MassTransit subscription: delivers {(c.Urn is { } u ? u.ShortName : $"messages from {path.Topic}")} to the {c.Queue} receive endpoint.";
            case EntityKind.Subscription when TopicForwardOf(path) is { } f:
                return $"MassTransit polymorphic publish: forwards every {path.Topic} message on to {f.TargetTopic}.";
            case EntityKind.Queue when SideQueue(path.Name) is { Kind: EndpointQueueKind.Error } side:
                return $"MassTransit error queue for {side.Endpoint}: messages whose consumer failed after all retries land here.";
            case EntityKind.Queue when SideQueue(path.Name) is { Kind: EndpointQueueKind.Skipped } side:
                return $"MassTransit skipped queue for {side.Endpoint}: messages that arrived with no consumer for their type land here.";
            case EntityKind.Queue when IsEndpoint(path.Name):
                var types = TypesConsumedBy(path.Name);
                return types.Count == 0
                    ? "MassTransit receive endpoint."
                    : $"MassTransit receive endpoint. Consumes {string.Join(", ", types.Select(t => t.ShortName))}.";
            default:
                return null;
        }
    }
}
