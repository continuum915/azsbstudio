using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.MassTransit;

/// <summary>What goes into a MassTransit envelope besides the payload.</summary>
public sealed record EnvelopeOptions
{
    public required string MessageType { get; init; }

    /// <summary>The namespace host used in sourceAddress and destinationAddress, e.g. "contoso.servicebus.windows.net".</summary>
    public required string Host { get; init; }

    public required EntityPath Destination { get; init; }

    public Guid MessageId { get; init; } = Guid.NewGuid();

    public Guid ConversationId { get; init; } = Guid.NewGuid();

    public string? CorrelationId { get; init; }

    public DateTimeOffset SentTime { get; init; } = DateTimeOffset.UtcNow;

    public IReadOnlyDictionary<string, object?> Headers { get; init; } = new Dictionary<string, object?>();
}

/// <summary>A MassTransit envelope read from a message body.</summary>
public sealed record EnvelopeInfo
{
    /// <summary>Every URN in "messageType"; the first is the concrete type.</summary>
    public required IReadOnlyList<string> MessageTypes { get; init; }

    /// <summary>The "message" object, indented.</summary>
    public required string Payload { get; init; }

    public string? MessageId { get; init; }

    public string? CorrelationId { get; init; }

    public string? ConversationId { get; init; }

    public string? InitiatorId { get; init; }

    public string? RequestId { get; init; }

    public string? SourceAddress { get; init; }

    public string? DestinationAddress { get; init; }

    public string? ResponseAddress { get; init; }

    public string? FaultAddress { get; init; }

    public string? SentTime { get; init; }

    public string? ExpirationTime { get; init; }

    public IReadOnlyList<KeyValuePair<string, string>> Headers { get; init; } = [];

    public IReadOnlyList<KeyValuePair<string, string>> Host { get; init; } = [];

    /// <summary>The concrete message type, or null when "messageType" is empty.</summary>
    public string? MessageType => MessageTypes.Count > 0 ? MessageTypes[0] : null;

    /// <summary>"OrderSubmitted" for display, falling back to the raw URN.</summary>
    public string? TypeShortName => MessageType is null ? null : MessageUrn.TryParse(MessageType, out var urn) ? urn.ShortName : MessageType;
}

/// <summary>
/// Builds and reads MassTransit's JSON envelope (content type application/vnd.masstransit+json).
/// Property names are camelCase, as MassTransit's System.Text.Json serializer writes them; reading is case-insensitive
/// so envelopes from older Newtonsoft-based versions work too.
/// </summary>
public static class MassTransitEnvelope
{
    public const string ContentType = "application/vnd.masstransit+json";

    /// <summary>The address segment AZBStudio uses as the sender in sourceAddress.</summary>
    public const string SourceEndpoint = "azbstudio";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    /// <summary>The namespace host for envelope addresses: the emulator host or the Azure namespace.</summary>
    public static string HostFor(ConnectionProfile? profile) => profile switch
    {
        EmulatorProfile e => e.Host,
        AzureProfile { FullyQualifiedNamespace: { Length: > 0 } fqns } => fqns,
        _ => "localhost",
    };

    /// <summary>"sb://host/name" for a queue or topic, as MassTransit addresses Service Bus endpoints.</summary>
    public static string Address(string host, string entityName) =>
        $"sb://{host}/{string.Join('/', entityName.Split('/').Select(Uri.EscapeDataString))}";

    /// <summary>
    /// Checks typed payload JSON: it must be a JSON object. Returns null when usable, otherwise a message to show.
    /// </summary>
    public static string? ValidatePayload(string? payload)
    {
        if (string.IsNullOrWhiteSpace(payload))
        {
            return "Type the message as a JSON object, e.g. { \"orderId\": \"…\" }.";
        }

        try
        {
            using var doc = JsonDocument.Parse(payload, Lenient);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? null : "The message must be a JSON object.";
        }
        catch (JsonException ex)
        {
            return $"Not valid JSON: {ex.Message}";
        }
    }

