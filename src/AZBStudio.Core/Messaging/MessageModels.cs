namespace AZBStudio.Core.Messaging;

/// <summary>Which sub-queue of an entity to read from.</summary>
public enum SubQueue
{
    None,
    DeadLetter,
    TransferDeadLetter,
}

/// <summary>Where a message is in its life: available, deferred, or held until its scheduled time.</summary>
public enum MessageState
{
    Active,
    Deferred,
    Scheduled,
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

    public MessageState State { get; init; }

    public string? ReplyTo { get; init; }

    public string? ReplyToSessionId { get; init; }

    public string? To { get; init; }

    /// <summary>The message's own time to live, or null when it uses the entity's default.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>
    /// Still waiting for its scheduled time. The emulator leaves a message marked scheduled after it has been
    /// enqueued, so the time decides.
    /// </summary>
    public bool IsScheduledAt(DateTimeOffset now) => State == MessageState.Scheduled && ScheduledEnqueueTime > now;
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
    public string? ReplyTo { get; init; }
    public string? ReplyToSessionId { get; init; }
    public string? To { get; init; }
    public TimeSpan? TimeToLive { get; init; }
    public IReadOnlyDictionary<string, object?> ApplicationProperties { get; init; } = new Dictionary<string, object?>();
}

public enum SettleAction
{
    Complete,
    Abandon,
    DeadLetter,
    Defer,
}

/// <summary>What to do with a deferred message.</summary>
public enum DeferredAction
{
    /// <summary>Delete it.</summary>
    Complete,

    DeadLetter,

    /// <summary>Send a copy that consumers will receive, then delete the deferred original.</summary>
    ReturnToQueue,
}
