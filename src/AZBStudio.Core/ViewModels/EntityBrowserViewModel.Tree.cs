using System.ComponentModel;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.Navigation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// The sidebar's tree view: Topics and Queues sections (under the pinned entities, if any), each grouping names that share a prefix
/// (<see cref="PrefixTree"/>), with MassTransit _error/_skipped queues nested under their endpoint queue.
/// </summary>
public sealed partial class EntityBrowserViewModel
{
    private const string PinnedSection = "section:p";
    private const string OthersSection = "section:o";
    private const string TopicSection = "section:t";
    private const string QueueSection = "section:q";

    /// <summary>Open groups ("t:prefix", "q:prefix") and open endpoint queues ("queue:name").</summary>
    private readonly HashSet<string> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _closedSections = new(StringComparer.Ordinal);

    /// <summary>Groups closed by hand while search or a state filter opens everything; forgotten when those change.</summary>
    private readonly HashSet<string> _closedWhileOpenAll = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GroupRowViewModel> _groups = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>For each entity row in the tree, the groups (and section) it counts towards.</summary>
    private readonly Dictionary<EntityRowViewModel, List<GroupRowViewModel>> _groupsOf = [];
    private readonly Dictionary<GroupRowViewModel, List<EntityRowViewModel>> _members = [];

    /// <summary>For each endpoint queue, its nested _error/_skipped queues.</summary>
    private readonly Dictionary<EntityRowViewModel, List<EntityRowViewModel>> _nested = [];
    private readonly Dictionary<EntityRowViewModel, EntityRowViewModel> _endpointOf = [];

    private EntityPath? _revealTarget;
    private bool _openAll;

    /// <summary>Show the sidebar as a tree of name-prefix groups (the default) rather than one flat list.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewToggleText))]
    public partial bool IsTreeView { get; set; } = true;

    /// <summary>The sidebar button that switches views, named for the view it switches to.</summary>
    public string ViewToggleText => IsTreeView ? "Flat list" : "Group names";

    [RelayCommand]
    private void ToggleView() => IsTreeView = !IsTreeView;

    /// <summary>Raised when the user opens or closes something, or switches tree/flat, so the layout can be saved.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>Every row the list shows, in order: section headers and groups as well as entities.</summary>
    public System.Collections.ObjectModel.ObservableCollection<SidebarRow> Items { get; } = [];

    /// <summary>The selected list row: an entity (then also <see cref="SelectedRow"/>) or a group.</summary>
    public SidebarRow? SelectedItem
    {
        get => _syncing ? null : (SidebarRow?)SelectedRow ?? SelectedGroup;
        set
        {
            if (_syncing)
            {
                // The list drops its selection when that row moves, which isn't the user deselecting it.
                return;
            }

            if (value is GroupRowViewModel group)
            {
                SelectedGroup = group;
                SelectedRow = null;
            }
            else
            {
                SelectedGroup = null;
                SelectedRow = value as EntityRowViewModel;
            }

            OnPropertyChanged();
        }
    }

    /// <summary>The group selected in the list (by keyboard or right-click), for its menu.</summary>
    [ObservableProperty]
    public partial GroupRowViewModel? SelectedGroup { get; set; }

    public SidebarLayout Layout => new(
        !IsTreeView,
        [.. _open.Order(StringComparer.OrdinalIgnoreCase), .. _expandedTopics.Order(StringComparer.Ordinal).Select(t => "topic:" + t)],
        [.. _closedSections.Order(StringComparer.Ordinal)])
    {
        Pinned = [.. _pins.Order(StringComparer.Ordinal)],
    };

    /// <summary>Restores a profile's saved layout without raising <see cref="LayoutChanged"/>.</summary>
    public void SetLayout(SidebarLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _open.Clear();
        _expandedTopics.Clear();
        foreach (var key in layout.Open)
        {
            if (key.StartsWith("topic:", StringComparison.Ordinal))
            {
                _expandedTopics.Add(key["topic:".Length..]);
            }
            else
            {
                _open.Add(key);
            }
        }

        _closedSections.Clear();
        _closedSections.UnionWith(layout.ClosedSections);
        _pins.Clear();
        _pins.UnionWith(layout.Pinned);
        ApplyPins();
        _restoringLayout = true;
        try
        {
            IsTreeView = !layout.Flat;
        }
        finally
        {
            _restoringLayout = false;
        }

        Rebuild();
    }

