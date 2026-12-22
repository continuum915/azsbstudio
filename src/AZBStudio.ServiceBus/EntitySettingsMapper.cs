using System.Globalization;
using AZBStudio.Core.Entities;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Maps SDK entity properties to provider-neutral settings, and back for create and update.</summary>
internal static class EntitySettingsMapper
{
    public static QueueSettings ToSettings(QueueProperties q) => new()
    {
        Status = q.Status.ToString(),
        DefaultMessageTimeToLive = q.DefaultMessageTimeToLive,
        AutoDeleteOnIdle = q.AutoDeleteOnIdle,
        EnableBatchedOperations = q.EnableBatchedOperations,
        UserMetadata = q.UserMetadata,
        LockDuration = q.LockDuration,
        RequiresSession = q.RequiresSession,
        DeadLetteringOnMessageExpiration = q.DeadLetteringOnMessageExpiration,
        MaxDeliveryCount = q.MaxDeliveryCount,
        ForwardTo = EntitySettings.NormalizeForwardTarget(q.ForwardTo),
        ForwardDeadLetteredMessagesTo = EntitySettings.NormalizeForwardTarget(q.ForwardDeadLetteredMessagesTo),
        MaxSizeInMegabytes = q.MaxSizeInMegabytes,
        MaxMessageSizeInKilobytes = Raised(q.MaxMessageSizeInKilobytes),
        RequiresDuplicateDetection = q.RequiresDuplicateDetection,
        DuplicateDetectionHistoryTimeWindow = q.DuplicateDetectionHistoryTimeWindow,
        EnablePartitioning = q.EnablePartitioning,
    };

    public static TopicSettings ToSettings(TopicProperties t) => new()
    {
        Status = t.Status.ToString(),
        DefaultMessageTimeToLive = t.DefaultMessageTimeToLive,
        AutoDeleteOnIdle = t.AutoDeleteOnIdle,
        EnableBatchedOperations = t.EnableBatchedOperations,
        UserMetadata = t.UserMetadata,
        MaxSizeInMegabytes = t.MaxSizeInMegabytes,
        MaxMessageSizeInKilobytes = Raised(t.MaxMessageSizeInKilobytes),
        RequiresDuplicateDetection = t.RequiresDuplicateDetection,
        DuplicateDetectionHistoryTimeWindow = t.DuplicateDetectionHistoryTimeWindow,
        EnablePartitioning = t.EnablePartitioning,
        SupportOrdering = t.SupportOrdering,
    };

    public static SubscriptionSettings ToSettings(SubscriptionProperties s, IReadOnlyList<RuleSettings> rules) => new()
    {
        Status = s.Status.ToString(),
        DefaultMessageTimeToLive = s.DefaultMessageTimeToLive,
        AutoDeleteOnIdle = s.AutoDeleteOnIdle,
        EnableBatchedOperations = s.EnableBatchedOperations,
        UserMetadata = s.UserMetadata,
        LockDuration = s.LockDuration,
        RequiresSession = s.RequiresSession,
        DeadLetteringOnMessageExpiration = s.DeadLetteringOnMessageExpiration,
        DeadLetteringOnFilterEvaluationExceptions = s.EnableDeadLetteringOnFilterEvaluationExceptions,
        MaxDeliveryCount = s.MaxDeliveryCount,
        ForwardTo = EntitySettings.NormalizeForwardTarget(s.ForwardTo),
        ForwardDeadLetteredMessagesTo = EntitySettings.NormalizeForwardTarget(s.ForwardDeadLetteredMessagesTo),
        Rules = rules,
    };

    public static RuleSettings ToSettings(RuleProperties r) => new(r.Name, ToFilter(r.Filter), (r.Action as SqlRuleAction)?.SqlExpression);

    public static FilterSettings ToFilter(RuleFilter? filter) => filter switch
    {
        TrueRuleFilter => FilterSettings.True,
        FalseRuleFilter => FilterSettings.False,
        SqlRuleFilter sql => FilterSettings.Sql(sql.SqlExpression),
        CorrelationRuleFilter c => new FilterSettings(FilterKind.Correlation)
        {
            Correlation = new CorrelationFilterSettings
            {
                CorrelationId = c.CorrelationId,
                MessageId = c.MessageId,
                To = c.To,
                ReplyTo = c.ReplyTo,
                Subject = c.Subject,
                SessionId = c.SessionId,
                ReplyToSessionId = c.ReplyToSessionId,
                ContentType = c.ContentType,
                Properties = c.ApplicationProperties
                    .Select(p => new CorrelationProperty(
                        p.Key,
                        Convert.ToString(p.Value, CultureInfo.InvariantCulture) ?? string.Empty,
                        p.Value?.GetType().Name ?? "String"))
                    .ToList(),
            },
        },
        _ => FilterSettings.True,
    };

