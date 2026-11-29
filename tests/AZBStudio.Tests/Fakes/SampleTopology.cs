using AZBStudio.Core.Entities;

namespace AZBStudio.Tests.Fakes;

/// <summary>The same routing topology as emulator/Config.json.</summary>
internal static class SampleTopology
{
    public static RuleSettings Sql(string name, string expr, string? action = null) => new(name, FilterSettings.Sql(expr), action);

    public static List<EntityDescriptor> Build() =>
    [
        EntityDescriptor.From(EntityPath.Queue("order-commands"), new QueueSettings { ForwardTo = "orders" }),
        EntityDescriptor.From(EntityPath.Queue("warehouse-eu"), new QueueSettings { ForwardTo = "shipping-notify", ForwardDeadLetteredMessagesTo = "ops-deadletters" }),
        EntityDescriptor.From(EntityPath.Queue("warehouse-us"), new QueueSettings { ForwardDeadLetteredMessagesTo = "ops-deadletters" }),
        EntityDescriptor.From(EntityPath.Queue("shipping-notify"), new QueueSettings { ForwardTo = "notifications" }),
        EntityDescriptor.From(EntityPath.Queue("payments"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.Queue("ops-deadletters"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.TopicPath("orders"), new TopicSettings()),
        EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "eu-warehouse"), new SubscriptionSettings { ForwardTo = "warehouse-eu", Rules = [Sql("eu", "region = 'EU'")] }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "us-warehouse"), new SubscriptionSettings { Rules = [Sql("us", "region = 'US'")] }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "billing"), new SubscriptionSettings
        {
            Rules = [new RuleSettings("placed", new FilterSettings(FilterKind.Correlation) { Correlation = new CorrelationFilterSettings { Subject = "OrderPlaced" } })],
        }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "big-orders"), new SubscriptionSettings { Rules = [Sql("big", "total > 300", "SET priority = 'high'")] }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "audit"), new SubscriptionSettings { Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        EntityDescriptor.From(EntityPath.TopicPath("notifications"), new TopicSettings()),
        EntityDescriptor.From(EntityPath.SubscriptionPath("notifications", "email"), new SubscriptionSettings { Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("notifications", "sms"), new SubscriptionSettings
        {
            Rules = [new RuleSettings("sms", new FilterSettings(FilterKind.Correlation) { Correlation = new CorrelationFilterSettings { Properties = [new CorrelationProperty("channel", "sms")] } })],
        }),
    ];

    /// <summary>The MassTransit entities in emulator/Config.json: message topics, endpoint queues, error queues.</summary>
    public static List<EntityDescriptor> MassTransit() =>
    [
        EntityDescriptor.From(EntityPath.TopicPath("Sample.Contracts/OrderSubmitted"), new TopicSettings()),
        EntityDescriptor.From(EntityPath.SubscriptionPath("Sample.Contracts/OrderSubmitted", "order-service"), new SubscriptionSettings { ForwardTo = "order-service", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        EntityDescriptor.From(EntityPath.SubscriptionPath("Sample.Contracts/OrderSubmitted", "notification-service"), new SubscriptionSettings { ForwardTo = "notification-service", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        EntityDescriptor.From(EntityPath.TopicPath("Sample.Contracts/PaymentCaptured"), new TopicSettings()),
        EntityDescriptor.From(EntityPath.SubscriptionPath("Sample.Contracts/PaymentCaptured", "order-service"), new SubscriptionSettings { ForwardTo = "order-service", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        EntityDescriptor.From(EntityPath.Queue("order-service"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.Queue("order-service_error"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.Queue("order-service_skipped"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.Queue("notification-service"), new QueueSettings()),
        EntityDescriptor.From(EntityPath.Queue("notification-service_error"), new QueueSettings()),
    ];
}
