using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Visibility;

/// <summary>
/// Which entities a profile hides from the sidebar, search, live counts and the routing map.
/// Hiding is local to AZBStudio: nothing changes in the namespace.
/// </summary>
public sealed record HiddenEntityRules
{
    public static HiddenEntityRules None { get; } = new();

    /// <summary>Hides MassTransit's "name_error" and "name_skipped" queues.</summary>
    public bool HideMassTransitSideQueues { get; init; }

    /// <summary>
    /// Name patterns, one per entry. <c>*</c> and <c>?</c> are wildcards and the whole name must match;
    /// a "re:" prefix makes the rest a regular expression. Matching ignores case. Lines starting with # are ignored.
    /// </summary>
    public IReadOnlyList<string> Patterns { get; init; } = [];

    /// <summary>Entities hidden one by one, as <see cref="EntityPath.ToString"/> paths.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];

    [JsonIgnore]
    public bool IsEmpty => !HideMassTransitSideQueues && Patterns.Count == 0 && Paths.Count == 0;

    public HiddenEntityRules WithPath(EntityPath path, bool hidden)
    {
        var key = path.ToString();
        var rest = Paths.Where(p => !string.Equals(p, key, StringComparison.Ordinal));
        return this with { Paths = hidden ? [.. rest, key] : [.. rest] };
    }

    public HiddenEntityRules WithPattern(string pattern)
    {
        var trimmed = pattern.Trim();
        return trimmed.Length == 0 || Patterns.Contains(trimmed, StringComparer.OrdinalIgnoreCase)
            ? this
            : this with { Patterns = [.. Patterns, trimmed] };
    }

    /// <summary>Parses the patterns box: one pattern per line, blank lines dropped.</summary>
    public static IReadOnlyList<string> ParsePatterns(string? text) =>
        [.. (text ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];

    /// <summary>
    /// A pattern that would hide entities like this one: "*_error" for "orders_error", "orders.*" for "orders.created",
    /// otherwise the name itself.
    /// </summary>
    public static string SuggestPattern(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var cut = name.LastIndexOfAny(['_', '-', '.', '/']);
        if (cut <= 0 || cut == name.Length - 1)
        {
            return name;
        }

        // A short tail ("_error", "-dlq") is the shared part; a long one means the head is.
        var tail = name[cut..];
        return tail.Length <= 10 ? "*" + tail : name[..(cut + 1)] + "*";
    }
}

/// <summary>Decides whether an entity is hidden by a set of <see cref="HiddenEntityRules"/>, and why.</summary>
public sealed class HiddenEntityFilter
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private readonly HashSet<string> _paths;
    private readonly List<(string Pattern, Regex Regex)> _patterns = [];
    private readonly List<string> _invalid = [];

    public HiddenEntityFilter(HiddenEntityRules rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Rules = rules;
        _paths = new HashSet<string>(rules.Paths, StringComparer.Ordinal);
        foreach (var pattern in rules.Patterns)
        {
            var text = pattern.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
            {
                continue;
            }

            try
            {
                _patterns.Add((text, Compile(text)));
            }
            catch (ArgumentException)
            {
                _invalid.Add(text);
            }
        }
    }

    public static HiddenEntityFilter None { get; } = new(HiddenEntityRules.None);

    public HiddenEntityRules Rules { get; }

    /// <summary>Patterns that aren't valid regular expressions, so they hide nothing.</summary>
    public IReadOnlyList<string> InvalidPatterns => _invalid;

    public bool IsHidden(EntityPath path) => Reason(path) is not null;

    /// <summary>Whether the entity was hidden on its own (so it can be shown again on its own).</summary>
    public bool IsHiddenDirectly(EntityPath path) => _paths.Contains(path.ToString());

    /// <summary>Why the entity is hidden, for a tooltip, or null when it isn't.</summary>
    public string? Reason(EntityPath path)
    {
        if (path.Kind is EntityKind.Subscription or EntityKind.Rule && Own(EntityPath.TopicPath(path.Topic!)) is not null)
        {
            return $"Topic {path.Topic} is hidden";
        }

        return Own(path);
    }

    private string? Own(EntityPath path)
    {
        if (_paths.Contains(path.ToString()))
        {
            return "Hidden";
        }

        if (Rules.HideMassTransitSideQueues && path.Kind == EntityKind.Queue && SideQueueKind(path.Name) is { } kind)
        {
            return $"MassTransit {kind} queue";
        }

        var full = path.ToString();
        foreach (var (pattern, regex) in _patterns)
        {
            try
            {
                if (regex.IsMatch(path.Name) || (full != path.Name && regex.IsMatch(full)))
                {
                    return $"Matches {pattern}";
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pattern too slow to evaluate hides nothing rather than freezing the sidebar.
            }
        }

        return null;
    }

    private static string? SideQueueKind(string name) =>
        name.Length > "_error".Length && name.EndsWith("_error", StringComparison.OrdinalIgnoreCase) ? "error"
        : name.Length > "_skipped".Length && name.EndsWith("_skipped", StringComparison.OrdinalIgnoreCase) ? "skipped"
        : null;

    private static Regex Compile(string pattern)
    {
        if (pattern.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            return new Regex(pattern[3..].Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        }

        var body = Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);
        return new Regex($"^{body}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    }
}
