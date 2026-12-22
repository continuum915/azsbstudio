using System.Globalization;
using System.Text;
using AZBStudio.Core.MassTransit;

namespace AZBStudio.Core.Messaging;

/// <summary>A message plus what search needs from it, decoded once.</summary>
public sealed class SearchableMessage(ServiceBusMessageView message, EnvelopeInfo? envelope)
{
    private string? _body;

    public ServiceBusMessageView Message { get; } = message;

    public EnvelopeInfo? Envelope { get; } = envelope;

    /// <summary>The body as UTF-8 text; empty for binary bodies.</summary>
    public string BodyText => _body ??= Decode(Message.Body);

    private static string Decode(ReadOnlyMemory<byte> body)
    {
        try
        {
            return new UTF8Encoding(false, true).GetString(body.Span);
        }
        catch (DecoderFallbackException)
        {
            return string.Empty;
        }
    }
}

/// <summary>
/// Filters peeked messages. Terms are separated by spaces and must all match:
/// <list type="bullet">
/// <item><c>text</c> or <c>"two words"</c>: found anywhere (body, subject, IDs, type, property names and values).</item>
/// <item><c>field:value</c> contains, <c>field=value</c> equals, <c>field!=value</c>, and <c>&gt; &gt;= &lt; &lt;=</c>
/// (numbers and dates compare as such).</item>
/// <item>Fields: subject, id, correlation, session, contenttype, reason, description, type (MassTransit), body,
/// seq, deliveries, enqueued, state (active, deferred, scheduled). Any other name is an application property; <c>name:</c> means it's present.</item>
/// <item><c>-term</c> negates.</item>
/// </list>
/// </summary>
public sealed class MessageFilter
{
    private readonly IReadOnlyList<Term> _terms;

    private MessageFilter(string text, IReadOnlyList<Term> terms)
    {
        Text = text;
        _terms = terms;
    }

    public static MessageFilter Empty { get; } = new(string.Empty, []);

    public string Text { get; }

    public bool IsEmpty => _terms.Count == 0;

