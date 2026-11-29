using System.Globalization;
using System.Text.Json.Nodes;
using System.Xml;
using AZBStudio.Core.Entities;

namespace AZBStudio.Emulator;

/// <summary>
/// Writes the live entity list into an emulator Config.json. Existing entries keep any properties
/// this app doesn't manage, so a save never drops settings someone wrote by hand.
/// </summary>
public static class EmulatorConfigMapper
{
    private static readonly string[] QueueKeys =
    [
        "DeadLetteringOnMessageExpiration", "DefaultMessageTimeToLive", "DuplicateDetectionHistoryTimeWindow",
        "ForwardDeadLetteredMessagesTo", "ForwardTo", "LockDuration", "MaxDeliveryCount", "RequiresDuplicateDetection", "RequiresSession",
    ];

    private static readonly string[] TopicKeys = ["DefaultMessageTimeToLive", "DuplicateDetectionHistoryTimeWindow", "RequiresDuplicateDetection"];

    private static readonly string[] SubscriptionKeys =
    [
        "DeadLetteringOnMessageExpiration", "DefaultMessageTimeToLive", "LockDuration", "MaxDeliveryCount",
        "ForwardDeadLetteredMessagesTo", "ForwardTo", "RequiresSession",
    ];

    /// <summary>Replaces the first namespace's queues and topics with <paramref name="entities"/>.</summary>
    public static EmulatorConfig Apply(EmulatorConfig config, IEnumerable<EntityDescriptor> entities)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(entities);
        if (config.UserConfig.Namespaces.Count == 0)
        {
            config.UserConfig.Namespaces.Add(new NamespaceConfig());
        }

        var ns = config.UserConfig.Namespaces[0];
        var oldQueues = ns.Queues.ToDictionary(q => q.Name, StringComparer.OrdinalIgnoreCase);
        var oldTopics = ns.Topics.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        var all = entities.ToList();

        ns.Queues = [.. all
            .Where(e => e.Path.Kind == EntityKind.Queue && e.Settings is QueueSettings)
            .OrderBy(e => e.Path.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e => new QueueConfig
            {
                Name = e.Path.Name,
                Properties = QueueProperties((QueueSettings)e.Settings!, oldQueues.GetValueOrDefault(e.Path.Name)?.Properties),
            })];

        var subsByTopic = all.Where(e => e.Path.Kind == EntityKind.Subscription && e.Settings is SubscriptionSettings)
            .ToLookup(e => e.Path.Topic!, StringComparer.OrdinalIgnoreCase);
        ns.Topics = [.. all
            .Where(e => e.Path.Kind == EntityKind.Topic && e.Settings is TopicSettings)
            .OrderBy(e => e.Path.Name, StringComparer.OrdinalIgnoreCase)
            .Select(e =>
            {
                var old = oldTopics.GetValueOrDefault(e.Path.Name);
                var oldSubs = old?.Subscriptions.ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase) ?? [];
                return new TopicConfig
                {
                    Name = e.Path.Name,
                    Properties = TopicProperties((TopicSettings)e.Settings!, old?.Properties),
                    Subscriptions = [.. subsByTopic[e.Path.Name]
                        .OrderBy(s => s.Path.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(s => Subscription(s, oldSubs.GetValueOrDefault(s.Path.Name)))],
                };
            })];

        var allProps = ns.Queues.Select(q => q.Properties)
            .Concat(ns.Topics.SelectMany(t => t.Subscriptions).Select(s => s.Properties));
        foreach (var props in allProps.OfType<JsonObject>())
        {
            Absolute(props, "ForwardTo", ns.Name);
            Absolute(props, "ForwardDeadLetteredMessagesTo", ns.Name);
        }

