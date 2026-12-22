namespace AZBStudio.Core.Messaging;

/// <summary>
/// Changes applied to a message before it's resubmitted or sent again. Null leaves a value as it was;
/// an empty string clears it.
/// </summary>
public sealed record MessageEdit
{
    /// <summary>A replacement body, or null to keep the original.</summary>
    public ReadOnlyMemory<byte>? Body { get; init; }

    public string? Subject { get; init; }

    public string? CorrelationId { get; init; }

    public string? SessionId { get; init; }

    public string? ContentType { get; init; }

    public string? MessageId { get; init; }

    /// <summary>Gives the copy a new random MessageId, so duplicate detection doesn't drop it.</summary>
    public bool NewMessageId { get; init; }

    /// <summary>Application properties to add or overwrite.</summary>
    public IReadOnlyDictionary<string, object?> SetProperties { get; init; } = new Dictionary<string, object?>();

    /// <summary>Application properties to remove.</summary>
    public IReadOnlyCollection<string> RemoveProperties { get; init; } = [];

    /// <summary>Only a new MessageId: what resubmit uses when the target has duplicate detection.</summary>
    public static MessageEdit FreshId { get; } = new() { NewMessageId = true };

    public bool IsEmpty => Body is null && Subject is null && CorrelationId is null && SessionId is null && ContentType is null
        && MessageId is null && !NewMessageId && SetProperties.Count == 0 && RemoveProperties.Count == 0;

    /// <summary>Applies a text change: null keeps <paramref name="original"/>, empty clears it.</summary>
    public static string? Apply(string? change, string? original) => change switch
    {
        null => original,
        "" => null,
        _ => change,
    };

    /// <summary>
    /// A copy of <paramref name="message"/> to send again, with <paramref name="edit"/> applied. The dead-letter
    /// reason and description are dropped, and so is any schedule.
    /// </summary>
    public static OutgoingMessage ToOutgoing(ServiceBusMessageView message, MessageEdit? edit = null) =>
        ToOutgoing(message, TransferOptions.WithEdit(edit));

    /// <summary>
    /// A copy of <paramref name="message"/> to move or copy elsewhere. Keeps what the producer set (body, IDs, subject,
    /// content type, reply-to, To, time to live, application properties); drops the dead-letter reason, the schedule,
    /// and MassTransit's fault headers when <paramref name="options"/> asks.
    /// </summary>
    public static OutgoingMessage ToOutgoing(ServiceBusMessageView message, TransferOptions options)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(options);
        var edit = options.Edit ?? new MessageEdit();
        var properties = new Dictionary<string, object?>(message.ApplicationProperties, StringComparer.Ordinal);
        foreach (var name in options.PropertiesToDrop(message.ApplicationProperties.Keys))
        {
            properties.Remove(name);
        }

        foreach (var name in edit.RemoveProperties)
        {
            properties.Remove(name);
        }

        foreach (var (name, value) in edit.SetProperties)
        {
            properties[name] = value;
        }

        return new OutgoingMessage(edit.Body ?? message.Body)
        {
            MessageId = edit.NewMessageId ? Guid.NewGuid().ToString("N") : Apply(edit.MessageId, message.MessageId),
            Subject = Apply(edit.Subject, message.Subject),
            CorrelationId = Apply(edit.CorrelationId, message.CorrelationId),
            SessionId = Apply(edit.SessionId, message.SessionId),
            ContentType = Apply(edit.ContentType, message.ContentType),
            ReplyTo = message.ReplyTo,
            ReplyToSessionId = message.ReplyToSessionId,
            To = message.To,
            TimeToLive = message.TimeToLive,
            ApplicationProperties = properties,
        };
    }
}
