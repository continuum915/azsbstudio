using AZBStudio.Core.Entities;
using AZBStudio.Core.Navigation;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Pinned queues and topics: listed in a section of their own above everything else, in the tree and in the flat
/// list, instead of where their name would put them. Search and the filter apply to them as to any other entity.
/// </summary>
public sealed partial class EntityBrowserViewModel
{
    /// <summary>Pinned entities as "queue:name" or "topic:name". Ones that don't exist right now are kept.</summary>
    private readonly HashSet<string> _pins = new(StringComparer.Ordinal);

    private static string PinKey(EntityPath path) => (path.Kind == EntityKind.Topic ? "topic:" : "queue:") + path.Name;

    /// <summary>Pins a queue or topic, or unpins it.</summary>
    [RelayCommand(CanExecute = nameof(CanTogglePin))]
    private void TogglePin(EntityRowViewModel? row)
    {
        if (row is null || !CanTogglePin(row))
        {
            return;
        }

        Flip(_pins, PinKey(row.Path));
        ApplyPins();
        Rebuild();
        TogglePinCommand.NotifyCanExecuteChanged();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool CanTogglePin(EntityRowViewModel? row) => row is not null && (row.CanPin || row.IsPinned);

    /// <summary>Whether a row counts in a section or group's total: the pinned section counts only what was pinned.</summary>
    private static bool IsCounted(EntityRowViewModel row, string groupKey) =>
        groupKey == PinnedSection ? row.IsPinned : !row.IsSubscription && !row.IsContext;

    private void ApplyPins()
    {
        foreach (var row in _rows.Values)
        {
            row.IsPinned = !row.IsSubscription && !row.IsRule && _pins.Contains(PinKey(row.Path));
        }
    }

    /// <summary>
    /// The end of a pinned entity's name: its last <paramref name="parts"/> parts, which tell deeply nested names
    /// apart in a narrow sidebar. A version such as "v1" comes along without counting as a part.
    /// </summary>
    internal static string PinLabel(string name, int parts = 2)
    {
        var segments = PrefixTree.Segments(name);
        var first = segments.Count;
        while (first > 0 && parts > 0)
        {
            first--;
            if (!IsVersion(name.AsSpan(segments[first].Start, segments[first].End - segments[first].Start)))
            {
                parts--;
            }
        }

        return name[segments[first].Start..];
    }

    /// <summary>A label for each name, longer where two would otherwise look the same.</summary>
    internal static IReadOnlyList<string> PinLabels(IReadOnlyList<string> names)
    {
        var labels = names.Select(n => PinLabel(n)).ToArray();
        for (var parts = 3; ; parts++)
        {
            var clashes = labels.Select((label, i) => (label, i))
                .GroupBy(x => x.label, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .SelectMany(g => g.Select(x => x.i))
                .Where(i => labels[i].Length < names[i].Length)
                .ToList();
            if (clashes.Count == 0)
            {
                return labels;
            }

            foreach (var i in clashes)
            {
                labels[i] = PinLabel(names[i], parts);
            }
        }
    }

    private static bool IsVersion(ReadOnlySpan<char> segment)
    {
        var digits = segment[0] is 'v' or 'V' ? segment[1..] : segment;
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9');
    }

    /// <summary>The pinned rows as a section's contents, by label.</summary>
    private static PrefixGroup<EntityRowViewModel> PinnedGroup(IEnumerable<EntityRowViewModel> rows)
    {
        var pinned = rows.ToList();
        var labels = PinLabels([.. pinned.Select(r => r.Name)]);
        var group = new PrefixGroup<EntityRowViewModel>(string.Empty, string.Empty, 0);
        group.Leaves.AddRange(pinned
            .Select((r, i) => new PrefixLeaf<EntityRowViewModel>(r, r.Name, labels[i]))
            .OrderBy(l => l.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Name, StringComparer.Ordinal));
        group.Count = group.Leaves.Count;
        return group;
    }

    /// <summary>Moves the pinned rows of a flat list, each with the subscriptions open under it, into a section above the rest.</summary>
    private List<SidebarRow> WithPinnedFirst(List<SidebarRow> list)
    {
        var under = new Dictionary<EntityRowViewModel, List<EntityRowViewModel>>();
        var rest = new List<EntityRowViewModel>();
        List<EntityRowViewModel>? current = null;
        foreach (var row in list.Cast<EntityRowViewModel>())
        {
            if (row.Depth == 0)
            {
                current = null;
                if (row.IsPinned)
                {
                    under[row] = current = [];
                    continue;
                }
            }

            (current ?? rest).Add(row);
        }

        if (under.Count == 0)
        {
            return list;
        }

        _groupsOf.Clear();
        _members.Clear();
        var result = new List<SidebarRow>();
        var pinned = new List<EntityRowViewModel>();
        foreach (var leaf in PinnedGroup(under.Keys).Leaves)
        {
            leaf.Item.ShowFullPath = false;
            leaf.Item.TreeLabel = leaf.Label;
            pinned.Add(leaf.Item);
            pinned.AddRange(under[leaf.Item]);
        }

        AddSection(PinnedSection, "Pinned", pinned);
        AddSection(OthersSection, "Everything else", rest);
        return result;

        void AddSection(string key, string title, List<EntityRowViewModel> rows)
        {
            if (rows.Count == 0)
            {
                return;
            }

            if (_revealTarget is { } target && rows.Any(r => r.Path == target))
            {
                _closedSections.Remove(key);
                _revealTarget = null;
            }

            var section = GetGroup(key, title, string.Empty, isSection: true, 0);
            section.IsExpanded = !_closedSections.Contains(key);
            section.EntityCount = rows.Count(r => IsCounted(r, key));
            _members[section] = rows;
            foreach (var row in rows)
            {
                _groupsOf[row] = [section];
            }

            UpdateTotals(section);
            result.Add(section);
            if (section.IsExpanded)
            {
                result.AddRange(rows);
            }
        }
    }
}
