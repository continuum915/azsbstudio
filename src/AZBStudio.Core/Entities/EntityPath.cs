namespace AZBStudio.Core.Entities;

/// <summary>
/// Identifies an entity within a namespace. Queues and topics are top-level; a subscription
/// lives under a topic; a rule lives under a subscription.
/// Rendered as "orders", "events/subscriptions/audit" or "events/subscriptions/audit/rules/$Default".
/// </summary>
public readonly record struct EntityPath(EntityKind Kind, string Name, string? Topic = null, string? Subscription = null)
{
    public static EntityPath Queue(string name) => new(EntityKind.Queue, name);

    public static EntityPath TopicPath(string name) => new(EntityKind.Topic, name);

    public static EntityPath SubscriptionPath(string topic, string subscription) =>
        new(EntityKind.Subscription, subscription, topic);

    public static EntityPath RulePath(string topic, string subscription, string rule) =>
        new(EntityKind.Rule, rule, topic, subscription);

    /// <summary>The topic for a subscription, or the subscription path for a rule.</summary>
    public EntityPath? Parent => Kind switch
    {
        EntityKind.Subscription => TopicPath(Topic!),
        EntityKind.Rule => SubscriptionPath(Topic!, Subscription!),
        _ => null,
    };

    public override string ToString() => Kind switch
    {
        EntityKind.Subscription => $"{Topic}/subscriptions/{Name}",
        EntityKind.Rule => $"{Topic}/subscriptions/{Subscription}/rules/{Name}",
        _ => Name,
    };
}
