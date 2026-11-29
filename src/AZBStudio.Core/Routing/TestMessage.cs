using System.Globalization;
using System.Text.Json;

namespace AZBStudio.Core.Routing;

/// <summary>The system and application properties a filter can see, for local evaluation.</summary>
public sealed record TestMessage
{
    public string? Subject { get; init; }

    public string? CorrelationId { get; init; }

    public string? MessageId { get; init; }

    public string? ContentType { get; init; }

    public string? To { get; init; }

    public string? ReplyTo { get; init; }

    public string? SessionId { get; init; }

    public string? ReplyToSessionId { get; init; }

    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>(StringComparer.Ordinal);

    /// <summary>Value of a system property by its SQL or correlation-filter name, or null.</summary>
    public string? SystemProperty(string name) => name.ToUpperInvariant() switch
    {
        "LABEL" or "SUBJECT" => Subject,
        "CORRELATIONID" => CorrelationId,
        "MESSAGEID" => MessageId,
        "CONTENTTYPE" => ContentType,
        "TO" => To,
        "REPLYTO" => ReplyTo,
        "SESSIONID" => SessionId,
        "REPLYTOSESSIONID" => ReplyToSessionId,
        _ => null,
    };

    public static bool IsSystemProperty(string name) => name.ToUpperInvariant() is
        "LABEL" or "SUBJECT" or "CORRELATIONID" or "MESSAGEID" or "CONTENTTYPE" or "TO" or "REPLYTO" or "SESSIONID" or "REPLYTOSESSIONID";

    /// <summary>A copy with one application property set (used by rule actions).</summary>
    public TestMessage WithProperty(string name, object? value)
    {
        var props = new Dictionary<string, object?>(Properties, StringComparer.Ordinal) { [name] = value };
        return this with { Properties = props };
    }

    /// <summary>Parses typed text: numbers become numbers, true/false booleans, everything else a string.</summary>
    public static object? ParseValue(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var trimmed = text.Trim();
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }

        return bool.TryParse(trimmed, out var b) ? b : text;
    }

    /// <summary>
    /// Reads a pasted JSON message: system properties at the top level (Subject or Label, CorrelationId,
    /// MessageId, ContentType, To, ReplyTo, SessionId) and application properties under
    /// "ApplicationProperties" or "properties". Returns null with an error when it isn't usable.
    /// </summary>
    public static TestMessage? FromJson(string json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                error = "Paste a JSON object.";
                return null;
            }

            string? Str(params string[] names)
            {
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    if (names.Any(n => string.Equals(n, p.Name, StringComparison.OrdinalIgnoreCase)))
                    {
                        return p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText();
                    }
                }

                return null;
            }

            var props = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Name.Equals("ApplicationProperties", StringComparison.OrdinalIgnoreCase)
                    || p.Name.Equals("properties", StringComparison.OrdinalIgnoreCase)
                    || p.Name.Equals("UserProperties", StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var ap in p.Value.EnumerateObject())
                        {
                            props[ap.Name] = ap.Value.ValueKind switch
                            {
                                JsonValueKind.String => ap.Value.GetString(),
                                JsonValueKind.Number when ap.Value.TryGetInt64(out var l) => l,
                                JsonValueKind.Number => ap.Value.GetDouble(),
                                JsonValueKind.True => true,
                                JsonValueKind.False => false,
                                JsonValueKind.Null => null,
                                _ => ap.Value.GetRawText(),
                            };
                        }
                    }
                }
            }

            return new TestMessage
            {
                Subject = Str("Subject", "Label"),
                CorrelationId = Str("CorrelationId"),
                MessageId = Str("MessageId"),
                ContentType = Str("ContentType"),
                To = Str("To"),
                ReplyTo = Str("ReplyTo"),
                SessionId = Str("SessionId"),
                ReplyToSessionId = Str("ReplyToSessionId"),
                Properties = props,
            };
        }
        catch (JsonException ex)
        {
            error = $"Not valid JSON: {ex.Message}";
            return null;
        }
    }
}
