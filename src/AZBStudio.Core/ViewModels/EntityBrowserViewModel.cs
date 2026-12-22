using System.Collections.ObjectModel;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.Search;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

public enum BrowserFilter
{
    All,
    Topics,
    Queues,
    Forwarding,
    DeadLetters,
    RecentlyRemoved,
}

public sealed record FilterChip(BrowserFilter Filter, string Label);

/// <summary>An active filter shown above the sidebar list; removing it undoes just that part of the filter.</summary>
public sealed record FilterPill(string Key, string Text);

public sealed record RoleModeChoice(RoleMode Mode, string Label);

/// <summary>
/// The sidebar: one virtualized list built from the cached index. By default a tree of Topics and Queues
/// sections grouped by name prefix (see the Tree part); otherwise a flat list of topics (expandable to
/// subscriptions) then queues. With search, the connection's <see cref="EntityViewFilter"/>, chips as shortcuts
/// into it, "Recently removed", and pinned entities on top (see the Pins part).
/// </summary>
public sealed partial class EntityBrowserViewModel : ViewModelBase
{
    private static readonly string[] FilterProperties =
    [
        nameof(ViewFilter), nameof(SelectedChip), nameof(Filter), nameof(IsRecentlyRemoved),
        nameof(ShowTopics), nameof(ShowSubscriptions), nameof(ShowQueues),
        nameof(EndpointsMode), nameof(ErrorsMode), nameof(SkippedMode),
        nameof(ForwardingOnly), nameof(DeadLettersOnly), nameof(ShowHidden),
        nameof(PatternsChanged), nameof(IsFiltered),
    ];

    private readonly Dictionary<EntityPath, EntityRowViewModel> _rows = [];
    private readonly HashSet<string> _expandedTopics = new(StringComparer.Ordinal);
    private readonly EntityIndex _index = new();
    private EntityFilterEvaluator _eval = EntityFilterEvaluator.Default;
    private bool _removedView;
    private bool _searchIgnoresFilter;
    private EntityPath? _linkedTo;

    public static IReadOnlyList<FilterChip> Chips { get; } =
    [
        new(BrowserFilter.All, "All"),
        new(BrowserFilter.Topics, "Topics"),
        new(BrowserFilter.Queues, "Queues"),
        new(BrowserFilter.Forwarding, "Forwarding"),
        new(BrowserFilter.DeadLetters, "Has dead-letters"),
        new(BrowserFilter.RecentlyRemoved, "Recently removed"),
    ];

    public static IReadOnlyList<RoleModeChoice> RoleModes { get; } =
    [
        new(RoleMode.Show, "Show"),
        new(RoleMode.Hide, "Hide"),
        new(RoleMode.Only, "Only"),
    ];

    /// <summary>The entity rows the list shows, in order (<see cref="Items"/> without section and group rows).</summary>
    public ObservableCollection<EntityRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    public partial EntityRowViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>The chip matching the current filter, or null when the filter matches none of them.</summary>
    public FilterChip? SelectedChip
    {
        get => _removedView ? Chips[^1] : Chips.FirstOrDefault(c => c.Filter != BrowserFilter.RecentlyRemoved && Preset(c.Filter, ViewFilter) == ViewFilter);
        set
        {
            if (value is not null)
            {
                Filter = value.Filter;
            }
        }
    }

    /// <summary>
    /// Chips are shortcuts: each sets the filter's types and state (keeping roles, names and hidden entities).
    /// "Recently removed" is a separate view.
    /// </summary>
    public BrowserFilter Filter
    {
        get => SelectedChip?.Filter ?? BrowserFilter.All;
        set
        {
            if (value == BrowserFilter.RecentlyRemoved)
            {
                _removedView = true;
                _linkedTo = null;
                NotifyFilter();
                Rebuild();
            }
            else
            {
                _removedView = false;
                UpdateViewFilter(f => Preset(value, f));
            }
        }
    }