    /// <summary>
    /// Only a limit above Premium's 1 MB default is kept: other tiers refuse the setting, and recreating an entity
    /// without it would silently lower a raised limit.
    /// </summary>
    private static long? Raised(long? kilobytes) => kilobytes > 1024 ? kilobytes : null;

    // ---- Back to the SDK, for create, update and recreate ----

    /// <summary>A duration is only sent when set and not the "never" sentinel the service reports.</summary>
    private static bool IsSet(TimeSpan? value) => value is { } v && v > TimeSpan.Zero && v < TimeSpan.FromDays(3650);

    public static CreateQueueOptions ToCreateOptions(string name, QueueSettings s)
    {
        var o = new CreateQueueOptions(name)
        {
            RequiresSession = s.RequiresSession,
            RequiresDuplicateDetection = s.RequiresDuplicateDetection,
            EnablePartitioning = s.EnablePartitioning,
        };
        if (s.MaxSizeInMegabytes is { } mb && mb > 0)
        {
            o.MaxSizeInMegabytes = mb;
        }

        if (Raised(s.MaxMessageSizeInKilobytes) is { } kb)
        {
            o.MaxMessageSizeInKilobytes = kb;
        }

        if (IsSet(s.DuplicateDetectionHistoryTimeWindow) && s.RequiresDuplicateDetection)
        {
            o.DuplicateDetectionHistoryTimeWindow = s.DuplicateDetectionHistoryTimeWindow!.Value;
        }

        ApplyQueue(s, v => o.DefaultMessageTimeToLive = v, v => o.AutoDeleteOnIdle = v, v => o.LockDuration = v);
        o.EnableBatchedOperations = s.EnableBatchedOperations;
        o.UserMetadata = s.UserMetadata ?? string.Empty;
        o.DeadLetteringOnMessageExpiration = s.DeadLetteringOnMessageExpiration;
        o.MaxDeliveryCount = s.MaxDeliveryCount;
        o.ForwardTo = s.ForwardTo;
        o.ForwardDeadLetteredMessagesTo = s.ForwardDeadLetteredMessagesTo;
        return o;
    }

    public static void Apply(QueueProperties q, QueueSettings s)
    {
        ApplyQueue(s, v => q.DefaultMessageTimeToLive = v, v => q.AutoDeleteOnIdle = v, v => q.LockDuration = v);
        q.EnableBatchedOperations = s.EnableBatchedOperations;
        q.UserMetadata = s.UserMetadata ?? string.Empty;
        q.DeadLetteringOnMessageExpiration = s.DeadLetteringOnMessageExpiration;
        q.MaxDeliveryCount = s.MaxDeliveryCount;
        q.ForwardTo = s.ForwardTo;
        q.ForwardDeadLetteredMessagesTo = s.ForwardDeadLetteredMessagesTo;
        if (s.RequiresDuplicateDetection && IsSet(s.DuplicateDetectionHistoryTimeWindow))
        {
            q.DuplicateDetectionHistoryTimeWindow = s.DuplicateDetectionHistoryTimeWindow!.Value;
        }
    }

    public static CreateTopicOptions ToCreateOptions(string name, TopicSettings s)
    {
        var o = new CreateTopicOptions(name)
        {
            RequiresDuplicateDetection = s.RequiresDuplicateDetection,
            EnablePartitioning = s.EnablePartitioning,
            SupportOrdering = s.SupportOrdering,
            EnableBatchedOperations = s.EnableBatchedOperations,
            UserMetadata = s.UserMetadata ?? string.Empty,
        };
        if (s.MaxSizeInMegabytes is { } mb && mb > 0)
        {
            o.MaxSizeInMegabytes = mb;
        }

        if (Raised(s.MaxMessageSizeInKilobytes) is { } kb)
        {
            o.MaxMessageSizeInKilobytes = kb;
        }

        if (IsSet(s.DefaultMessageTimeToLive))
        {
            o.DefaultMessageTimeToLive = s.DefaultMessageTimeToLive!.Value;
        }

        if (IsSet(s.AutoDeleteOnIdle))
        {
            o.AutoDeleteOnIdle = s.AutoDeleteOnIdle!.Value;
        }

        if (s.RequiresDuplicateDetection && IsSet(s.DuplicateDetectionHistoryTimeWindow))
        {
            o.DuplicateDetectionHistoryTimeWindow = s.DuplicateDetectionHistoryTimeWindow!.Value;
        }

        return o;
    }

