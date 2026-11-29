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
}
