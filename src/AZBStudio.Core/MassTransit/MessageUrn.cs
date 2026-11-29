using System.Text.RegularExpressions;

namespace AZBStudio.Core.MassTransit;

/// <summary>
/// A MassTransit message type URN, e.g. "urn:message:Sample.Contracts:OrderSubmitted".
/// Nested types use '+' ("Outer+Inner"), as MassTransit writes them.
/// </summary>
public sealed partial record MessageUrn(string Namespace, string TypeName)
{
    public const string Prefix = "urn:message:";

    /// <summary>
    /// False when the URN came from an all-lowercase entity name (the emulator lowercases names), so the type's
    /// casing is a guess. MassTransit matches message types case-sensitively.
    /// </summary>
    public bool IsCaseKnown { get; init; } = true;

    /// <summary>The URN text as MassTransit writes it in "messageType".</summary>
    public string Value => Namespace.Length == 0 ? Prefix + TypeName : $"{Prefix}{Namespace}:{TypeName}";

    /// <summary>"Sample.Contracts.OrderSubmitted", for display.</summary>
    public string FullName => Namespace.Length == 0 ? TypeName : $"{Namespace}.{TypeName}";

    /// <summary>The type name without its namespace, e.g. "OrderSubmitted".</summary>
    public string ShortName
    {
        get
        {
            var bracket = TypeName.IndexOf('[', StringComparison.Ordinal);
            var name = bracket < 0 ? TypeName : TypeName[..bracket];
            var plus = name.LastIndexOf('+');
            return plus < 0 ? name : name[(plus + 1)..];
        }
    }

    /// <summary>The topic MassTransit publishes this type to with its default entity name formatter.</summary>
    public string DefaultTopicName => Namespace.Length == 0 ? TypeName.Replace('+', '-') : $"{Namespace}/{TypeName.Replace('+', '-')}";

    public override string ToString() => Value;

    /// <summary>Parses "urn:message:Namespace:Type". The namespace is optional, generic arguments are kept as written.</summary>
    public static bool TryParse(string? text, out MessageUrn urn)
    {
        urn = null!;
        if (text is null)
        {
            return false;
        }

        text = text.Trim();
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase) || text.Length == Prefix.Length)
        {
            return false;
        }

        var rest = text[Prefix.Length..];

        // The type starts after the last ':' outside generic brackets.
        var depth = 0;
        var split = -1;
        for (var i = 0; i < rest.Length; i++)
        {
            switch (rest[i])
            {
                case '[':
                    depth++;
                    break;
                case ']':
                    depth--;
                    break;
                case ':' when depth == 0:
                    split = i;
                    break;
            }
        }

        var ns = split < 0 ? string.Empty : rest[..split];
        var type = split < 0 ? rest : rest[(split + 1)..];
        if (type.Length == 0 || depth != 0 || type.Any(char.IsWhiteSpace) || ns.Any(char.IsWhiteSpace))
        {
            return false;
        }

        urn = new MessageUrn(ns, type);
        return true;
    }

    /// <summary>
    /// Reads a topic name written by MassTransit's default entity name formatter ("Namespace/TypeName",
    /// nested types joined with '-'). Returns null for names that don't follow it, such as kebab-case
    /// names, which can't be mapped back to a type. An all-lowercase name (the emulator lowercases entity
    /// names) still maps, with <see cref="IsCaseKnown"/> false, unless it has a '-' that could be kebab-case.
    /// </summary>
    public static MessageUrn? FromTopicName(string? topic)
    {
        if (topic is null)
        {
            return null;
        }

        var match = TopicNamePattern().Match(topic);
        if (match.Success)
        {
            return new MessageUrn(match.Groups["ns"].Value, match.Groups["type"].Value.Replace('-', '+'));
        }

        if (!topic.Any(char.IsUpper) && LowercaseTopicNamePattern().Match(topic) is { Success: true } lower)
        {
            return new MessageUrn(lower.Groups["ns"].Value, lower.Groups["type"].Value) { IsCaseKnown = false };
        }

        return null;
    }

    /// <summary>Builds the URN for a CLR type from its namespace and its (possibly nested) name.</summary>
    public static MessageUrn ForType(string? @namespace, string nestedName) => new(@namespace ?? string.Empty, nestedName);

    // Namespace: dotted identifiers. Type: PascalCase identifiers joined with '-' for nested types.
    [GeneratedRegex(@"^(?<ns>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*)/(?<type>[A-Z_][A-Za-z0-9_]*(-[A-Z_][A-Za-z0-9_]*)*)$", RegexOptions.CultureInvariant)]
    private static partial Regex TopicNamePattern();

    [GeneratedRegex(@"^(?<ns>[a-z_][a-z0-9_]*(\.[a-z_][a-z0-9_]*)*)/(?<type>[a-z_][a-z0-9_]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex LowercaseTopicNamePattern();
}