    public static MessageFilter Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return Empty;
        }

        return new MessageFilter(text.Trim(), [.. Tokenize(text).Select(ParseTerm).Where(t => t is not null).Select(t => t!)]);
    }

    public bool Matches(SearchableMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        foreach (var term in _terms)
        {
            if (term.Matches(message) == term.Negated)
            {
                return false;
            }
        }

        return true;
    }

    private enum Op
    {
        Contains,
        Equal,
        NotEqual,
        Greater,
        GreaterOrEqual,
        Less,
        LessOrEqual,
    }

    private sealed record Term(string? Field, Op Op, string Value, bool Negated)
    {
        public bool Matches(SearchableMessage s)
        {
            if (Field is null)
            {
                return AnywhereContains(s, Value);
            }

            var m = s.Message;
            switch (Field.ToLowerInvariant())
            {
                case "subject" or "label":
                    return Compare(m.Subject);
                case "id" or "messageid":
                    return Compare(m.MessageId);
                case "correlation" or "correlationid":
                    return Compare(m.CorrelationId);
                case "session" or "sessionid":
                    return Compare(m.SessionId);
                case "contenttype" or "content-type":
                    return Compare(m.ContentType);
                case "reason" or "deadletterreason":
                    return Compare(m.DeadLetterReason);
                case "description" or "error":
                    return Compare(m.DeadLetterErrorDescription);
                case "body":
                    return Compare(s.BodyText);
                case "seq" or "sequence" or "sequencenumber":
                    return Compare(m.SequenceNumber.ToString(CultureInfo.InvariantCulture));
                case "deliveries" or "deliverycount":
                    return Compare(m.DeliveryCount.ToString(CultureInfo.InvariantCulture));
                case "enqueued":
                    return Compare(m.EnqueuedTime.ToString("O", CultureInfo.InvariantCulture));
                case "state":
                    return Compare(m.State.ToString());
                case "type" or "messagetype":
                    return TypeMatches(s.Envelope);
            }

            var property = m.ApplicationProperties.FirstOrDefault(p => string.Equals(p.Key, Field, StringComparison.OrdinalIgnoreCase));
            if (property.Key is null)
            {
                return Op == Op.NotEqual;
            }

            return Compare(Format(property.Value));
        }

        private bool TypeMatches(EnvelopeInfo? envelope)
        {
            if (envelope is null)
            {
                return Op == Op.NotEqual;
            }

            var names = envelope.MessageTypes.SelectMany(t => MessageUrn.TryParse(t, out var urn) ? new[] { t, urn.FullName, urn.ShortName } : [t]);
            return Op == Op.NotEqual
                ? names.All(n => !string.Equals(n, Value, StringComparison.OrdinalIgnoreCase))
                : names.Any(Compare);
        }

        private bool Compare(string? actual)
        {
            if (actual is null)
            {
                return Op == Op.NotEqual;
            }

            switch (Op)
            {
                case Op.Contains:
                    return actual.Contains(Value, StringComparison.OrdinalIgnoreCase);
                case Op.Equal:
                    return Equal(actual, Value);
                case Op.NotEqual:
                    return !Equal(actual, Value);
            }

            var order = Order(actual, Value);
            return order is { } c && Op switch
            {
                Op.Greater => c > 0,
                Op.GreaterOrEqual => c >= 0,
                Op.Less => c < 0,
                _ => c <= 0,
            };
        }

        private static bool Equal(string actual, string expected) =>
            Order(actual, expected) is 0 || string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

        /// <summary>Compares as numbers, then as dates; null when the two can't be ordered.</summary>
        private static int? Order(string actual, string expected)
        {
            if (double.TryParse(actual, NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                && double.TryParse(expected, NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
            {
                return a.CompareTo(b);
            }

            if (DateTimeOffset.TryParse(actual, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var da)
                && DateTimeOffset.TryParse(expected, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var db))
            {
                return da.CompareTo(db);
            }

            return null;
        }
    }

    private static bool AnywhereContains(SearchableMessage s, string value)
    {
        var m = s.Message;
        bool Has(string? text) => text?.Contains(value, StringComparison.OrdinalIgnoreCase) == true;
        return Has(m.Subject) || Has(m.MessageId) || Has(m.CorrelationId) || Has(m.SessionId) || Has(m.ContentType)
            || Has(m.DeadLetterReason) || Has(m.DeadLetterErrorDescription)
            || Has(m.SequenceNumber.ToString(CultureInfo.InvariantCulture))
            || (s.Envelope?.MessageTypes.Any(Has) ?? false)
            || m.ApplicationProperties.Any(p => Has(p.Key) || Has(Format(p.Value)))
            || Has(s.BodyText);
    }

    private static string? Format(object? value) => value switch
    {
        null => null,
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static readonly (string Text, Op Op)[] Operators =
    [
        ("!=", Op.NotEqual),
        (">=", Op.GreaterOrEqual),
        ("<=", Op.LessOrEqual),
        (":", Op.Contains),
        ("=", Op.Equal),
        (">", Op.Greater),
        ("<", Op.Less),
    ];

    private static Term? ParseTerm(string token)
    {
        var negated = false;
        if (token.Length > 1 && token[0] == '-')
        {
            negated = true;
            token = token[1..];
        }

        // A quoted token is plain text, even with an operator inside.
        if (token.StartsWith('\u0001'))
        {
            var text = token[1..];
            return text.Length == 0 ? null : new Term(null, Op.Contains, text, negated);
        }

        var nameLength = 0;
        while (nameLength < token.Length && (char.IsLetterOrDigit(token[nameLength]) || token[nameLength] is '_' or '-' or '.'))
        {
            nameLength++;
        }

        if (nameLength > 0 && (char.IsLetter(token[0]) || token[0] == '_'))
        {
            var rest = token[nameLength..];
            foreach (var (text, op) in Operators)
            {
                if (rest.StartsWith(text, StringComparison.Ordinal))
                {
                    var value = rest[text.Length..].Replace("\u0001", string.Empty, StringComparison.Ordinal);
                    return new Term(token[..nameLength], op, value, negated);
                }
            }
        }

        return new Term(null, Op.Contains, token.Replace("\u0001", string.Empty, StringComparison.Ordinal), negated);
    }

    /// <summary>Splits on whitespace outside quotes. A token that is entirely quoted starts with \u0001.</summary>
    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                if (!inQuotes && (current.Length == 0 || (current.Length == 1 && current[0] == '-')))
                {
                    current.Append('\u0001');
                }

                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                Flush();
                continue;
            }

            current.Append(c);
        }

        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length > 0)
            {
                tokens.Add(current.ToString());
            }

            current.Clear();
        }
    }
}
