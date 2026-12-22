using System.Globalization;
using System.Text;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Core.Comparison;

public enum ComparisonState
{
    Same,
    Different,
    OnlyLeft,
    OnlyRight,
}

/// <summary>One setting or rule that isn't the same on both sides.</summary>
/// <param name="Setting">What it can be left out by, one of the names in <see cref="ComparedSettings"/>.</param>
/// <param name="Label">What to show: the setting, or which rule.</param>
public sealed record SettingDifference(string Setting, string Label, string Left, string Right);

/// <summary>A queue, topic or subscription on either side or both.</summary>
public sealed record EntityComparison(EntityPath? Left, EntityPath? Right, ComparisonState State, IReadOnlyList<SettingDifference> Differences)
{
    public EntityPath Path => Left ?? Right!.Value;

    /// <summary>For a topic on one side only: how many subscriptions it has there, which aren't listed one by one.</summary>
    public int Subscriptions { get; init; }

    /// <summary>For an entity on one side only: the kind of entity that has its name on the other side.</summary>
    public EntityKind? OtherKind { get; init; }
}

/// <summary>The settings a comparison looks at.</summary>
public static class ComparedSettings
{
    public const string Status = "Status";
    public const string Rules = "Rules";
    public const string MaxSize = "Max size";
    public const string TimeToLive = "Default message TTL";
    public const string Partitioned = "Partitioned";

    /// <summary>
    /// What the emulator can't match: entities are 100 MB, messages live an hour at most and partitioning isn't supported
    /// (learn.microsoft.com/azure/service-bus-messaging/overview-emulator). They'd differ from Azure on nearly every entity.
    /// </summary>
    public static IReadOnlyList<string> EmulatorLimits { get; } = [MaxSize, TimeToLive, Partitioned];
}

/// <summary>What differs between two namespaces. Entity and rule names match whatever their case, as in Service Bus.</summary>
public sealed record NamespaceComparison(IReadOnlyList<EntityComparison> Entities)
{
    /// <summary>Entities on the right that the left's incomplete list doesn't have, so they may or may not be there.</summary>
    public int NotKnownOnLeft { get; init; }

    public int NotKnownOnRight { get; init; }

    /// <summary>On both sides, but with settings that can't be read on at least one.</summary>
    public int SettingsNotKnown { get; init; }

    public static NamespaceComparison Compare(NamespaceSnapshot left, NamespaceSnapshot right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var unread = left.UnreadTopics.Concat(right.UnreadTopics).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var l = Index(left, unread);
        var r = Index(right, unread);
        var found = new List<EntityComparison>();
        var settingsNotKnown = 0;

        foreach (var (key, a) in l)
        {
            if (!r.TryGetValue(key, out var b))
            {
                continue;
            }

            if (a.Settings is not { AddedByName: not true } x || b.Settings is not { AddedByName: not true } y)
            {
                settingsNotKnown++;
                continue;
            }

            var differences = Differences(x, y);
            found.Add(new EntityComparison(a.Path, b.Path, differences.Count == 0 ? ComparisonState.Same : ComparisonState.Different, differences));
        }

        var notKnownOnRight = OnlyOn(l, r, right.IsComplete, ComparisonState.OnlyLeft, found);
        var notKnownOnLeft = OnlyOn(r, l, left.IsComplete, ComparisonState.OnlyRight, found);
        found.Sort((a, b) => string.Compare(SortKey(a.Path), SortKey(b.Path), StringComparison.OrdinalIgnoreCase));
        return new NamespaceComparison(found)
        {
            NotKnownOnLeft = notKnownOnLeft,
            NotKnownOnRight = notKnownOnRight,
            SettingsNotKnown = settingsNotKnown,
        };
    }

    private static string Key(EntityPath path) => $"{(int)path.Kind}:{path}";

    // A topic's subscriptions come straight after it: "\u0001" sorts before anything a name can hold.
    private static string SortKey(EntityPath path) => path.Topic is { } topic ? $"{topic}\u0001{path.Name}" : path.Name;

    private static Dictionary<string, EntityDescriptor> Index(NamespaceSnapshot side, HashSet<string> unreadTopics)
    {
        var index = new Dictionary<string, EntityDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var entity in side.Entities)
        {
            // A capture's or live tail's temporary subscription is gone again in a moment.
            if (entity.Path.Kind != EntityKind.Rule && !CaptureSubscription.Is(entity.Path) && !(entity.Path.Topic is { } topic && unreadTopics.Contains(topic)))
            {
                index[Key(entity.Path)] = entity;
            }
        }

