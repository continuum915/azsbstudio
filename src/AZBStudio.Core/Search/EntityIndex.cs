using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Search;

/// <summary>
/// A search result: the entity and, when the match was not on its path, what matched. <paramref name="Fuzzy"/> marks
/// a loose match (the query's letters in order, not side by side).
/// </summary>
public sealed record SearchHit(EntityPath Path, string? Hint, bool Fuzzy = false);

/// <summary>Extra searchable text for an entity, such as a rule expression or a forward target.</summary>
public sealed record SearchKeyword(string Text, string Hint);

/// <summary>
/// In-memory index for search-as-you-type. Matching is local only (no network). Ranking:
/// substring on the path (earlier first), then substring on keywords (rule names, filter
/// expressions, forward targets), then fuzzy subsequence on the path.
/// </summary>
public sealed class EntityIndex
{
    private readonly List<Entry> _entries = [];

    public int Count => _entries.Count;

    public void Replace(IEnumerable<EntityPath> paths) =>
        Replace(paths.Select(p => (p, (IReadOnlyList<SearchKeyword>)[])));

    public void Replace(IEnumerable<(EntityPath Path, IReadOnlyList<SearchKeyword> Keywords)> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _entries.Clear();
        _entries.AddRange(entries.Select(e => new Entry(e.Path, e.Path.ToString(), e.Keywords)));
        _entries.Sort((a, b) => string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<EntityPath> Search(string? query, int limit = int.MaxValue) =>
        SearchHits(query, limit).Select(h => h.Path).ToList();

    public IReadOnlyList<SearchHit> SearchHits(string? query, int limit = int.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _entries.Take(limit).Select(e => new SearchHit(e.Path, null)).ToList();
        }

        var q = query.Trim();
        var onPath = new List<(Entry Entry, int Position)>();
        var onKeyword = new List<SearchHit>();
        var fuzzy = new List<Entry>();

        foreach (var entry in _entries)
        {
            var position = entry.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (position >= 0)
            {
                onPath.Add((entry, position));
                continue;
            }

            var keyword = entry.Keywords.FirstOrDefault(k => k.Text.Contains(q, StringComparison.OrdinalIgnoreCase));
            if (keyword is not null)
            {
                onKeyword.Add(new SearchHit(entry.Path, keyword.Hint));
            }
            else if (IsSubsequence(q, entry.Text))
            {
                fuzzy.Add(entry);
            }
        }

        return onPath
            .OrderBy(m => m.Position)
            .Select(m => new SearchHit(m.Entry.Path, null))
            .Concat(onKeyword)
            .Concat(fuzzy.Select(e => new SearchHit(e.Path, null, Fuzzy: true)))
            .Take(limit)
            .ToList();
    }

    internal static bool IsSubsequence(string query, string text)
    {
        var i = 0;
        foreach (var c in text)
        {
            if (i < query.Length && char.ToUpperInvariant(c) == char.ToUpperInvariant(query[i]))
            {
                i++;
            }
        }

        return i == query.Length;
    }

    /// <summary>Keywords for an entity: rule names and filters, and forward targets.</summary>
    public static IReadOnlyList<SearchKeyword> KeywordsFor(EntitySettings? settings)
    {
        var keywords = new List<SearchKeyword>();
        if (settings is ReceivableSettings r)
        {
            if (r.ForwardTo is { } fwd)
            {
                keywords.Add(new SearchKeyword(fwd, $"forwards to {fwd}"));
            }

            if (r.ForwardDeadLetteredMessagesTo is { } dlq)
            {
                keywords.Add(new SearchKeyword(dlq, $"dead-letters to {dlq}"));
            }
        }

        if (settings is SubscriptionSettings s)
        {
            foreach (var rule in s.Rules)
            {
                var filter = rule.Filter.Describe();
                keywords.Add(new SearchKeyword(rule.Name, $"rule {rule.Name}"));
                keywords.Add(new SearchKeyword(filter, $"filter: {filter}"));
                if (rule.Action is { } action)
                {
                    keywords.Add(new SearchKeyword(action, $"action: {action}"));
                }
            }
        }

        return keywords;
    }

    private sealed record Entry(EntityPath Path, string Text, IReadOnlyList<SearchKeyword> Keywords);
}
