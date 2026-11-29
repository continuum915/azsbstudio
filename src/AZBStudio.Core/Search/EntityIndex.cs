using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Search;

/// <summary>
/// In-memory index over entity paths for search-as-you-type. Matching is local only (no network):
/// substring hits rank first (earlier position first), then fuzzy subsequence hits.
/// </summary>
public sealed class EntityIndex
{
    private readonly List<Entry> _entries = [];

    public int Count => _entries.Count;

    public void Replace(IEnumerable<EntityPath> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _entries.Clear();
        _entries.AddRange(paths.Select(p => new Entry(p, p.ToString())));
        _entries.Sort((a, b) => string.Compare(a.Text, b.Text, StringComparison.OrdinalIgnoreCase));
    }

    public IReadOnlyList<EntityPath> Search(string? query, int limit = int.MaxValue)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return _entries.Take(limit).Select(e => e.Path).ToList();
        }

        var q = query.Trim();
        var substring = new List<(Entry Entry, int Position)>();
        var fuzzy = new List<Entry>();

        foreach (var entry in _entries)
        {
            var position = entry.Text.IndexOf(q, StringComparison.OrdinalIgnoreCase);
            if (position >= 0)
            {
                substring.Add((entry, position));
            }
            else if (IsSubsequence(q, entry.Text))
            {
                fuzzy.Add(entry);
            }
        }

        return substring
            .OrderBy(m => m.Position)
            .Select(m => m.Entry)
            .Concat(fuzzy)
            .Take(limit)
            .Select(e => e.Path)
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

    private readonly record struct Entry(EntityPath Path, string Text);
}
