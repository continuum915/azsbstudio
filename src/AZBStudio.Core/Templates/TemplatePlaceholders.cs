using System.Globalization;
using System.Text.RegularExpressions;

namespace AZBStudio.Core.Templates;

/// <summary>A <c>{{name}}</c> or <c>{{name:default}}</c> token found in a template.</summary>
/// <param name="Name">The name as typed, e.g. "orderId" or "$guid".</param>
/// <param name="Default">The text after the colon, or null when the token has none.</param>
public sealed record Placeholder(string Name, string? Default)
{
    /// <summary>Built-ins start with "$" and fill themselves on every send.</summary>
    public bool IsBuiltIn => Name.StartsWith('$');
}

/// <summary>
/// Finds and fills <c>{{name}}</c> tokens in send templates. Filling is plain text replacement, so a token can
/// stand for a JSON number (<c>"qty": {{qty}}</c>) or sit inside a string (<c>"id": "{{orderId}}"</c>).
/// Names are case-sensitive. Built-ins: <c>{{$guid}}</c>, <c>{{$now}}</c> (local time, ISO 8601 with offset),
/// <c>{{$utcNow}}</c>, <c>{{$today}}</c> (local date), <c>{{$unix}}</c> (seconds) and <c>{{$number}}</c>
/// (1, 2, 3… in a bulk send, otherwise 1); each is the same everywhere in one message and new for the next one.
/// </summary>
public static partial class TemplatePlaceholders
{
    /// <summary>The built-in names, for help text and for telling a typo from a built-in.</summary>
    public static IReadOnlyList<string> BuiltIns { get; } = ["$guid", "$now", "$utcNow", "$today", "$unix", "$number"];

    [GeneratedRegex(@"\{\{\s*(?<name>\$?[A-Za-z_][A-Za-z0-9_.\-]*)\s*(?::(?<default>[^{}]*))?\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Token();

    /// <summary>Every distinct token in the texts, in the order each first appears. The first default given wins.</summary>
    public static IReadOnlyList<Placeholder> Find(IEnumerable<string?> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var found = new List<Placeholder>();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{{", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (Match m in Token().Matches(text))
            {
                var name = m.Groups["name"].Value;
                var def = m.Groups["default"].Success ? m.Groups["default"].Value : null;
                if (!index.TryGetValue(name, out var at))
                {
                    index[name] = found.Count;
                    found.Add(new Placeholder(name, def));
                }
                else if (found[at].Default is null && def is not null)
                {
                    found[at] = found[at] with { Default = def };
                }
            }
        }

        return found;
    }

    /// <summary>Whether a "$" name is one this app knows.</summary>
    public static bool IsKnownBuiltIn(string name) => BuiltIns.Contains(name, StringComparer.Ordinal);

    /// <summary>
    /// Replaces each token with its value. Unknown names are left as typed, so a missing value is easy to spot.
    /// </summary>
    public static string Fill(string? text, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (string.IsNullOrEmpty(text) || !text.Contains("{{", StringComparison.Ordinal))
        {
            return text ?? string.Empty;
        }

        return Token().Replace(text, m => values.TryGetValue(m.Groups["name"].Value, out var v) ? v : m.Value);
    }

    /// <summary>Values for the built-ins, fixed for one message.</summary>
    public static Dictionary<string, string> BuiltInValues(DateTimeOffset utcNow, TimeZoneInfo localZone, Guid id, int number = 1)
    {
        ArgumentNullException.ThrowIfNull(localZone);
        var local = TimeZoneInfo.ConvertTime(utcNow, localZone);
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["$guid"] = id.ToString(),
            ["$now"] = local.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture),
            ["$utcNow"] = utcNow.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            ["$today"] = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["$unix"] = utcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
            ["$number"] = number.ToString(CultureInfo.InvariantCulture),
        };
    }
}