        return config;
    }

    /// <summary>
    /// The emulator's admin API fails on every entity whose forward target in Config.json is a bare name,
    /// so targets are written as absolute addresses in the emulator's own namespace.
    /// </summary>
    public static string AbsoluteForwardTarget(string namespaceName, string entityName) =>
        $"sb://{namespaceName}.servicebus.onebox.windows-int.net/{entityName}";

    private static void Absolute(JsonObject p, string key, string namespaceName)
    {
        if (p[key] is JsonValue v && v.TryGetValue<string>(out var target) && !string.IsNullOrWhiteSpace(target)
            && !target.Contains("://", StringComparison.Ordinal))
        {
            p[key] = AbsoluteForwardTarget(namespaceName, target);
        }
    }

    private static JsonObject QueueProperties(QueueSettings s, JsonObject? old)
    {
        var p = Start(old, QueueKeys);
        Receivable(p, s);
        Bool(p, "RequiresDuplicateDetection", s.RequiresDuplicateDetection);
        if (s.RequiresDuplicateDetection)
        {
            Duration(p, "DuplicateDetectionHistoryTimeWindow", s.DuplicateDetectionHistoryTimeWindow);
        }

        return p;
    }

    private static JsonObject TopicProperties(TopicSettings s, JsonObject? old)
    {
        var p = Start(old, TopicKeys);
        Duration(p, "DefaultMessageTimeToLive", s.DefaultMessageTimeToLive);
        Bool(p, "RequiresDuplicateDetection", s.RequiresDuplicateDetection);
        if (s.RequiresDuplicateDetection)
        {
            Duration(p, "DuplicateDetectionHistoryTimeWindow", s.DuplicateDetectionHistoryTimeWindow);
        }

        return p;
    }

    private static SubscriptionConfig Subscription(EntityDescriptor e, SubscriptionConfig? old)
    {
        var s = (SubscriptionSettings)e.Settings!;
        var p = Start(old?.Properties, SubscriptionKeys);
        Receivable(p, s);
        var oldRules = old?.Rules.ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase) ?? [];

        // The emulator adds $Default (match all) itself when a subscription lists no rules.
        var rules = s.Rules.Count == 1 && s.Rules[0] is { Name: "$Default", Filter.Kind: FilterKind.True }
            ? []
            : s.Rules.Select(r => Rule(r, oldRules.GetValueOrDefault(r.Name)?.Properties)).ToList();
        return new SubscriptionConfig { Name = e.Path.Name, Properties = p, Rules = rules };
    }

    internal static RuleConfig Rule(RuleSettings rule, JsonObject? old)
    {
        var p = old is null ? [] : (JsonObject)old.DeepClone();
        foreach (var key in new[] { "FilterType", "SqlFilter", "CorrelationFilter", "Action" })
        {
            p.Remove(key);
        }

        switch (rule.Filter.Kind)
        {
            case FilterKind.Correlation:
                var c = rule.Filter.Correlation ?? new CorrelationFilterSettings();
                var cf = new JsonObject();
                void Put(string key, string? value)
                {
                    if (value is not null)
                    {
                        cf[key] = value;
                    }
                }

                Put("ContentType", c.ContentType);
                Put("CorrelationId", c.CorrelationId);
                Put("Label", c.Subject);
                Put("MessageId", c.MessageId);
                Put("ReplyTo", c.ReplyTo);
                Put("ReplyToSessionId", c.ReplyToSessionId);
                Put("SessionId", c.SessionId);
                Put("To", c.To);
                if (c.Properties.Count > 0)
                {
                    var props = new JsonObject();
                    foreach (var prop in c.Properties)
                    {
                        props[prop.Name] = prop.Value;
                    }

                    cf["Properties"] = props;
                }

                p["FilterType"] = "Correlation";
                p["CorrelationFilter"] = cf;
                break;
            default:
                // The emulator's Config.json only knows SQL and correlation filters.
                var sql = rule.Filter.Kind switch
                {
                    FilterKind.True => "1=1",
                    FilterKind.False => "1=0",
                    _ => rule.Filter.SqlExpression ?? "1=1",
                };
                p["FilterType"] = "Sql";
                p["SqlFilter"] = new JsonObject { ["SqlExpression"] = sql };
                break;
        }

        if (!string.IsNullOrWhiteSpace(rule.Action))
        {
            p["Action"] = new JsonObject { ["SqlExpression"] = rule.Action };
        }

        return new RuleConfig { Name = rule.Name, Properties = p };
    }

    private static JsonObject Start(JsonObject? old, string[] managed)
    {
        var p = old is null ? [] : (JsonObject)old.DeepClone();
        foreach (var key in managed)
        {
            p.Remove(key);
        }

        return p;
    }

    private static void Receivable(JsonObject p, ReceivableSettings s)
    {
        Bool(p, "DeadLetteringOnMessageExpiration", s.DeadLetteringOnMessageExpiration);
        Duration(p, "DefaultMessageTimeToLive", s.DefaultMessageTimeToLive);
        Duration(p, "LockDuration", s.LockDuration);
        p["MaxDeliveryCount"] = s.MaxDeliveryCount;
        if (s.ForwardTo is { } fwd)
        {
            p["ForwardTo"] = fwd;
        }

        if (s.ForwardDeadLetteredMessagesTo is { } dlq)
        {
            p["ForwardDeadLetteredMessagesTo"] = dlq;
        }

        Bool(p, "RequiresSession", s.RequiresSession);
    }

    private static void Bool(JsonObject p, string key, bool value)
    {
        if (value)
        {
            p[key] = true;
        }
    }

    /// <summary>ISO 8601 durations (PT1H), skipping unset and "never" values.</summary>
    private static void Duration(JsonObject p, string key, TimeSpan? value)
    {
        if (value is { } v && v > TimeSpan.Zero && v < TimeSpan.FromDays(3650))
        {
            p[key] = XmlConvert.ToString(v);
        }
    }

}