    public bool IsRecentlyRemoved => _removedView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingText))]
    public partial int EntityCount { get; set; }

    [ObservableProperty]
    public partial int RemovedCount { get; set; }

    /// <summary>Live entities the filter lets through.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingText))]
    public partial int ShownCount { get; set; }

    /// <summary>Live entities hidden one by one (or under a hidden topic).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingText))]
    public partial int HiddenCount { get; set; }

    public string ShowingText
    {
        get
        {
            var text = ShownCount == EntityCount ? $"{EntityCount:N0} entities" : $"Showing {ShownCount:N0} of {EntityCount:N0}";
            return HiddenCount == 0 ? text : $"{text} · {HiddenCount:N0} hidden{(ShowHidden ? ", shown dimmed" : string.Empty)}";
        }
    }

    /// <summary>Search matches the filter left out; a link offers to show them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilteredOutMatches), nameof(FilteredOutMatchesText))]
    public partial int FilteredOutMatches { get; set; }

    public bool HasFilteredOutMatches => FilteredOutMatches > 0;

    public string FilteredOutMatchesText => FilteredOutMatches == 1
        ? "1 more match filtered out. Show it"
        : $"{FilteredOutMatches:N0} more matches filtered out. Show them";

    // ---- The filter ----

    public EntityViewFilter ViewFilter => _eval.Filter;

    public EntityFilterEvaluator FilterEvaluator => _eval;

    /// <summary>The filter differs from the default, so the panel's Reset has something to do.</summary>
    public bool IsFiltered => !ViewFilter.IsDefault;

    /// <summary>Raised when the user changes the filter (not when <see cref="SetViewFilter"/> loads one), so it can be saved.</summary>
    public event EventHandler? ViewFilterChanged;

    /// <summary>The active filters as removable pills.</summary>
    public ObservableCollection<FilterPill> Pills { get; } = [];

    public bool HasPills => Pills.Count > 0;

    /// <summary>Entities hidden one by one, for the panel's list.</summary>
    public ObservableCollection<string> HiddenPaths { get; } = [];

    public bool HasHiddenPaths => HiddenPaths.Count > 0;

    public bool ShowTopics
    {
        get => ViewFilter.ShowTopics;
        set => UpdateViewFilter(f => f with { ShowTopics = value });
    }

    public bool ShowSubscriptions
    {
        get => ViewFilter.ShowSubscriptions;
        set => UpdateViewFilter(f => f with { ShowSubscriptions = value });
    }

    public bool ShowQueues
    {
        get => ViewFilter.ShowQueues;
        set => UpdateViewFilter(f => f with { ShowQueues = value });
    }

    public RoleModeChoice EndpointsMode
    {
        get => Choice(ViewFilter.Endpoints);
        set => UpdateViewFilter(f => f with { Endpoints = value?.Mode ?? RoleMode.Show });
    }

    public RoleModeChoice ErrorsMode
    {
        get => Choice(ViewFilter.Errors);
        set => UpdateViewFilter(f => f with { Errors = value?.Mode ?? RoleMode.Show });
    }

    public RoleModeChoice SkippedMode
    {
        get => Choice(ViewFilter.Skipped);
        set => UpdateViewFilter(f => f with { Skipped = value?.Mode ?? RoleMode.Show });
    }

    public bool ForwardingOnly
    {
        get => ViewFilter.ForwardingOnly;
        set => UpdateViewFilter(f => f with { ForwardingOnly = value });
    }

    public bool DeadLettersOnly
    {
        get => ViewFilter.DeadLettersOnly;
        set => UpdateViewFilter(f => f with { DeadLettersOnly = value });
    }

    /// <summary>Shows hidden entities again, dimmed and tagged "hidden".</summary>
    public bool ShowHidden
    {
        get => ViewFilter.ShowHidden;
        set => UpdateViewFilter(f => f with { ShowHidden = value });
    }

    /// <summary>The panel's include box, one pattern per line. Applied with <see cref="ApplyPatternsCommand"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PatternsChanged))]
    public partial string IncludeText { get; set; } = string.Empty;

    /// <summary>The panel's exclude box, one pattern per line.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PatternsChanged))]
    public partial string ExcludeText { get; set; } = string.Empty;

    public bool PatternsChanged =>
        !EntityViewFilter.ParsePatterns(IncludeText).SequenceEqual(ViewFilter.Include, StringComparer.Ordinal) ||
        !EntityViewFilter.ParsePatterns(ExcludeText).SequenceEqual(ViewFilter.Exclude, StringComparer.Ordinal);

    /// <summary>Patterns that match nothing because they aren't valid regular expressions.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPatternProblem))]
    public partial string? PatternProblem { get; set; }

    public bool HasPatternProblem => PatternProblem is not null;

    /// <summary>Whether an entity is listed on live counts: hidden ones and filtered-out ones aren't (dead letters aside, which the dashboard sorts by itself).</summary>
    public bool IsShownForCounts(EntityPath path)
    {
        var row = _rows.GetValueOrDefault(path);
        return (ShowHidden || _eval.HiddenReason(path) is null) && _eval.Passes(path, row?.Settings, hasDeadLetters: null);
    }

    /// <summary>Replaces the filter without raising <see cref="ViewFilterChanged"/>, e.g. when a connection's saved filter loads.</summary>
    public void SetViewFilter(EntityViewFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        _eval = new EntityFilterEvaluator(filter);
        _linkedTo = null;
        IncludeText = string.Join(Environment.NewLine, filter.Include);
        ExcludeText = string.Join(Environment.NewLine, filter.Exclude);
        PatternProblem = _eval.InvalidPatterns.Count == 0
            ? null
            : $"Not valid, so matching nothing: {string.Join(", ", _eval.InvalidPatterns)}";
        HiddenPaths.Clear();
        foreach (var path in filter.Hidden.Order(StringComparer.OrdinalIgnoreCase))
        {
            HiddenPaths.Add(path);
        }

        OnPropertyChanged(nameof(HasHiddenPaths));
        ApplyHidden();
        RefreshPills();
        NotifyFilter();
        Rebuild();
    }

    /// <summary>Changes the filter, rebuilds the list and raises <see cref="ViewFilterChanged"/>.</summary>
    public void UpdateViewFilter(Func<EntityViewFilter, EntityViewFilter> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        var next = change(ViewFilter);
        if (next == ViewFilter)
        {
            NotifyFilter();
            return;
        }

        SetViewFilter(next);
        ViewFilterChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void ApplyPatterns() => UpdateViewFilter(f => f with
    {
        Include = EntityViewFilter.ParsePatterns(IncludeText),
        Exclude = EntityViewFilter.ParsePatterns(ExcludeText),
    });

    [RelayCommand]
    private void ResetFilter()
    {
        _removedView = false;
        UpdateViewFilter(_ => EntityViewFilter.Default);
    }

    [RelayCommand]
    private void UnhidePath(string? path)
    {
        if (path is not null)
        {
            UpdateViewFilter(f => f with { Hidden = [.. f.Hidden.Where(p => p != path)] });
        }
    }

    [RelayCommand]
    private void RemovePill(FilterPill? pill)
    {
        if (pill is null)
        {
            return;
        }

        UpdateViewFilter(f => pill.Key switch
        {
            "type" => f with { ShowTopics = true, ShowSubscriptions = true, ShowQueues = true },
            "role:endpoint" => f with { Endpoints = RoleMode.Show },
            "role:error" => f with { Errors = RoleMode.Show },
            "role:skipped" => f with { Skipped = RoleMode.Show },
            "forwarding" => f with { ForwardingOnly = false },
            "deadletters" => f with { DeadLettersOnly = false },
            "include" => f with { Include = [] },
            "exclude" => f with { Exclude = [] },
            "showhidden" => f with { ShowHidden = false },
            _ => f,
        });
    }

    /// <summary>Lists the search matches the filter left out, until the search changes.</summary>
    [RelayCommand]
    private void ShowFilteredMatches()
    {
        _searchIgnoresFilter = true;
        Rebuild();
    }

    // ---- Rows ----

    /// <summary>Raised after rows are rebuilt, so the counts loader can drop rows that went away.</summary>
    public event EventHandler? RowsRebuilt;

    /// <summary>Raised after <see cref="Load"/> replaces the entity data.</summary>
    public event EventHandler? EntitiesLoaded;

    public IEnumerable<EntityRowViewModel> AllRows => _rows.Values;

    public EntityRowViewModel? Find(EntityPath path) => _rows.GetValueOrDefault(path);

    /// <summary>Topic names that were expanded, so they can be restored next session.</summary>
    public IReadOnlyCollection<string> ExpandedTopics => _expandedTopics;

    partial void OnSearchTextChanged(string value)
    {
        _searchIgnoresFilter = false;
        _closedWhileOpenAll.Clear();
        Rebuild();
    }

    [RelayCommand]
    private void SetFilter(FilterChip? chip)
    {
        if (chip is not null)
        {
            Filter = chip.Filter;
        }
    }

    [RelayCommand]
    private void ToggleExpand(EntityRowViewModel? row)
    {
        if (row is not null)
        {
            ToggleEntity(row);
        }
    }

    /// <summary>
    /// Replaces the data with a fresh cache snapshot in one update, keeping selection and expansion.
    /// Rows in <paramref name="diff"/>.Added are flagged "new", except on the first load into an empty
    /// browser, where everything would be new and the flag says nothing. The "new" flags change only when a
    /// diff is passed, and then only for rows the diff covers: <paramref name="diffScope"/> for a diff of part
    /// of the namespace (one entity's refresh), every row when it is null (a full sync). A load without a diff
    /// (after an edit, say) keeps them as they are.
    /// </summary>
    public void Load(IReadOnlyList<CachedEntity> entities, EntityCacheDiff? diff = null, Func<EntityPath, bool>? diffScope = null)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var added = diff is null || _rows.Count == 0 ? [] : diff.Added.ToHashSet();
        var keep = new HashSet<EntityPath>();

        foreach (var entity in entities)
        {
            keep.Add(entity.Path);
            if (_rows.TryGetValue(entity.Path, out var row))
            {
                if (!Equals(row.Entity, entity))
                {
                    row.Entity = entity;
                }
            }
            else
            {
                row = new EntityRowViewModel(entity);
                row.PropertyChanged += OnRowChanged;
                _rows[entity.Path] = row;
            }

            if (diff is not null && (diffScope is null || diffScope(entity.Path)))
            {
                row.IsNew = added.Contains(entity.Path);
            }
        }

        foreach (var gone in _rows.Keys.Where(p => !keep.Contains(p)).ToList())
        {
            _rows[gone].PropertyChanged -= OnRowChanged;
            _rows.Remove(gone);
        }

        var subsByTopic = _rows.Values
            .Where(r => r.IsSubscription && !r.Entity.Hidden && !r.IsRemoved)
            .GroupBy(r => r.Path.Topic!)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var topic in _rows.Values.Where(r => r.IsTopic))
        {
            topic.SubscriptionCount = subsByTopic.GetValueOrDefault(topic.Name);
        }

        _index.Replace(_rows.Values
            .Where(r => !r.Entity.Hidden)
            .Select(r => (r.Path, EntityIndex.KeywordsFor(r.Settings))));

        EntityCount = _rows.Values.Count(r => !r.IsRemoved);
        RemovedCount = _rows.Values.Count(r => r.IsRemoved);
        ApplyHidden();
        ApplyPins();
        Rebuild();
        EntitiesLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Selects an entity from elsewhere (a routing link): expands its topic and, if the filter leaves it out, lists it
    /// anyway tagged "filtered out" without changing the filter. Returns false when the entity isn't known.
    /// </summary>
    public bool Reveal(EntityPath path)
    {
        if (!_rows.TryGetValue(path, out var row))
        {
            return false;
        }

        if (path.Kind == EntityKind.Subscription)
        {
            _expandedTopics.Add(path.Topic!);
        }

        if (row.IsRemoved != _removedView)
        {
            _removedView = row.IsRemoved;
            NotifyFilter();
        }

        _linkedTo = path;
        _revealTarget = path;
        Rebuild();
        if (!Rows.Contains(row))
        {
            _revealTarget = path;
            SearchText = string.Empty;
        }

        SelectedRow = row;
        return true;
    }

    /// <summary>Restores expansion state (e.g. topics expanded last session).</summary>
    public void SetExpanded(IEnumerable<string> topics)
    {
        _expandedTopics.Clear();
        _expandedTopics.UnionWith(topics);
        Rebuild();
    }

    /// <summary>Removed rows currently shown greyed out; the next sync hides them.</summary>
    public IReadOnlyList<EntityPath> ShownRemovedPaths() =>
        Rows.Where(r => r.IsRemoved && !r.Entity.Hidden && !_removedView).Select(r => r.Path).ToList();

    /// <summary>The list is being updated, so what it says about its selection is ignored until it's done.</summary>
    private bool _syncing;

    /// <summary>The selected row moved and is being selected again, which shouldn't scroll the list to it.</summary>
    [ObservableProperty]
    public partial bool IsRestoringSelection { get; private set; }

    private void Rebuild()
    {
        var selected = SelectedRow?.Path;
        var next = BuildRows();
        var entities = next.OfType<EntityRowViewModel>().ToList();

        var selectionMoves = false;
        void OnItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
            selectionMoves |= e.OldItems is { } old && (old.Contains(SelectedRow) || old.Contains(SelectedGroup));

        _syncing = true;
        Items.CollectionChanged += OnItemsChanged;
        try
        {
            Sync(Items, next);
            if (selectionMoves)
            {
                // The list has dropped its selection. Say so, or its binding sees no change when it's put back below.
                OnPropertyChanged(nameof(SelectedItem));
            }
        }
        finally
        {
            Items.CollectionChanged -= OnItemsChanged;
            _syncing = false;
        }

        Sync(Rows, entities);

        ShownCount = _rows.Values.Count(r => !r.IsRemoved && Passes(r));
        SelectedRow = selected is { } p && _rows.TryGetValue(p, out var keep) && entities.Contains(keep) ? keep : null;
        if (SelectedGroup is { } group && !Items.Contains(group))
        {
            SelectedGroup = null;
        }

        if (selectionMoves)
        {
            IsRestoringSelection = true;
            OnPropertyChanged(nameof(SelectedItem));
            IsRestoringSelection = false;
        }

        RowsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Makes <paramref name="target"/> equal to <paramref name="next"/> by replacing only the part between what they
    /// share at the start and the end. Opening or closing a group then inserts or removes just its rows, so the list
    /// keeps its scroll position and the rows on screen, rather than being cleared and refilled (which left it blank
    /// until scrolled).
    /// </summary>
    internal static void Sync<T>(ObservableCollection<T> target, IReadOnlyList<T> next)
        where T : class
    {
        var start = 0;
        while (start < target.Count && start < next.Count && ReferenceEquals(target[start], next[start]))
        {
            start++;
        }

        var oldEnd = target.Count;
        var newEnd = next.Count;
        while (oldEnd > start && newEnd > start && ReferenceEquals(target[oldEnd - 1], next[newEnd - 1]))
        {
            oldEnd--;
            newEnd--;
        }

        for (var i = oldEnd - 1; i >= start; i--)
        {
            target.RemoveAt(i);
        }

        for (var i = start; i < newEnd; i++)
        {
            target.Insert(i, next[i]);
        }
    }

    /// <summary>Passes the filter, counting hidden entities as out unless "Show hidden" is on.</summary>
    private bool Passes(EntityRowViewModel row) =>
        (ShowHidden || !row.IsUserHidden) && _eval.Passes(row.Path, row.Settings, row.HasDeadLetters);

    private bool Listed(EntityRowViewModel row)
    {
        var passes = Passes(row);
        row.FilterNote = !passes && row.Path == _linkedTo ? "filtered out" : null;
        return passes || row.Path == _linkedTo;
    }

    private List<SidebarRow> BuildRows()
    {
        var filteredOut = 0;
        try
        {
            if (_removedView)
            {
                _openAll = false;
                return Flat(_rows.Values
                    .Where(r => r.IsRemoved && MatchesSearch(r))
                    .OrderByDescending(r => r.RemovedAt));
            }

            if (!string.IsNullOrWhiteSpace(SearchText))
            {
                // Loose matches (the letters in order) are listed only when nothing contains the text: names that
                // share a long prefix such as "company.messages." hold most letters, so they'd match almost anything.
                var hits = _index.SearchHits(SearchText);
                if (hits.Any(h => !h.Fuzzy))
                {
                    hits = [.. hits.Where(h => !h.Fuzzy)];
                }

                var result = new List<EntityRowViewModel>();
                var hints = new Dictionary<EntityRowViewModel, string?>();
                foreach (var hit in hits)
                {
                    if (!_rows.TryGetValue(hit.Path, out var row))
                    {
                        continue;
                    }

                    if (Listed(row) || _searchIgnoresFilter)
                    {
                        hints[row] = hit.Hint;
                        result.Add(row);
                    }
                    else
                    {
                        filteredOut++;
                    }
                }

                if (IsTreeView)
                {
                    var found = result.ToHashSet();
                    var tree = BuildTree(_rows.Values.Where(r => !r.Entity.Hidden).ToList(), found.Contains, openAll: true, keepHints: true);
                    foreach (var row in tree.OfType<EntityRowViewModel>())
                    {
                        row.MatchHint = hints.GetValueOrDefault(row);
                    }

                    return tree;
                }

                _openAll = false;
                foreach (var row in result)
                {
                    row.MatchHint = hints[row];
                }

                return WithPinnedFirst(Flat(result, keepHints: true));
            }

            var visible = _rows.Values.Where(r => !r.Entity.Hidden).ToList();

            if (IsTreeView)
            {
                return BuildTree(visible, Listed, openAll: ViewFilter.HasStateFilter, keepHints: false);
            }

            _openAll = false;
            if (ViewFilter.HasStateFilter)
            {
                return WithPinnedFirst(Flat(visible.Where(Listed).OrderBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase)));
            }

            // Tree: topics (with expanded subscriptions), then queues. A topic that is filtered out but has
            // subscriptions that aren't is still listed, greyed, so they have somewhere to sit.
            var list = new List<SidebarRow>();
            var subs = visible.Where(r => r.IsSubscription && Listed(r)).ToLookup(r => r.Path.Topic!, StringComparer.Ordinal);
            foreach (var topic in visible.Where(r => r.IsTopic).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                var listed = Listed(topic);
                var hidden = topic.IsUserHidden && !ShowHidden && topic.Path != _linkedTo;
                if (!listed && (hidden || !subs[topic.Name].Any()))
                {
                    continue;
                }

                topic.IsContext = !listed;
                topic.IsExpanded = _expandedTopics.Contains(topic.Name);
                topic.ShowFullPath = false;
                topic.TreeLabel = null;
                topic.Depth = 0;
                topic.MatchHint = null;
                list.Add(topic);
                if (topic.IsExpanded)
                {
                    foreach (var sub in subs[topic.Name].OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        sub.IsContext = false;
                        sub.ShowFullPath = false;
                        sub.TreeLabel = null;
                        sub.Depth = 1;
                        sub.MatchHint = null;
                        list.Add(sub);
                    }
                }
            }

            foreach (var queue in visible.Where(r => r.IsQueue && Listed(r)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                queue.IsContext = false;
                queue.ShowFullPath = false;
                queue.TreeLabel = null;
                queue.Depth = 0;
                queue.HasNestedQueues = false;
                queue.MatchHint = null;
                list.Add(queue);
            }

            return WithPinnedFirst(list);
        }
        finally
        {
            FilteredOutMatches = filteredOut;
        }
    }

    private void ApplyHidden()
    {
        var hidden = 0;
        foreach (var row in _rows.Values)
        {
            row.HiddenReason = _eval.HiddenReason(row.Path);
            if (row.IsUserHidden && !row.IsRemoved)
            {
                hidden++;
            }
        }

        HiddenCount = hidden;
    }

    private void RefreshPills()
    {
        var f = ViewFilter;
        Pills.Clear();
        if (!(f.ShowTopics && f.ShowSubscriptions && f.ShowQueues))
        {
            var types = new[] { (f.ShowTopics, "topics"), (f.ShowSubscriptions, "subscriptions"), (f.ShowQueues, "queues") }
                .Where(t => t.Item1).Select(t => t.Item2).ToList();
            Pills.Add(new FilterPill("type", types.Count == 0 ? "No types" : "Only " + string.Join(", ", types)));
        }

        foreach (var (role, key, label) in new[] { (QueueRole.Endpoint, "role:endpoint", "Endpoint queues"), (QueueRole.Error, "role:error", "Error queues"), (QueueRole.Skipped, "role:skipped", "Skipped queues") })
        {
            switch (f.ModeOf(role))
            {
                case RoleMode.Hide:
                    Pills.Add(new FilterPill(key, $"{label}: hidden"));
                    break;
                case RoleMode.Only:
                    Pills.Add(new FilterPill(key, $"{label} only"));
                    break;
            }
        }

        if (f.ForwardingOnly)
        {
            Pills.Add(new FilterPill("forwarding", "Forwarding"));
        }

        if (f.DeadLettersOnly)
        {
            Pills.Add(new FilterPill("deadletters", "Has dead-letters"));
        }

        if (f.Include.Count > 0)
        {
            Pills.Add(new FilterPill("include", "Name: " + string.Join(", ", f.Include)));
        }

        if (f.Exclude.Count > 0)
        {
            Pills.Add(new FilterPill("exclude", "Name: −" + string.Join(", −", f.Exclude)));
        }

        if (f.ShowHidden)
        {
            Pills.Add(new FilterPill("showhidden", "Showing hidden"));
        }

        OnPropertyChanged(nameof(HasPills));
    }

    private void NotifyFilter()
    {
        foreach (var name in FilterProperties)
        {
            OnPropertyChanged(name);
        }

        OnPropertyChanged(nameof(ShowingText));
    }

    private static RoleModeChoice Choice(RoleMode mode) => RoleModes.First(c => c.Mode == mode);

    /// <summary>What a chip sets: the filter's types and state, keeping roles, names and hidden entities.</summary>
    private static EntityViewFilter Preset(BrowserFilter chip, EntityViewFilter f)
    {
        var types = chip switch
        {
            BrowserFilter.Topics => f with { ShowTopics = true, ShowSubscriptions = true, ShowQueues = false },
            BrowserFilter.Queues => f with { ShowTopics = false, ShowSubscriptions = false, ShowQueues = true },
            _ => f with { ShowTopics = true, ShowSubscriptions = true, ShowQueues = true },
        };
        return types with
        {
            ForwardingOnly = chip == BrowserFilter.Forwarding,
            DeadLettersOnly = chip == BrowserFilter.DeadLetters,
        };
    }

    private bool MatchesSearch(EntityRowViewModel row) =>
        string.IsNullOrWhiteSpace(SearchText) || row.FullPath.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);

    private static List<SidebarRow> Flat(IEnumerable<EntityRowViewModel> rows, bool keepHints = false)
    {
        var list = rows.ToList<SidebarRow>();
        foreach (var row in list.Cast<EntityRowViewModel>())
        {
            row.ShowFullPath = true;
            row.TreeLabel = null;
            row.Depth = 0;
            row.HasNestedQueues = false;
            row.IsContext = false;
            if (!keepHints)
            {
                row.MatchHint = null;
            }
        }

        return list;
    }
}
