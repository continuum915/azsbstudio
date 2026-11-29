using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;

namespace AZBStudio.Core.Messaging;

/// <summary>
/// Writes messages as one JSON document: where they came from, the filter used, and each message's system
/// properties, application properties and body. A JSON body is embedded as JSON, text as a string, and
/// anything else as base64 under "bodyBase64".
/// </summary>
public static class MessageExport
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static string ToJson(
        EntityPath path,
        SubQueue subQueue,
        IEnumerable<ServiceBusMessageView> messages,
        string? filter,
        DateTimeOffset exportedAt)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var list = new JsonArray();
        foreach (var m in messages)
        {
            list.Add(ToNode(m));
        }

        var root = new JsonObject
        {
            ["entity"] = path.ToString(),
            ["subQueue"] = subQueue switch
            {
                SubQueue.DeadLetter => "deadLetter",
                SubQueue.TransferDeadLetter => "transferDeadLetter",
                _ => "active",
            },
            ["exportedAt"] = exportedAt.ToString("O", CultureInfo.InvariantCulture),
            ["filter"] = string.IsNullOrWhiteSpace(filter) ? null : filter,
            ["count"] = list.Count,
            ["messages"] = list,
        };
        return root.ToJsonString(Indented);
    }

    /// <summary>A file name such as "orders-deadletter-20261129-2040.json".</summary>
    public static string SuggestedFileName(EntityPath path, SubQueue subQueue, DateTimeOffset at)
    {
        var name = path.Kind == EntityKind.Subscription ? $"{path.Topic}-{path.Name}" : path.Name;
        var safe = new string([.. name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is '/' or '\\' or ':' ? '_' : c)]);
        var suffix = subQueue == SubQueue.DeadLetter ? "-deadletter" : string.Empty;
        return $"{safe}{suffix}-{at.ToLocalTime():yyyyMMdd-HHmm}.json";
    }

    internal static JsonObject ToNode(ServiceBusMessageView m)
    {
        var node = new JsonObject
        {
            ["sequenceNumber"] = m.SequenceNumber,
            ["messageId"] = m.MessageId,
            ["correlationId"] = m.CorrelationId,
            ["sessionId"] = m.SessionId,
            ["subject"] = m.Subject,
            ["contentType"] = m.ContentType,
            ["enqueuedTime"] = m.EnqueuedTime.ToString("O", CultureInfo.InvariantCulture),
            ["scheduledEnqueueTime"] = m.ScheduledEnqueueTime?.ToString("O", CultureInfo.InvariantCulture),
            ["deliveryCount"] = m.DeliveryCount,
            ["deadLetterReason"] = m.DeadLetterReason,
            ["deadLetterErrorDescription"] = m.DeadLetterErrorDescription,
        };

        if (MassTransitEnvelope.TryRead(m.Body, m.ContentType) is { MessageType: { } type })
        {
            node["messageType"] = type;
        }

        var props = new JsonObject();
        foreach (var (key, value) in m.ApplicationProperties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            props[key] = PropertyNode(value);
        }

        node["applicationProperties"] = props;

        // Drop empty system properties so the file reads like the message.
        foreach (var key in node.Where(p => p.Value is null).Select(p => p.Key).ToList())
        {
            node.Remove(key);
        }

        AddBody(node, m.Body);
        return node;
    }

    private static JsonNode? PropertyNode(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b,
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        double d when double.IsFinite(d) => d,
        float f when float.IsFinite(f) => f,
        decimal d => d,
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        Guid g => g.ToString(),
        TimeSpan t => t.ToString("c", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static void AddBody(JsonObject node, ReadOnlyMemory<byte> body)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(body.Span);
        }
        catch (DecoderFallbackException)
        {
            node["bodyBase64"] = Convert.ToBase64String(body.Span);
            return;
        }

        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                node["body"] = JsonNode.Parse(text);
                return;
            }
            catch (JsonException)
            {
            }
        }

        node["body"] = text;
    }
}