    /// <summary>Wraps a JSON payload in a MassTransit envelope. The payload must pass <see cref="ValidatePayload"/>.</summary>
    public static string Wrap(string payload, EnvelopeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var message = JsonNode.Parse(payload, documentOptions: Lenient) as JsonObject
            ?? throw new ArgumentException("The payload must be a JSON object.", nameof(payload));

        var envelope = new JsonObject
        {
            ["messageId"] = options.MessageId.ToString(),
        };
        if (!string.IsNullOrWhiteSpace(options.CorrelationId))
        {
            envelope["correlationId"] = options.CorrelationId;
        }

        envelope["conversationId"] = options.ConversationId.ToString();
        envelope["sourceAddress"] = Address(options.Host, SourceEndpoint);
        envelope["destinationAddress"] = Address(options.Host, options.Destination.Name);
        envelope["messageType"] = new JsonArray(options.MessageType.Trim());
        envelope["message"] = message;
        envelope["sentTime"] = options.SentTime.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

        var headers = new JsonObject();
        foreach (var (key, value) in options.Headers)
        {
            headers[key] = value switch
            {
                null => null,
                long l => l,
                double d => d,
                bool b => b,
                _ => Convert.ToString(value, CultureInfo.InvariantCulture),
            };
        }

        envelope["headers"] = headers;
        envelope["host"] = new JsonObject
        {
            ["machineName"] = Environment.MachineName,
            ["processName"] = "AZBStudio",
            ["processId"] = Environment.ProcessId,
            ["assembly"] = "AZBStudio",
            ["assemblyVersion"] = typeof(MassTransitEnvelope).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            ["frameworkVersion"] = Environment.Version.ToString(),
            ["operatingSystemVersion"] = Environment.OSVersion.VersionString,
        };

        return envelope.ToJsonString(Indented);
    }

    /// <summary>The Service Bus message MassTransit itself would send: envelope body, content type and IDs.</summary>
    public static OutgoingMessage ToOutgoing(string payload, EnvelopeOptions options, OutgoingMessage template)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(template);
        return template with
        {
            Body = Encoding.UTF8.GetBytes(Wrap(payload, options)),
            ContentType = ContentType,
            MessageId = options.MessageId.ToString(),
            CorrelationId = string.IsNullOrWhiteSpace(options.CorrelationId) ? null : options.CorrelationId,
        };
    }

    /// <summary>True when the content type says MassTransit JSON.</summary>
    public static bool IsMassTransitContentType(string? contentType) =>
        contentType is not null && contentType.Contains("vnd.masstransit+json", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a MassTransit JSON envelope from a body. Recognised by content type, or by a body with a
    /// "messageType" URN list and a "message" object. Returns null for anything else.
    /// </summary>
    public static EnvelopeInfo? TryRead(ReadOnlyMemory<byte> body, string? contentType)
    {
        if (body.IsEmpty)
        {
            return null;
        }

        var span = body.Span;
        var start = span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        while (start < span.Length && span[start] is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
        {
            start++;
        }

        if (start >= span.Length || span[start] != (byte)'{')
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(body[start..], Lenient);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            JsonElement? Prop(string name)
            {
                foreach (var p in root.EnumerateObject())
                {
                    if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        return p.Value;
                    }
                }

                return null;
            }

            var types = new List<string>();
            if (Prop("messageType") is { } mt)
            {
                if (mt.ValueKind == JsonValueKind.Array)
                {
                    types.AddRange(mt.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                }
                else if (mt.ValueKind == JsonValueKind.String)
                {
                    types.Add(mt.GetString()!);
                }
            }

            var message = Prop("message");
            var looksLikeEnvelope = types.Any(t => t.StartsWith(MessageUrn.Prefix, StringComparison.OrdinalIgnoreCase)) && message is not null;
            if (!looksLikeEnvelope && !(IsMassTransitContentType(contentType) && message is not null))
            {
                return null;
            }

            string? Str(string name) => Prop(name) is { } v
                ? v.ValueKind switch
                {
                    JsonValueKind.String => v.GetString(),
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    _ => v.GetRawText(),
                }
                : null;

            return new EnvelopeInfo
            {
                MessageTypes = types,
                Payload = JsonSerializer.Serialize(message!.Value, Indented),
                MessageId = Str("messageId"),
                CorrelationId = Str("correlationId"),
                ConversationId = Str("conversationId"),
                InitiatorId = Str("initiatorId"),
                RequestId = Str("requestId"),
                SourceAddress = Str("sourceAddress"),
                DestinationAddress = Str("destinationAddress"),
                ResponseAddress = Str("responseAddress"),
                FaultAddress = Str("faultAddress"),
                SentTime = Str("sentTime"),
                ExpirationTime = Str("expirationTime"),
                Headers = Pairs(Prop("headers")),
                Host = Pairs(Prop("host")),
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<KeyValuePair<string, string>> Pairs(JsonElement? element)
    {
        var list = new List<KeyValuePair<string, string>>();
        if (element is not { ValueKind: JsonValueKind.Object } obj)
        {
            return list;
        }

        foreach (var p in obj.EnumerateObject())
        {
            var value = p.Value.ValueKind switch
            {
                JsonValueKind.String => p.Value.GetString() ?? string.Empty,
                JsonValueKind.Null => "null",
                _ => p.Value.GetRawText(),
            };
            list.Add(new KeyValuePair<string, string>(p.Name, value));
        }

        return list;
    }
}