    private bool _restoringLayout;

    partial void OnIsTreeViewChanged(bool value)
    {
        if (_restoringLayout)
        {
            return;
        }

        Rebuild();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnSelectedRowChanged(EntityRowViewModel? value)
    {
        if (value is not null)
        {
            SelectedGroup = null;
        }

        OnPropertyChanged(nameof(SelectedItem));
    }

    [RelayCommand]
    private void ToggleGroup(GroupRowViewModel? group)
    {
        if (group is null)
        {
            return;
        }

        if (group.IsSection)
        {
            if (!_closedSections.Add(group.Key))
            {
                _closedSections.Remove(group.Key);
            }
        }
        else if (_openAll)
        {
            if (!_closedWhileOpenAll.Add(group.Key))
            {
                _closedWhileOpenAll.Remove(group.Key);
            }
        }
        else if (!_open.Add(group.Key))
        {
            _open.Remove(group.Key);
        }

        Rebuild();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Opens a group (Right arrow); returns false when it was already open.</summary>
    public bool Open(SidebarRow? row) => SetOpen(row, true);

    /// <summary>Closes a group or an open entity (Left arrow); returns false when it was already closed.</summary>
    public bool Close(SidebarRow? row) => SetOpen(row, false);

    private bool SetOpen(SidebarRow? row, bool open)
    {
        switch (row)
        {
            case GroupRowViewModel group when group.IsExpanded != open:
                ToggleGroup(group);
                return true;
            case EntityRowViewModel entity when entity.IfExpandable is not null && entity.IsExpanded != open:
                ToggleExpand(entity);
                return true;
            default:
                return false;
        }
    }

    [RelayCommand]
    private void ExpandAll() => SetAllOpen(null, true);

    [RelayCommand]
    private void CollapseAll() => SetAllOpen(null, false);

    [RelayCommand]
    private void ExpandBelow(GroupRowViewModel? group) => SetAllOpen(group, true);

    [RelayCommand]
    private void CollapseBelow(GroupRowViewModel? group) => SetAllOpen(group, false);

    /// <summary>Adds a pattern for the group's prefix to the filter's excludes, e.g. "contoso.orders.*".</summary>
    [RelayCommand]
    private void ExcludeGroup(GroupRowViewModel? group)
    {
        if (group is { IsSection: false } && _members.TryGetValue(group, out var members) && members.Count > 0)
        {
            var sample = members[0].Name;
            var separator = sample.Length > group.Prefix.Length ? sample[group.Prefix.Length] : '.';
            UpdateViewFilter(f => f.WithExclude($"{group.Prefix}{separator}*"));
        }
    }

    private void SetAllOpen(GroupRowViewModel? below, bool open)
    {
        foreach (var group in _groups.Values)
        {
            if (group.IsSection || (below is not null && !IsUnder(group, below)))
            {
                continue;
            }

            if (_openAll)
            {
                if (open)
                {
                    _closedWhileOpenAll.Remove(group.Key);
                }
                else
                {
                    _closedWhileOpenAll.Add(group.Key);
                }
            }
            else if (open)
            {
                _open.Add(group.Key);
            }
            else
            {
                _open.Remove(group.Key);
            }
        }

        if (below is null && open)
        {
            _closedSections.Clear();
        }

        Rebuild();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private static bool IsUnder(GroupRowViewModel group, GroupRowViewModel ancestor) =>
        group.IsQueues == ancestor.IsQueues &&
        (ancestor.IsSection || group == ancestor ||
         (group.Prefix.Length > ancestor.Prefix.Length && group.Prefix.StartsWith(ancestor.Prefix, StringComparison.OrdinalIgnoreCase)
          && group.Prefix[ancestor.Prefix.Length] is '.' or '/'));

    /// <summary>Called when a row's counts or problems change: keeps the totals on its groups and endpoint current.</summary>
    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not EntityRowViewModel row || e.PropertyName is not (nameof(EntityRowViewModel.Counts) or nameof(EntityRowViewModel.ProblemText)))
        {
            return;
        }

        if (_groupsOf.TryGetValue(row, out var groups))
        {
            foreach (var group in groups)
            {
                UpdateTotals(group);
            }
        }

        if (_endpointOf.TryGetValue(row, out var endpoint))
        {
            UpdateNestedFaults(endpoint);
        }
    }

    private void UpdateTotals(GroupRowViewModel group)
    {
        long deadLetters = 0;
        var problems = 0;
        foreach (var member in _members[group])
        {
            deadLetters += member.Counts?.DeadLetter ?? 0;
            if (member.HasProblem)
            {
                problems++;
            }
        }

        group.DeadLetters = deadLetters;
        group.ProblemCount = problems;
    }

    private void UpdateNestedFaults(EntityRowViewModel endpoint) =>
        endpoint.NestedFaults = _nested.TryGetValue(endpoint, out var children) ? children.Sum(c => c.Counts?.Active ?? 0) : 0;

    /// <summary>
    /// Builds the tree from the entities <paramref name="include"/> lets through. With <paramref name="openAll"/>
    /// (search, state filters) every group opens, so the matches show where they live.
    /// </summary>
    private List<SidebarRow> BuildTree(IReadOnlyCollection<EntityRowViewModel> visible, Func<EntityRowViewModel, bool> include, bool openAll, bool keepHints)
    {
        if (openAll != _openAll)
        {
            _closedWhileOpenAll.Clear();
        }

        _openAll = openAll;
        _groupsOf.Clear();
        _members.Clear();
        _nested.Clear();
        _endpointOf.Clear();
        var seenGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Topics: those that pass, and those that don't but have subscriptions that do (shown greyed).
        var subs = visible.Where(r => r.IsSubscription && include(r)).ToLookup(r => r.Path.Topic!, StringComparer.Ordinal);
        var topics = new List<EntityRowViewModel>();
        foreach (var topic in visible.Where(r => r.IsTopic))
        {
            var listed = include(topic);
            var hidden = topic.IsUserHidden && !ShowHidden && topic.Path != _linkedTo;
            if (!listed && (hidden || !subs[topic.Name].Any()))
            {
                continue;
            }

            topic.IsContext = !listed;
            topics.Add(topic);
        }

        // Queues: _error/_skipped queues sit under their endpoint queue when it exists; an endpoint the filter
        // leaves out is still shown, greyed, to hold them.
        var queuesByName = visible.Where(r => r.IsQueue).ToDictionary(r => r.Name, StringComparer.Ordinal);
        var topQueues = new List<EntityRowViewModel>();
        var withChildren = new Dictionary<EntityRowViewModel, List<EntityRowViewModel>>();
        foreach (var queue in visible.Where(r => r.IsQueue && include(r)))
        {
            queue.IsContext = false;
            var role = EntityViewFilter.RoleOf(queue.Name);
            var suffix = role switch { QueueRole.Error => "_error".Length, QueueRole.Skipped => "_skipped".Length, _ => 0 };
            if (suffix > 0
                && !queue.IsPinned // Pinned itself, so it's in the pinned section rather than under its endpoint.
                && queuesByName.TryGetValue(queue.Name[..^suffix], out var endpoint)
                && (include(endpoint) || !endpoint.IsUserHidden || ShowHidden))
            {
                if (!withChildren.TryGetValue(endpoint, out var children))
                {
                    withChildren[endpoint] = children = [];
                }

                children.Add(queue);
                _endpointOf[queue] = endpoint;
            }
            else
            {
                topQueues.Add(queue);
            }
        }

        foreach (var (endpoint, children) in withChildren)
        {
            children.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
            _nested[endpoint] = children;
            if (!include(endpoint))
            {
                endpoint.IsContext = true;
                topQueues.Add(endpoint);
            }
        }

        foreach (var queue in visible.Where(r => r.IsQueue))
        {
            queue.HasNestedQueues = _nested.ContainsKey(queue);
            if (!queue.HasNestedQueues)
            {
                queue.NestedFaults = 0;
            }
        }

        var list = new List<SidebarRow>();
        var groupPath = new List<GroupRowViewModel>();

        void AddEntity(EntityRowViewModel row, string label, int depth)
        {
            row.ShowFullPath = false;
            row.TreeLabel = label;
            row.Depth = depth;
            if (!keepHints)
            {
                row.MatchHint = null;
            }

            list.Add(row);
        }

        void Count(EntityRowViewModel row)
        {
            var groups = new List<GroupRowViewModel>(groupPath);
            _groupsOf[row] = groups;
            foreach (var group in groups)
            {
                _members[group].Add(row);
                if (IsCounted(row, group.Key))
                {
                    group.EntityCount++;
                }
            }
        }

        bool IsOpen(GroupRowViewModel group, Func<bool> containsTarget)
        {
            if (_revealTarget is not null && containsTarget())
            {
                // Revealing an entity opens the groups around it, and they stay open.
                _closedWhileOpenAll.Remove(group.Key);
                if (group.IsSection)
                {
                    _closedSections.Remove(group.Key);
                }
                else
                {
                    _open.Add(group.Key);
                }

                return true;
            }

            return group.IsSection ? !_closedSections.Contains(group.Key)
                : openAll ? !_closedWhileOpenAll.Contains(group.Key)
                : _open.Contains(group.Key);
        }

        GroupRowViewModel Group(string key, string label, string prefix, bool isSection, int depth)
        {
            var group = GetGroup(key, label, prefix, isSection, depth);
            seenGroups.Add(key);
            group.EntityCount = 0;
            _members[group] = [];
            return group;
        }

        // Emits a group and everything under it; rows under closed groups still count towards the totals.
        void EmitGroup(PrefixGroup<EntityRowViewModel> node, string keyPrefix, int depth, bool visibleHere, Action<PrefixLeaf<EntityRowViewModel>, int, bool> leaf)
        {
            var group = Group(keyPrefix + node.Prefix, node.Label, node.Prefix, isSection: false, depth);
            var open = IsOpen(group, () => Contains(node, _revealTarget));
            group.IsExpanded = open;
            if (visibleHere)
            {
                list.Add(group);
            }

            groupPath.Add(group);
            foreach (var child in node.Groups)
            {
                EmitGroup(child, keyPrefix, depth + 1, visibleHere && open, leaf);
            }

            foreach (var item in node.Leaves)
            {
                leaf(item, depth + 1, visibleHere && open);
            }

            groupPath.RemoveAt(groupPath.Count - 1);
        }

        void EmitSection(string key, string title, PrefixGroup<EntityRowViewModel> root, string keyPrefix, Action<PrefixLeaf<EntityRowViewModel>, int, bool> leaf)
        {
            if (root.Count == 0)
            {
                return;
            }

            var section = Group(key, title, string.Empty, isSection: true, 0);
            var open = IsOpen(section, () => Contains(root, _revealTarget));
            section.IsExpanded = open;
            list.Add(section);
            groupPath.Add(section);
            foreach (var child in root.Groups)
            {
                EmitGroup(child, keyPrefix, 0, open, leaf);
            }

            foreach (var item in root.Leaves)
            {
                leaf(item, 0, open);
            }

            groupPath.RemoveAt(groupPath.Count - 1);
        }

        void EmitTopic(PrefixLeaf<EntityRowViewModel> leaf, int depth, bool shown)
        {
            var topic = leaf.Item;
            var topicSubs = subs[topic.Name].OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
            if (_revealTarget is { Kind: EntityKind.Subscription } target && target.Topic == topic.Name)
            {
                _expandedTopics.Add(topic.Name);
            }

            topic.IsExpanded = openAll && topicSubs.Count > 0 ? !_closedWhileOpenAll.Contains("topic:" + topic.Name) : _expandedTopics.Contains(topic.Name);
            Count(topic);
            if (shown)
            {
                AddEntity(topic, leaf.Label, depth);
            }

            foreach (var sub in topicSubs)
            {
                sub.IsContext = false;
                Count(sub);
                if (shown && topic.IsExpanded)
                {
                    AddEntity(sub, sub.Name, depth + 1);
                }
            }
        }

        void EmitQueue(PrefixLeaf<EntityRowViewModel> leaf, int depth, bool shown)
        {
            var queue = leaf.Item;
            Count(queue);
            var children = _nested.GetValueOrDefault(queue) ?? [];
            if (children.Count > 0)
            {
                var key = "queue:" + queue.Name;
                if (_revealTarget is { } target && children.Any(c => c.Path == target))
                {
                    _open.Add(key);
                    _closedWhileOpenAll.Remove(key);
                }

                // A greyed endpoint is listed only to hold its _error/_skipped queues, so it starts open.
                queue.IsExpanded = openAll || queue.IsContext ? !_closedWhileOpenAll.Contains(key) : _open.Contains(key);
                UpdateNestedFaults(queue);
            }
            else
            {
                queue.IsExpanded = false;
            }

            if (shown)
            {
                AddEntity(queue, leaf.Label, depth);
            }

            foreach (var child in children)
            {
                Count(child);
                if (shown && queue.IsExpanded)
                {
                    AddEntity(child, child.Name[queue.Name.Length..], depth + 1);
                }
            }
        }

        EmitSection(PinnedSection, "Pinned", PinnedGroup(topics.Concat(topQueues).Where(r => r.IsPinned)), string.Empty, (leaf, depth, shown) =>
        {
            if (leaf.Item.IsTopic)
            {
                EmitTopic(leaf, depth, shown);
            }
            else
            {
                EmitQueue(leaf, depth, shown);
            }
        });
        EmitSection(TopicSection, "Topics", PrefixTree.Build(topics.Where(t => !t.IsPinned), t => t.Name), "t:", EmitTopic);
        EmitSection(QueueSection, "Queues", PrefixTree.Build(topQueues.Where(q => !q.IsPinned), q => q.Name), "q:", EmitQueue);

        foreach (var group in _members.Keys)
        {
            UpdateTotals(group);
        }

        foreach (var stale in _groups.Keys.Where(k => !seenGroups.Contains(k)).ToList())
        {
            _groups.Remove(stale);
        }

        _revealTarget = null;
        return list;
    }

    /// <summary>The row for a group or section, reused between rebuilds so the list keeps it.</summary>
    private GroupRowViewModel GetGroup(string key, string label, string prefix, bool isSection, int depth)
    {
        if (!_groups.TryGetValue(key, out var group) || group.Label != label)
        {
            group = new GroupRowViewModel(key, label, prefix, isSection);
            _groups[key] = group;
        }

        group.Depth = depth;
        return group;
    }

    /// <summary>Whether <paramref name="target"/> is in the group (for a subscription, its topic; for an _error queue, its endpoint).</summary>
    private bool Contains(PrefixGroup<EntityRowViewModel> group, EntityPath? target)
    {
        if (target is not { } path)
        {
            return false;
        }

        return group.Leaves.Any(l => l.Item.Path == path
                || (path.Kind == EntityKind.Subscription && l.Item.IsTopic && l.Item.Name == path.Topic)
                || (_nested.TryGetValue(l.Item, out var children) && children.Any(c => c.Path == path)))
            || group.Groups.Any(g => Contains(g, target));
    }

    /// <summary>Toggles a topic's subscriptions, or a queue's nested _error/_skipped queues.</summary>
    private void ToggleEntity(EntityRowViewModel row)
    {
        if (row.IsTopic)
        {
            if (_openAll)
            {
                Flip(_closedWhileOpenAll, "topic:" + row.Name);
            }
            else if (!_expandedTopics.Add(row.Name))
            {
                _expandedTopics.Remove(row.Name);
            }
        }
        else if (row.HasNestedQueues)
        {
            Flip(_openAll || row.IsContext ? _closedWhileOpenAll : _open, "queue:" + row.Name);
        }
        else
        {
            return;
        }

        Rebuild();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void Flip(HashSet<string> set, string key)
    {
        if (!set.Add(key))
        {
            set.Remove(key);
        }
    }
}
