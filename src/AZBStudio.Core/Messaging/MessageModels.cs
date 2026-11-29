namespace AZBStudio.Core.Messaging;

/// <summary>Which sub-queue of an entity to read from.</summary>
public enum SubQueue
{
    None,
    DeadLetter,
    TransferDeadLetter,
}

public enum ReceiveMode
{
    PeekLock,
    ReceiveAndDelete,
}

/// <summary>A message as shown in the message list and detail view.</summary>
public sealed record ServiceBusMessageView(
    long SequenceNumber,
    string? MessageId,
    string? CorrelationId,
    string? SessionId,
    string? Subject,
    string? ContentType,
    DateTimeOffset EnqueuedTime,
    DateTimeOffset? ScheduledEnqueueTime,
    int DeliveryCount,
    string? DeadLetterReason,
    string? DeadLetterErrorDescription,
    IReadOnlyDictionary<string, object?> ApplicationProperties,
    ReadOnlyMemory<byte> Body)
{
    /// <summary>Opaque handle for settling a peek-locked message; null for peeked messages.</summary>
    public string? LockToken { get; init; }
}

/// <summary>A message to send.</summary>
public sealed record OutgoingMessage(ReadOnlyMemory<byte> Body)
{
    public string? MessageId { get; init; }
    public string? CorrelationId { get; init; }
    public string? SessionId { get; init; }
    public string? Subject { get; init; }
    public string? ContentType { get; init; }
    public DateTimeOffset? ScheduledEnqueueTime { get; init; }
    public IReadOnlyDictionary<string, object?> ApplicationProperties { get; init; } = new Dictionary<string, object?>();
}

public enum SettleAction
{
    Complete,
    Abandon,
    DeadLetter,
    Defer,
}