    public static void Apply(TopicProperties t, TopicSettings s)
    {
        if (IsSet(s.DefaultMessageTimeToLive))
        {
            t.DefaultMessageTimeToLive = s.DefaultMessageTimeToLive!.Value;
        }

        if (IsSet(s.AutoDeleteOnIdle))
        {
            t.AutoDeleteOnIdle = s.AutoDeleteOnIdle!.Value;
        }

        t.EnableBatchedOperations = s.EnableBatchedOperations;
        t.UserMetadata = s.UserMetadata ?? string.Empty;
        t.SupportOrdering = s.SupportOrdering;
    }

    public static CreateSubscriptionOptions ToCreateOptions(string topic, string name, SubscriptionSettings s)
    {
        var o = new CreateSubscriptionOptions(topic, name)
        {
            RequiresSession = s.RequiresSession,
            EnableDeadLetteringOnFilterEvaluationExceptions = s.DeadLetteringOnFilterEvaluationExceptions,
        };
        ApplyQueue(s, v => o.DefaultMessageTimeToLive = v, v => o.AutoDeleteOnIdle = v, v => o.LockDuration = v);
        o.EnableBatchedOperations = s.EnableBatchedOperations;
        o.UserMetadata = s.UserMetadata ?? string.Empty;
        o.DeadLetteringOnMessageExpiration = s.DeadLetteringOnMessageExpiration;
        o.MaxDeliveryCount = s.MaxDeliveryCount;
        o.ForwardTo = s.ForwardTo;
        o.ForwardDeadLetteredMessagesTo = s.ForwardDeadLetteredMessagesTo;
        return o;
    }

    public static void Apply(SubscriptionProperties p, SubscriptionSettings s)
    {
        ApplyQueue(s, v => p.DefaultMessageTimeToLive = v, v => p.AutoDeleteOnIdle = v, v => p.LockDuration = v);
        p.EnableBatchedOperations = s.EnableBatchedOperations;
        p.UserMetadata = s.UserMetadata ?? string.Empty;
        p.DeadLetteringOnMessageExpiration = s.DeadLetteringOnMessageExpiration;
        p.EnableDeadLetteringOnFilterEvaluationExceptions = s.DeadLetteringOnFilterEvaluationExceptions;
        p.MaxDeliveryCount = s.MaxDeliveryCount;
        p.ForwardTo = s.ForwardTo;
        p.ForwardDeadLetteredMessagesTo = s.ForwardDeadLetteredMessagesTo;
    }

    public static CreateRuleOptions ToCreateOptions(RuleSettings rule) => new(rule.Name, ToSdkFilter(rule.Filter))
    {
        Action = string.IsNullOrWhiteSpace(rule.Action) ? null : new SqlRuleAction(rule.Action),
    };

    public static RuleFilter ToSdkFilter(FilterSettings filter)
    {
        switch (filter.Kind)
        {
            case FilterKind.False:
                return new FalseRuleFilter();
            case FilterKind.Sql:
                return new SqlRuleFilter(filter.SqlExpression ?? "1=1");
            case FilterKind.Correlation:
                var c = filter.Correlation ?? new CorrelationFilterSettings();
                var sdk = new CorrelationRuleFilter
                {
                    CorrelationId = c.CorrelationId,
                    MessageId = c.MessageId,
                    To = c.To,
                    ReplyTo = c.ReplyTo,
                    Subject = c.Subject,
                    SessionId = c.SessionId,
                    ReplyToSessionId = c.ReplyToSessionId,
                    ContentType = c.ContentType,
                };
                foreach (var p in c.Properties)
                {
                    sdk.ApplicationProperties[p.Name] = TypedValue(p);
                }

                return sdk;
            default:
                return new TrueRuleFilter();
        }
    }

    /// <summary>Restores a correlation property's original type, so a recreated filter matches the same messages.</summary>
    internal static object TypedValue(CorrelationProperty p) => p.Type switch
    {
        "Int32" when int.TryParse(p.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) => i,
        "Int64" when long.TryParse(p.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
        "Double" when double.TryParse(p.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        "Boolean" when bool.TryParse(p.Value, out var b) => b,
        _ => p.Value,
    };

    private static void ApplyQueue(EntitySettings s, Action<TimeSpan> ttl, Action<TimeSpan> idle, Action<TimeSpan> lockDuration)
    {
        if (IsSet(s.DefaultMessageTimeToLive))
        {
            ttl(s.DefaultMessageTimeToLive!.Value);
        }

        if (IsSet(s.AutoDeleteOnIdle))
        {
            idle(s.AutoDeleteOnIdle!.Value);
        }

        if (s is ReceivableSettings r && r.LockDuration is { } l && l > TimeSpan.Zero)
        {
            lockDuration(l);
        }
    }
}