        return index;
    }

    /// <summary>Adds what's in <paramref name="here"/> alone, or returns how many when the other list may be missing them.</summary>
    private static int OnlyOn(
        Dictionary<string, EntityDescriptor> here, Dictionary<string, EntityDescriptor> there, bool isOtherComplete, ComparisonState state, List<EntityComparison> found)
    {
        var alone = here.Where(e => !there.ContainsKey(e.Key)).Select(e => e.Value.Path).ToList();
        if (!isOtherComplete)
        {
            return alone.Count;
        }

        var topics = alone.Where(p => p.Kind == EntityKind.Topic).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var subscriptions = alone.Where(p => p.Kind == EntityKind.Subscription).ToLookup(p => p.Topic!, StringComparer.OrdinalIgnoreCase);
        foreach (var path in alone.Where(p => p.Topic is null || !topics.Contains(p.Topic)))
        {
            EntityPath? twin = path.Kind switch
            {
                EntityKind.Queue => EntityPath.TopicPath(path.Name),
                EntityKind.Topic => EntityPath.Queue(path.Name),
                _ => null,
            };
            found.Add(new EntityComparison(
                state == ComparisonState.OnlyLeft ? path : null,
                state == ComparisonState.OnlyRight ? path : null,
                state,
                [])
            {
                Subscriptions = path.Kind == EntityKind.Topic ? subscriptions[path.Name].Count() : 0,
                OtherKind = twin is { } other && there.ContainsKey(Key(other)) ? other.Kind : null,
            });
        }

        return 0;
    }

    private static List<SettingDifference> Differences(EntitySettings left, EntitySettings right)
    {
        var differences = new List<SettingDifference>();
        foreach (var (a, b) in Values(left).Zip(Values(right)))
        {
            if (!string.Equals(a.Value, b.Value, a.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                differences.Add(new SettingDifference(a.Name, a.Name, a.Value, b.Value));
            }
        }

        if (left is SubscriptionSettings l && right is SubscriptionSettings r)
        {
            differences.AddRange(RuleDifferences(l.Rules, r.Rules));
        }

        return differences;
    }

    /// <summary>Every setting as shown. Both sides are the same kind, so the lists line up.</summary>
    private static IEnumerable<(string Name, string Value, bool IgnoreCase)> Values(EntitySettings settings)
    {
        static (string, string, bool) Plain(string name, object? value) => (name, value is null ? "Default" : EntityDetailViewModel.FormatValue(value), false);
        static (string, string, bool) Target(string name, string? value) => (name, EntitySettings.NormalizeForwardTarget(value) ?? "None", true);
        static (string, string, bool) Lifetime(string name, TimeSpan? value) => Plain(name, value ?? TimeSpan.MaxValue);
        static string? Size(long? value, string unit) => value is { } v ? string.Create(CultureInfo.CurrentCulture, $"{v:N0} {unit}") : null;
        static (string, string, bool) Window(bool on, TimeSpan? value) => on ? Plain("Duplicate detection window", value) : ("Duplicate detection window", "Off", false);

        yield return Plain(ComparedSettings.Status, settings.Status ?? "Active");
        if (settings is ReceivableSettings r)
        {
            yield return Target("Forward to", r.ForwardTo);
            yield return Target("Forward dead-letters to", r.ForwardDeadLetteredMessagesTo);
            yield return Plain("Max delivery count", r.MaxDeliveryCount);
            yield return Plain("Lock duration", r.LockDuration);
            yield return Plain("Requires session", r.RequiresSession);
            yield return Plain("Dead-letter on expiration", r.DeadLetteringOnMessageExpiration);
        }

        if (settings is SubscriptionSettings s)
        {
            yield return Plain("Dead-letter on filter errors", s.DeadLetteringOnFilterEvaluationExceptions);
        }

        if (settings is QueueSettings q)
        {
            yield return Plain(ComparedSettings.MaxSize, Size(q.MaxSizeInMegabytes, "MB"));
            yield return Plain("Max message size", Size(q.MaxMessageSizeInKilobytes, "KB"));
            yield return Plain("Duplicate detection", q.RequiresDuplicateDetection);
            yield return Window(q.RequiresDuplicateDetection, q.DuplicateDetectionHistoryTimeWindow);
            yield return Plain(ComparedSettings.Partitioned, q.EnablePartitioning);
        }

        if (settings is TopicSettings t)
        {
            yield return Plain(ComparedSettings.MaxSize, Size(t.MaxSizeInMegabytes, "MB"));
            yield return Plain("Max message size", Size(t.MaxMessageSizeInKilobytes, "KB"));
            yield return Plain("Duplicate detection", t.RequiresDuplicateDetection);
            yield return Window(t.RequiresDuplicateDetection, t.DuplicateDetectionHistoryTimeWindow);
            yield return Plain(ComparedSettings.Partitioned, t.EnablePartitioning);
            yield return Plain("Support ordering", t.SupportOrdering);
        }

        yield return Lifetime(ComparedSettings.TimeToLive, settings.DefaultMessageTimeToLive);
        yield return Lifetime("Auto-delete on idle", settings.AutoDeleteOnIdle);
        yield return Plain("Batched operations", settings.EnableBatchedOperations);
        yield return Plain("User metadata", string.IsNullOrEmpty(settings.UserMetadata) ? "None" : settings.UserMetadata);
    }

    // ---- Rules ----

    private static IEnumerable<SettingDifference> RuleDifferences(IReadOnlyList<RuleSettings> left, IReadOnlyList<RuleSettings> right)
    {
        var onlyLeft = new List<RuleSettings>();
        var onlyRight = right.ToList();
        foreach (var a in left)
        {
            var i = onlyRight.FindIndex(b => string.Equals(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
            if (i < 0)
            {
                onlyLeft.Add(a);
                continue;
            }

            var b = onlyRight[i];
            onlyRight.RemoveAt(i);
            if (Canonical(a) != Canonical(b))
            {
                var (x, y) = (Show(a), Show(b));
                yield return x == y
                    ? new SettingDifference(ComparedSettings.Rules, $"Rule {a.Name}", ShowWithTypes(a), ShowWithTypes(b))
                    : new SettingDifference(ComparedSettings.Rules, $"Rule {a.Name}", x, y);
            }
        }

        // The same rule under another name delivers the same messages, so it's one difference rather than two missing rules.
        foreach (var a in onlyLeft)
        {
            var i = onlyRight.FindIndex(b => Canonical(a) == Canonical(b));
            if (i < 0)
            {
                yield return new SettingDifference(ComparedSettings.Rules, $"Rule {a.Name}", Show(a), "No such rule");
                continue;
            }

            yield return new SettingDifference(ComparedSettings.Rules, "Rule name (same filter)", a.Name, onlyRight[i].Name);
            onlyRight.RemoveAt(i);
        }

        foreach (var b in onlyRight)
        {
            yield return new SettingDifference(ComparedSettings.Rules, $"Rule {b.Name}", "No such rule", Show(b));
        }
    }

    private static string Show(RuleSettings rule) => rule.Filter.Describe() + ShowAction(rule);

    private static string ShowAction(RuleSettings rule) => string.IsNullOrWhiteSpace(rule.Action) ? string.Empty : $"\nAction: {rule.Action}";

    /// <summary>For filters that read the same but compare a property as different types, or are of different kinds.</summary>
    private static string ShowWithTypes(RuleSettings rule) => rule.Filter switch
    {
        { Kind: FilterKind.Correlation, Correlation: { } c } =>
            string.Join(", ", (c with { Properties = [] }).Conditions().Select(p => $"{p.Name} = {p.Value}")
                .Concat(c.Properties.Select(p => $"{p.Name} = {p.Value} ({p.Type})"))) + ShowAction(rule),
        var filter => $"{filter.Describe()} ({filter.Kind})" + ShowAction(rule),
    };

    /// <summary>A form that's equal when two rules do the same: spacing in SQL and the order of conditions don't count.</summary>
    private static string Canonical(RuleSettings rule)
    {
        var filter = rule.Filter.Kind switch
        {
            FilterKind.Sql => Squeeze(rule.Filter.SqlExpression) switch
            {
                "1=1" => "true", // What a match-everything filter is underneath.
                "1=0" => "false",
                var sql => $"sql:{sql}",
            },
            FilterKind.True => "true",
            FilterKind.False => "false",
            _ => "correlation:" + CanonicalCorrelation(rule.Filter.Correlation ?? new CorrelationFilterSettings()),
        };
        return $"{filter}\n{Squeeze(rule.Action)}";
    }

    private static string CanonicalCorrelation(CorrelationFilterSettings c)
    {
        static string Part(string name, string value, string type) => $"{name.Length}:{name}={value.Length}:{value}:{type}";
        var system = (c with { Properties = [] }).Conditions().Select(p => Part(p.Name, p.Value, "system"));
        var custom = c.Properties.Select(p => Part(p.Name, p.Value, p.Type)).Order(StringComparer.Ordinal);
        return string.Join(";", system.Concat(custom));
    }

    /// <summary>
    /// Drops the spacing that can't matter: all of it beside an operator or bracket, and all but one space between words.
    /// Quoted text ('…', "…" and […]) is kept as it is.
    /// </summary>
    internal static string Squeeze(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            return string.Empty;
        }

        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '.' or '$' or '@' or '#' or '\'' or '"' or '[' or ']';
        var text = new StringBuilder(sql.Length);
        var space = false;
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space && text.Length > 0 && IsWord(text[^1]) && IsWord(c))
            {
                text.Append(' ');
            }

            space = false;
            text.Append(c);
            if (c is '\'' or '"' or '[')
            {
                var close = c == '[' ? ']' : c;
                while (++i < sql.Length)
                {
                    text.Append(sql[i]);
                    if (sql[i] == close)
                    {
                        break;
                    }
                }
            }
        }

        return text.ToString();
    }
}
