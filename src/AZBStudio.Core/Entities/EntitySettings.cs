using System.Text.Json;
using System.Text.Json.Serialization;

namespace AZBStudio.Core.Entities;

// Provider-neutral entity settings. The ServiceBus adapter maps SDK properties into these;
// the entity cache stores them as JSON; routing, search and "Recreate" read them back.

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(QueueSettings), "queue")]
[JsonDerivedType(typeof(TopicSettings), "topic")]
[JsonDerivedType(typeof(SubscriptionSettings), "subscription")]
public abstract record EntitySettings
{
    public string? Status { get; init; }

    public TimeSpan? DefaultMessageTimeToLive { get; init; }

    public TimeSpan? AutoDeleteOnIdle { get; init; }

    public bool EnableBatchedOperations { get; init; } = true;

    public string? UserMetadata { get; init; }

    /// <summary>
    /// True when the user added this entity by name because the key can't list or describe it. Its other settings are
    /// then unknown, apart from sessions, which the user says. Null (and not stored) for everything the namespace listed.
    /// </summary>
    public bool? AddedByName { get; init; }

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>Parses settings JSON; returns null for empty or unrecognised JSON.</summary>
    public static EntitySettings? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || !json.Contains("$type", StringComparison.Ordinal))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<EntitySettings>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Strips an absolute "sb://host/" prefix that Azure returns on ForwardTo values.</summary>
    public static string? NormalizeForwardTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        return Uri.TryCreate(target, UriKind.Absolute, out var uri) && uri.Scheme is "sb" or "https" or "amqps"
            ? Uri.UnescapeDataString(uri.AbsolutePath.Trim('/'))
            : target.Trim();
    }
}

/// <summary>Settings shared by queues and subscriptions, which both hold messages and can forward.</summary>
public abstract record ReceivableSettings : EntitySettings
{
    public TimeSpan? LockDuration { get; init; }

    public bool RequiresSession { get; init; }

    public bool DeadLetteringOnMessageExpiration { get; init; }

    public int MaxDeliveryCount { get; init; } = 10;

    public string? ForwardTo { get; init; }

    public string? ForwardDeadLetteredMessagesTo { get; init; }
}

public sealed record QueueSettings : ReceivableSettings
{
    public long? MaxSizeInMegabytes { get; init; }

    /// <summary>A Premium entity's raised message size limit; null for the tier's default.</summary>
    public long? MaxMessageSizeInKilobytes { get; init; }

    public bool RequiresDuplicateDetection { get; init; }

    public TimeSpan? DuplicateDetectionHistoryTimeWindow { get; init; }

    public bool EnablePartitioning { get; init; }
}

public sealed record TopicSettings : EntitySettings
{
    public long? MaxSizeInMegabytes { get; init; }

    /// <summary>A Premium entity's raised message size limit; null for the tier's default.</summary>
    public long? MaxMessageSizeInKilobytes { get; init; }

    public bool RequiresDuplicateDetection { get; init; }

    public TimeSpan? DuplicateDetectionHistoryTimeWindow { get; init; }

    public bool EnablePartitioning { get; init; }

    public bool SupportOrdering { get; init; }
}

public sealed record SubscriptionSettings : ReceivableSettings
{
    public bool DeadLetteringOnFilterEvaluationExceptions { get; init; }

    public IReadOnlyList<RuleSettings> Rules { get; init; } = [];
}

public sealed record RuleSettings(string Name, FilterSettings Filter, string? Action = null);

public enum FilterKind
{
    True,
    False,
    Sql,
    Correlation,
}

public sealed record FilterSettings(FilterKind Kind)
{
    public string? SqlExpression { get; init; }

    public CorrelationFilterSettings? Correlation { get; init; }

    public static FilterSettings True { get; } = new(FilterKind.True);

    public static FilterSettings False { get; } = new(FilterKind.False);

    public static FilterSettings Sql(string expression) => new(FilterKind.Sql) { SqlExpression = expression };

    /// <summary>Readable one-line form, e.g. "region = 'EU'" or "Subject = OrderPlaced, channel = sms".</summary>
    public string Describe() => Kind switch
    {
        FilterKind.True => "All messages",
        FilterKind.False => "No messages",
        FilterKind.Sql => SqlExpression ?? string.Empty,
        _ => Correlation?.Describe() ?? string.Empty,
    };
}

/// <summary>A correlation filter. Every set field must equal the message's value.</summary>
public sealed record CorrelationFilterSettings
{
    public string? CorrelationId { get; init; }

    public string? MessageId { get; init; }

    public string? To { get; init; }

    public string? ReplyTo { get; init; }

    public string? Subject { get; init; }

    public string? SessionId { get; init; }

    public string? ReplyToSessionId { get; init; }

    public string? ContentType { get; init; }

    public IReadOnlyList<CorrelationProperty> Properties { get; init; } = [];

    public IEnumerable<(string Name, string Value)> Conditions()
    {
        if (CorrelationId is not null) yield return ("CorrelationId", CorrelationId);
        if (MessageId is not null) yield return ("MessageId", MessageId);
        if (To is not null) yield return ("To", To);
        if (ReplyTo is not null) yield return ("ReplyTo", ReplyTo);
        if (Subject is not null) yield return ("Subject", Subject);
        if (SessionId is not null) yield return ("SessionId", SessionId);
        if (ReplyToSessionId is not null) yield return ("ReplyToSessionId", ReplyToSessionId);
        if (ContentType is not null) yield return ("ContentType", ContentType);
        foreach (var p in Properties)
        {
            yield return (p.Name, p.Value);
        }
    }

    public string Describe() => string.Join(", ", Conditions().Select(c => $"{c.Name} = {c.Value}"));
}

/// <summary>An application property condition. <see cref="Type"/> is the .NET type name, for recreate.</summary>
public sealed record CorrelationProperty(string Name, string Value, string Type = "String");
