using System.Globalization;
using System.Text;
using System.Text.Json;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Messaging;

/// <summary>Reads messages back from a file AZBStudio wrote: an export (JSON) or a capture (JSON lines).</summary>
public static class MessageImport
{
    private const string CapturePrefix = "{\"capture\":";

    private static readonly JsonDocumentOptions Options = new()
    {
        // People edit these files by hand.
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = MessageExport.MaxDepth,
    };

    /// <summary>
    /// Reads a file off the calling thread. Messages that can't be read are listed in <see cref="MessageFile.Problems"/>;
    /// a file that isn't an export or a capture at all throws <see cref="InvalidDataException"/>.
    /// </summary>
    public static Task<MessageFile> ReadAsync(string file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return Task.Run(() => IsCapture(file) ? JsonCaptureStore.ReadFile(file, cancellationToken) : ReadExport(file, cancellationToken), cancellationToken);
    }

    private static bool IsCapture(string file)
    {
        using var stream = Open(file);
        var start = new byte[CapturePrefix.Length];
        var read = stream.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        return Encoding.UTF8.GetString(start, 0, read) == CapturePrefix;
    }

    private static FileStream Open(string file) => new(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    private static MessageFile ReadExport(string file, CancellationToken cancellationToken)
    {
        using var stream = Open(file);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(stream, Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"It isn't valid JSON (line {ex.LineNumber + 1}).", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("messages", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidDataException("It has no list of messages. Pick a file saved with Export, or a capture file.");
            }

            var messages = new List<ServiceBusMessageView>();
            var problems = new List<string>();
            var position = 0;
            foreach (var item in list.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                position++;
                try
                {
                    messages.Add(ReadMessage(item, position));
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException or ArgumentException or JsonException)
                {
                    problems.Add($"Message {position}: {ex.Message}");
                }
            }

            return new MessageFile(Path.GetFileName(file), messages)
            {
                Source = Lenient(root, "entity") is { Length: > 0 } entity ? ParsePath(entity) : null,
                SubQueue = Lenient(root, "subQueue") switch
                {
                    "deadLetter" => SubQueue.DeadLetter,
                    "transferDeadLetter" => SubQueue.TransferDeadLetter,
                    _ => SubQueue.None,
                },
                SavedAt = DateTimeOffset.TryParse(Lenient(root, "exportedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null,
                Problems = problems,

                // Exports had no version before they kept everything.
                IsOlderFormat = !root.TryGetProperty("formatVersion", out _),
            };
        }
    }

    /// <summary>A queue or topic is just a name, so a name alone reads as a queue.</summary>
    private static EntityPath ParsePath(string text)
    {
        const string Separator = "/subscriptions/";
        var at = text.IndexOf(Separator, StringComparison.OrdinalIgnoreCase);
        return at > 0 && at + Separator.Length < text.Length
            ? EntityPath.SubscriptionPath(text[..at], text[(at + Separator.Length)..])
            : EntityPath.Queue(text);
    }

    private static ServiceBusMessageView ReadMessage(JsonElement item, int position)
    {
        if (item.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("It isn't a JSON object.");
        }

        return new ServiceBusMessageView(
            position,
            Text(item, "messageId"),
            Text(item, "correlationId"),
            Text(item, "sessionId"),
            Text(item, "subject"),
            Text(item, "contentType"),
            Time(item, "enqueuedTime") ?? default,
            Time(item, "scheduledEnqueueTime"),
            item.TryGetProperty("deliveryCount", out var deliveries) && deliveries.ValueKind == JsonValueKind.Number && deliveries.TryGetInt32(out var n) ? n : 0,
            Text(item, "deadLetterReason"),
            Text(item, "deadLetterErrorDescription"),
            Properties(item),
            Body(item))
        {
            ReplyTo = Text(item, "replyTo"),
            ReplyToSessionId = Text(item, "replyToSessionId"),
            To = Text(item, "to"),
            TimeToLive = TimeToLive(item),
        };
    }

    private static string? Lenient(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Text(JsonElement item, string name) =>
        !item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ? null
        : value.ValueKind == JsonValueKind.String ? value.GetString()
        : throw new FormatException($"{name} should be text in quotes.");

    private static DateTimeOffset? Time(JsonElement item, string name) => Text(item, name) switch
    {
        null => null,
        var text when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) => at,
        var text => throw new FormatException($"{name} \"{text}\" isn't a date and time."),
    };

    private static TimeSpan? TimeToLive(JsonElement item) => Text(item, "timeToLive") switch
    {
        null => null,
        var text when TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ttl) && ttl > TimeSpan.Zero => ttl,
        var text => throw new FormatException($"timeToLive \"{text}\" isn't a length of time such as 1.00:00:00."),
    };

    private static Dictionary<string, object?> Properties(JsonElement item)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!item.TryGetProperty("applicationProperties", out var properties) || properties.ValueKind == JsonValueKind.Null)
        {
            return result;
        }

        if (properties.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("applicationProperties should be a JSON object.");
        }

        var types = item.TryGetProperty("applicationPropertyTypes", out var t) && t.ValueKind == JsonValueKind.Object ? t : (JsonElement?)null;
        foreach (var property in properties.EnumerateObject())
        {
            result[property.Name] = types is { } known && Lenient(known, property.Name) is { } type
                ? Typed(property, type)
                : Untyped(property.Value);
        }

        return result;
    }

    private static object? Typed(JsonProperty property, string type)
    {
        var text = property.Value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => property.Value.GetString(),
            _ => property.Value.GetRawText(),
        };
        try
        {
            return new TypedValue(type, text).ToValue();
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new FormatException($"property {property.Name} \"{text}\" isn't a valid {type}.", ex);
        }
    }

    /// <summary>What JSON itself says the type is, for a property the file gives no type for.</summary>
    private static object? Untyped(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out var i) => i,
        JsonValueKind.Number when value.TryGetInt64(out var l) => l,
        JsonValueKind.Number => value.GetDouble(),
        _ => value.GetRawText(),
    };

    /// <summary>
    /// The body's exact bytes when the file has them. A readable body beside them that says something else was edited
    /// by hand, so it wins.
    /// </summary>
    private static byte[] Body(JsonElement item)
    {
        var readable = item.TryGetProperty("body", out var body) && body.ValueKind != JsonValueKind.Null ? body : (JsonElement?)null;
        if (Text(item, "bodyBase64") is { } base64)
        {
            byte[] exact;
            try
            {
                exact = Convert.FromBase64String(base64);
            }
            catch (FormatException ex)
            {
                throw new FormatException("bodyBase64 isn't valid base64.", ex);
            }

            if (readable is not { } shown || SaysTheSame(shown, exact))
            {
                return exact;
            }
        }

        return readable switch
        {
            null => [],
            { ValueKind: JsonValueKind.String } text => Encoding.UTF8.GetBytes(text.GetString()!),
            { } json => MessageExport.Compact(json),
        };
    }

    private static bool SaysTheSame(JsonElement readable, byte[] exact)
    {
        try
        {
            using var document = JsonDocument.Parse(exact, new JsonDocumentOptions { MaxDepth = MessageExport.MaxDepth });
            return MessageExport.Compact(readable).AsSpan().SequenceEqual(MessageExport.Compact(document.RootElement));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
