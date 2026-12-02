using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Filtering;

/// <summary>How a queue role is treated by the filter.</summary>
public enum RoleMode
{
    Show,
    Hide,
    Only,
}

/// <summary>Which role a queue plays in MassTransit's topology, judged by its name.</summary>
public enum QueueRole
{
    /// <summary>Any queue that isn't an error or skipped queue.</summary>
    Endpoint,

    /// <summary>"name_error": messages whose consumer threw after all retries.</summary>
    Error,

    /// <summary>"name_skipped": messages that arrived with no consumer for their type.</summary>
    Skipped,
}

/// <summary>
/// What the sidebar and live counts list for one connection: entity types, queue roles, state, name patterns and
/// entities hidden one by one. Saved per connection. The routing map ignores it and always shows everything.
/// Nothing here changes the namespace.
/// </summary>
public sealed record EntityViewFilter
{
    public static EntityViewFilter Default { get; } = new();

    public bool ShowTopics { get; init; } = true;

    public bool ShowSubscriptions { get; init; } = true;

    public bool ShowQueues { get; init; } = true;

    public RoleMode Endpoints { get; init; }

    public RoleMode Errors { get; init; }

    public RoleMode Skipped { get; init; }

    /// <summary>Only entities that auto-forward (messages or dead letters).</summary>
    public bool ForwardingOnly { get; init; }

    /// <summary>Only entities with dead letters, as far as their counts are known.</summary>
    public bool DeadLettersOnly { get; init; }

    /// <summary>
    /// When any are set, only names matching one of them are listed. <c>*</c> and <c>?</c> are wildcards and the whole
    /// name must match; "re:" makes the rest a regular expression. Matching ignores case. Lines starting with # are ignored.
    /// A subscription also matches on its full path ("orders/subscriptions/*").
    /// </summary>
    public IReadOnlyList<string> Include { get; init; } = [];

    /// <summary>Names matching any of these are left out. Same syntax as <see cref="Include"/>.</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];

    /// <summary>Entities hidden one by one from the right-click menu, as <see cref="EntityPath.ToString"/> paths.</summary>
    public IReadOnlyList<string> Hidden { get; init; } = [];

    /// <summary>Shows hidden entities again, dimmed and tagged "hidden".</summary>
    public bool ShowHidden { get; init; }

    [JsonIgnore]
    public bool IsDefault =>
        ShowTopics && ShowSubscriptions && ShowQueues && Endpoints == RoleMode.Show && Errors == RoleMode.Show &&
        Skipped == RoleMode.Show && !ForwardingOnly && !DeadLettersOnly && Include.Count == 0 && Exclude.Count == 0 &&
        Hidden.Count == 0 && !ShowHidden;

    /// <summary>A state filter is set, so the sidebar lists matches flat instead of as a tree.</summary>
    [JsonIgnore]
    public bool HasStateFilter => ForwardingOnly || DeadLettersOnly;

    public RoleMode ModeOf(QueueRole role) => role switch
    {
        QueueRole.Error => Errors,
        QueueRole.Skipped => Skipped,
        _ => Endpoints,
    };

    public EntityViewFilter WithMode(QueueRole role, RoleMode mode) => role switch
    {
        QueueRole.Error => this with { Errors = mode },
        QueueRole.Skipped => this with { Skipped = mode },
        _ => this with { Endpoints = mode },
    };

    public EntityViewFilter WithHidden(EntityPath path, bool hidden)
    {
        var key = path.ToString();
        var rest = Hidden.Where(p => !string.Equals(p, key, StringComparison.Ordinal));
        return this with { Hidden = hidden ? [.. rest, key] : [.. rest] };
    }

    public EntityViewFilter WithExclude(string pattern)
    {
        var trimmed = pattern.Trim();
        return trimmed.Length == 0 || Exclude.Contains(trimmed, StringComparer.OrdinalIgnoreCase)
            ? this
            : this with { Exclude = [.. Exclude, trimmed] };
    }

    /// <summary>Parses a patterns box: one pattern per line, blank lines dropped.</summary>
    public static IReadOnlyList<string> ParsePatterns(string? text) =>
        [.. (text ?? string.Empty).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)];

    /// <summary>The role a queue plays, from its name.</summary>
    public static QueueRole RoleOf(string queueName)
    {
        ArgumentNullException.ThrowIfNull(queueName);
        return queueName.Length > "_error".Length && queueName.EndsWith("_error", StringComparison.OrdinalIgnoreCase) ? QueueRole.Error
            : queueName.Length > "_skipped".Length && queueName.EndsWith("_skipped", StringComparison.OrdinalIgnoreCase) ? QueueRole.Skipped
            : QueueRole.Endpoint;
    }

    /// <summary>
    /// A pattern that would match entities like this one: "*_error" for "orders_error", "contoso.orders.*" for
    /// "contoso.orders.ordersubmitted", otherwise the name itself.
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

