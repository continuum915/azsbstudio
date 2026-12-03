namespace AZBStudio.Core.Navigation;

/// <summary>
/// Groups names that share a prefix into a tree, for the sidebar. Names are split only on <c>.</c> and
/// <c>/</c> (never on <c>_</c> or <c>-</c>); a group is made only where 2 or more names share it, and a group
/// whose only child is another group is merged with it, so <c>a.b.c.x</c> and <c>a.b.c.y</c> give one
/// group <c>a.b.c</c> rather than three nested ones.
/// </summary>
public static class PrefixTree
{
    /// <summary>Builds the tree for <paramref name="items"/>. Siblings are sorted groups first, then leaves, each by label.</summary>
    public static PrefixGroup<T> Build<T>(IEnumerable<T> items, Func<T, string> nameOf)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(nameOf);

        var root = new RawNode<T>(0);
        foreach (var item in items)
        {
            var name = nameOf(item);
            var node = root;
            foreach (var (start, end) in Segments(name))
            {
                var segment = name[start..end];
                if (!node.Children.TryGetValue(segment, out var child))
                {
                    child = new RawNode<T>(end);
                    node.Children[segment] = child;
                }

                node.Count++;
                node = child;
            }

            node.Count++;
            node.Items.Add((item, name));
        }

        var result = new PrefixGroup<T>(string.Empty, string.Empty, 0);
        Emit(root, result);
        return result;
    }

    /// <summary>
    /// Where <paramref name="name"/> splits: on each <c>.</c> or <c>/</c> that has a non-separator on both sides,
    /// so a leading, trailing or doubled separator stays part of its neighbour and no segment is empty.
    /// </summary>
    public static IReadOnlyList<(int Start, int End)> Segments(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var result = new List<(int, int)>();
        var start = 0;
        for (var i = 1; i < name.Length - 1; i++)
        {
            if (IsSeparator(name[i]) && !IsSeparator(name[i - 1]) && !IsSeparator(name[i + 1]))
            {
                result.Add((start, i));
                start = i + 1;
            }
        }

        result.Add((start, name.Length));
        return result;
    }

    private static bool IsSeparator(char c) => c is '.' or '/';

    private static void Emit<T>(RawNode<T> node, PrefixGroup<T> target)
    {
        foreach (var (item, name) in node.Items)
        {
            target.Leaves.Add(new PrefixLeaf<T>(item, name, LeafLabel(name, target.PrefixLength)));
        }

        foreach (var child in node.Children.Values)
        {
            if (child.Count < 2)
            {
                var (item, name) = child.Single();
                target.Leaves.Add(new PrefixLeaf<T>(item, name, LeafLabel(name, target.PrefixLength)));
                continue;
            }

            // Merge a chain of groups that each hold nothing but one more group.
            var end = child;
            while (end.Items.Count == 0 && end.Children.Count == 1)
            {
                end = end.Children.Values.First();
            }

            var sample = end.SampleName();
            var group = new PrefixGroup<T>(
                sample[..end.End],
                sample[target.PrefixLength..end.End],
                end.End + 1);
            Emit(end, group);
            target.Groups.Add(group);
        }

        target.Groups.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label));
        // A name that is the group's own prefix comes first, then the rest by label.
        target.Leaves.Sort((a, b) =>
            (a.Name.Length < target.PrefixLength).CompareTo(b.Name.Length < target.PrefixLength) is var own and not 0 ? -own
            : StringComparer.OrdinalIgnoreCase.Compare(a.Label, b.Label) is var c and not 0 ? c
            : StringComparer.Ordinal.Compare(a.Name, b.Name));
        target.Count = target.Groups.Sum(g => g.Count) + target.Leaves.Count;
    }

    /// <summary>What a leaf shows under its group: the rest of its name, or its whole last segment when nothing is left.</summary>
    private static string LeafLabel(string name, int prefixLength)
    {
        if (prefixLength < name.Length)
        {
            return name[prefixLength..];
        }

        var segments = Segments(name);
        return name[segments[^1].Start..];
    }

    private sealed class RawNode<T>(int end)
    {
        /// <summary>Where this node's prefix ends in the names under it.</summary>
        public int End { get; } = end;

        public Dictionary<string, RawNode<T>> Children { get; } = new(StringComparer.OrdinalIgnoreCase);

        public List<(T Item, string Name)> Items { get; } = [];

        /// <summary>Names at or under this node.</summary>
        public int Count { get; set; }

        public (T Item, string Name) Single() => Items.Count > 0 ? Items[0] : Children.Values.First().Single();

        public string SampleName() => Single().Name;
    }
}

/// <summary>A group of names sharing <see cref="Prefix"/>, or the root (empty prefix).</summary>
public sealed class PrefixGroup<T>(string prefix, string label, int prefixLength)
{
    /// <summary>The full shared prefix, e.g. <c>company.messages</c>; a stable key for remembering whether it is open.</summary>
    public string Prefix { get; } = prefix;

    /// <summary>The part this group adds to its parent's prefix, e.g. <c>workqueues.v1.salesorders.jobs</c>.</summary>
    public string Label { get; } = label;

    /// <summary>Characters of each name taken by the prefix and the separator after it.</summary>
    public int PrefixLength { get; } = prefixLength;

    public List<PrefixGroup<T>> Groups { get; } = [];

    public List<PrefixLeaf<T>> Leaves { get; } = [];

    /// <summary>Names at or under this group.</summary>
    public int Count { get; internal set; }
}

/// <summary>A name in the tree, with what it shows under its group.</summary>
public sealed record PrefixLeaf<T>(T Item, string Name, string Label);
