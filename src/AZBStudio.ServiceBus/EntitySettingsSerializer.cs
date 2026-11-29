using System.Text.Json;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>
/// Converts SDK entity properties to the provider-neutral settings JSON kept in the entity cache.
/// TODO(M4): add the reverse mapping (JSON to Create*Options) for create, update and "Recreate".
/// </summary>
internal static class EntitySettingsSerializer
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static string Serialize(QueueProperties q) => JsonSerializer.Serialize(new
    {
        q.LockDuration,
        q.MaxSizeInMegabytes,
        q.RequiresDuplicateDetection,
        q.RequiresSession,
        q.DefaultMessageTimeToLive,
        q.AutoDeleteOnIdle,
        q.DeadLetteringOnMessageExpiration,
        q.DuplicateDetectionHistoryTimeWindow,
        q.MaxDeliveryCount,
        q.EnableBatchedOperations,
        Status = q.Status.ToString(),
        q.ForwardTo,
        q.ForwardDeadLetteredMessagesTo,
        q.EnablePartitioning,
        q.UserMetadata,
    }, Options);

    public static string Serialize(TopicProperties t) => JsonSerializer.Serialize(new
    {
        t.MaxSizeInMegabytes,
        t.RequiresDuplicateDetection,
        t.DefaultMessageTimeToLive,
        t.AutoDeleteOnIdle,
        t.DuplicateDetectionHistoryTimeWindow,
        t.EnableBatchedOperations,
        Status = t.Status.ToString(),
        t.EnablePartitioning,
        t.SupportOrdering,
        t.UserMetadata,
    }, Options);

    public static string Serialize(SubscriptionProperties s) => JsonSerializer.Serialize(new
    {
        s.LockDuration,
        s.RequiresSession,
        s.DefaultMessageTimeToLive,
        s.AutoDeleteOnIdle,
        s.DeadLetteringOnMessageExpiration,
        s.EnableDeadLetteringOnFilterEvaluationExceptions,
        s.MaxDeliveryCount,
        s.EnableBatchedOperations,
        Status = s.Status.ToString(),
        s.ForwardTo,
        s.ForwardDeadLetteredMessagesTo,
        s.UserMetadata,
    }, Options);

    public static string Serialize(RuleProperties r) => JsonSerializer.Serialize(new
    {
        Filter = r.Filter switch
        {
            SqlRuleFilter sql => (object)new { Type = "Sql", sql.SqlExpression },
            CorrelationRuleFilter c => new
            {
                Type = "Correlation",
                c.CorrelationId,
                c.MessageId,
                c.To,
                c.ReplyTo,
                c.Subject,
                c.SessionId,
                c.ReplyToSessionId,
                c.ContentType,
                Properties = c.ApplicationProperties,
            },
            _ => new { Type = r.Filter?.GetType().Name },
        },
        Action = (r.Action as SqlRuleAction)?.SqlExpression,
    }, Options);
}
