using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;

namespace AZBStudio.Core.Templates;

/// <summary>A message ready to send, with what the panel needs to report about it.</summary>
/// <param name="Body">The filled-in body as typed: the payload alone in MassTransit mode.</param>
/// <param name="MassTransitId">The envelope's message ID, or null for a plain message.</param>
public sealed record ComposedMessage(OutgoingMessage Message, string Body, string? MassTransitId);

/// <summary>
/// The send panel at one moment, and how it becomes messages. It never changes, so a bulk send can keep composing from
/// it on another thread while the panel is edited.
/// </summary>
public sealed record MessageComposer
{
    public required EntityPath Target { get; init; }

    public ConnectionProfile? Profile { get; init; }

    public bool IsJsonMode { get; init; }

    public string Json { get; init; } = string.Empty;

    public string Subject { get; init; } = string.Empty;

    public string CorrelationId { get; init; } = string.Empty;

    public string SessionId { get; init; } = string.Empty;

    public string ContentType { get; init; } = string.Empty;

    public IReadOnlyList<TemplateProperty> Properties { get; init; } = [];

    public bool IsMassTransit { get; init; }

    public string MessageType { get; init; } = string.Empty;

    public string Body { get; init; } = string.Empty;

    /// <summary>The values typed for placeholders, by name.</summary>
    public IReadOnlyDictionary<string, string> TypedValues { get; init; } = new Dictionary<string, string>();

    /// <summary>The typed values on top of the built-ins.</summary>
    public IReadOnlyDictionary<string, string> Values(Dictionary<string, string> builtIns)
    {
        ArgumentNullException.ThrowIfNull(builtIns);
        foreach (var (name, value) in TypedValues)
        {
            builtIns[name] = value;
        }

        return builtIns;
    }

    /// <summary>The fields as a message; with <paramref name="values"/>, placeholders are filled in, otherwise kept as typed.</summary>
    public TestMessage FromFields(IReadOnlyDictionary<string, string>? values = null)
    {
        string Fill(string s) => values is null ? s : TemplatePlaceholders.Fill(s, values);
        string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : Fill(s);
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var row in Properties.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
        {
            props[row.Name.Trim()] = TestMessage.ParseValue(Fill(row.Value));
        }

        return new TestMessage
        {
            Subject = NullIfEmpty(Subject),
            CorrelationId = NullIfEmpty(CorrelationId),
            SessionId = NullIfEmpty(SessionId),
            ContentType = NullIfEmpty(ContentType),
            Properties = props,
        };
    }

    /// <summary>The message from the active mode, or null with an error when the JSON is unusable.</summary>
    public TestMessage? ToMessage(IReadOnlyDictionary<string, string> values, out string? error)
    {
        error = null;
        return IsJsonMode ? TestMessage.FromJson(TemplatePlaceholders.Fill(Json, values), out error) : FromFields(values);
    }

    /// <summary>Everything but the body and the envelope's own headers.</summary>
    public EnvelopeOptions Envelope(Guid messageId, Guid conversationId, DateTimeOffset sentTime) => new()
    {
        MessageType = MessageType.Trim(),
        Host = MassTransitEnvelope.HostFor(Profile),
        Destination = Target,
        MessageId = messageId,
        ConversationId = conversationId,
        CorrelationId = string.IsNullOrWhiteSpace(CorrelationId) ? null : CorrelationId.Trim(),
        SentTime = sentTime,
    };

    /// <summary>
    /// Builds one message with new built-in values and IDs. <paramref name="number"/> is its place in a bulk send.
    /// Null when the JSON is unusable.
    /// </summary>
    public ComposedMessage? Compose(DateTimeOffset utcNow, TimeZoneInfo localZone, int number = 1)
    {
        var values = Values(TemplatePlaceholders.BuiltInValues(utcNow, localZone, Guid.NewGuid(), number));
        if (ToMessage(values, out _) is not { } message)
        {
            return null;
        }

        var body = TemplatePlaceholders.Fill(Body, values);
        var outgoing = new OutgoingMessage(Encoding.UTF8.GetBytes(body))
        {
            Subject = message.Subject,
            CorrelationId = message.CorrelationId,
            SessionId = message.SessionId,
            MessageId = message.MessageId,
            ContentType = string.IsNullOrWhiteSpace(message.ContentType) ? null : message.ContentType,
            ApplicationProperties = message.Properties,
        };
        if (!IsMassTransit)
        {
            return new ComposedMessage(outgoing, body, null);
        }

        var options = Envelope(Guid.NewGuid(), Guid.NewGuid(), utcNow) with { CorrelationId = message.CorrelationId };
        return new ComposedMessage(MassTransitEnvelope.ToOutgoing(body, options, outgoing), body, options.MessageId.ToString());
    }
}