/// <summary>Evaluates an <see cref="EntityViewFilter"/> against entities, with its patterns compiled once.</summary>
public sealed class EntityFilterEvaluator
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private readonly HashSet<string> _hidden;
    private readonly List<Regex> _include = [];
    private readonly List<(string Pattern, Regex Regex)> _exclude = [];
    private readonly List<string> _invalid = [];
    private readonly bool _anyOnly;

    public EntityFilterEvaluator(EntityViewFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        Filter = filter;
        _hidden = new HashSet<string>(filter.Hidden, StringComparer.Ordinal);
        _include.AddRange(Compile(filter.Include).Select(p => p.Regex));
        _exclude.AddRange(Compile(filter.Exclude));
        _anyOnly = filter.Endpoints == RoleMode.Only || filter.Errors == RoleMode.Only || filter.Skipped == RoleMode.Only;
    }

    public static EntityFilterEvaluator Default { get; } = new(EntityViewFilter.Default);

    public EntityViewFilter Filter { get; }

    /// <summary>Patterns that aren't valid regular expressions, so they match nothing.</summary>
    public IReadOnlyList<string> InvalidPatterns => _invalid;

    /// <summary>Why the entity is hidden one by one ("Hidden", or its topic is), or null.</summary>
    public string? HiddenReason(EntityPath path)
    {
        if (_hidden.Contains(path.ToString()))
        {
            return "Hidden";
        }

        return path.Kind is EntityKind.Subscription or EntityKind.Rule && _hidden.Contains(path.Topic!)
            ? $"Topic {path.Topic} is hidden"
            : null;
    }

    public bool IsHiddenDirectly(EntityPath path) => _hidden.Contains(path.ToString());

    /// <summary>
    /// Whether the type, role, state and name filters let the entity through. Hidden entities are judged separately
    /// with <see cref="HiddenReason"/>. <paramref name="hasDeadLetters"/> null skips the dead-letter filter.
    /// </summary>
    public bool Passes(EntityPath path, EntitySettings? settings, bool? hasDeadLetters)
    {
        var typeOk = path.Kind switch
        {
            EntityKind.Topic => Filter.ShowTopics,
            EntityKind.Subscription => Filter.ShowSubscriptions,
            EntityKind.Queue => Filter.ShowQueues,
            _ => false,
        };
        if (!typeOk)
        {
            return false;
        }

        // Roles: "Only" on any role lists queues in those roles and nothing else, topics and subscriptions included.
        if (path.Kind == EntityKind.Queue)
        {
            var mode = Filter.ModeOf(EntityViewFilter.RoleOf(path.Name));
            if (_anyOnly ? mode != RoleMode.Only : mode == RoleMode.Hide)
            {
                return false;
            }
        }
        else if (_anyOnly)
        {
            return false;
        }

        if (Filter.ForwardingOnly && settings is not ReceivableSettings { ForwardTo: not null } and not ReceivableSettings { ForwardDeadLetteredMessagesTo: not null })
        {
            return false;
        }

        if (Filter.DeadLettersOnly && hasDeadLetters == false)
        {
            return false;
        }

        if (_include.Count > 0 && !_include.Any(r => Matches(r, path)))
        {
            return false;
        }

        return !_exclude.Any(e => Matches(e.Regex, path));
    }

    private static bool Matches(Regex regex, EntityPath path)
    {
        try
        {
            var full = path.ToString();
            return regex.IsMatch(path.Name) || (full != path.Name && regex.IsMatch(full));
        }
        catch (RegexMatchTimeoutException)
        {
            // A pattern too slow to evaluate matches nothing rather than freezing the sidebar.
            return false;
        }
    }

    private List<(string Pattern, Regex Regex)> Compile(IEnumerable<string> patterns)
    {
        var list = new List<(string, Regex)>();
        foreach (var pattern in patterns)
        {
            var text = pattern.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
            {
                continue;
            }

            try
            {
                list.Add((text, ToRegex(text)));
            }
            catch (ArgumentException)
            {
                _invalid.Add(text);
            }
        }

        return list;
    }

    private static Regex ToRegex(string pattern)
    {
        if (pattern.StartsWith("re:", StringComparison.OrdinalIgnoreCase))
        {
            return new Regex(pattern[3..].Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
        }

        var body = Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);
        return new Regex($"^{body}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);
    }
}
