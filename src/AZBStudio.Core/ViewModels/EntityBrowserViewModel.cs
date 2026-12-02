using System.Collections.ObjectModel;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Search;
using AZBStudio.Core.Services;
using AZBStudio.Core.Visibility;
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

/// <summary>
/// The sidebar: a flat, virtualized list of topics (expandable to subscriptions) then queues,
/// built from the cached index, with search, filter chips and "Recently removed".
/// </summary>
public sealed partial class EntityBrowserViewModel : ViewModelBase
{
    private readonly Dictionary<EntityPath, EntityRowViewModel> _rows = [];
    private readonly HashSet<string> _expandedTopics = new(StringComparer.Ordinal);
    private readonly EntityIndex _index = new();
    private HiddenEntityFilter _hide = HiddenEntityFilter.None;

    public static IReadOnlyList<FilterChip> Chips { get; } =
    [
        new(BrowserFilter.All, "All"),
        new(BrowserFilter.Topics, "Topics"),
        new(BrowserFilter.Queues, "Queues"),
        new(BrowserFilter.Forwarding, "Forwarding"),
        new(BrowserFilter.DeadLetters, "Has dead-letters"),
        new(BrowserFilter.RecentlyRemoved, "Recently removed"),
    ];

    /// <summary>The rows the list shows, in order.</summary>
    public ObservableCollection<EntityRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    public partial EntityRowViewModel? SelectedRow { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecentlyRemoved), nameof(SelectedChip))]
    public partial BrowserFilter Filter { get; set; } = BrowserFilter.All;

    /// <summary>The chip bound to the chip strip; setting it changes <see cref="Filter"/>.</summary>
    public FilterChip SelectedChip
    {
        get => Chips.First(c => c.Filter == Filter);
        set => Filter = value?.Filter ?? BrowserFilter.All;
    }

    public bool IsRecentlyRemoved => Filter == BrowserFilter.RecentlyRemoved;

    [ObservableProperty]
    public partial int EntityCount { get; set; }

    [ObservableProperty]
    public partial int RemovedCount { get; set; }

    /// <summary>Entities the hide rules hide (live ones only).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HiddenSummary), nameof(HasHidden))]
    public partial int HiddenCount { get; set; }

    public bool HasHidden => HiddenCount > 0;

    /// <summary>Shows hidden entities again, dimmed and tagged "hidden", everywhere they'd normally appear.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HiddenSummary))]
    public partial bool ShowHidden { get; set; }

    public string HiddenSummary => HiddenCount switch
    {
        0 => "Nothing hidden",
        _ when ShowHidden => $"{HiddenCount:N0} hidden, shown dimmed",
        var n => $"{n:N0} hidden",
    };

    /// <summary>The hide rules in force, and the patterns among them that didn't compile.</summary>
    public HiddenEntityFilter Hide => _hide;

    /// <summary>Whether an entity appears in lists right now: not hidden, or hidden but "Show hidden" is on.</summary>
    public bool IsShown(EntityPath path) => ShowHidden || !_hide.IsHidden(path);

    /// <summary>Replaces the hide rules and rebuilds the list.</summary>
    public void SetHideRules(HiddenEntityRules rules)
    {
        _hide = new HiddenEntityFilter(rules);
        ApplyHideRules();
        Rebuild();
    }

    partial void OnShowHiddenChanged(bool value) => Rebuild();

    /// <summary>Raised after rows are rebuilt, so the counts loader can drop rows that went away.</summary>
    public event EventHandler? RowsRebuilt;

    /// <summary>Raised after <see cref="Load"/> replaces the entity data.</summary>
    public event EventHandler? EntitiesLoaded;

    public IEnumerable<EntityRowViewModel> AllRows => _rows.Values;

    public EntityRowViewModel? Find(EntityPath path) => _rows.GetValueOrDefault(path);

    /// <summary>Topic names that were expanded, so they can be restored next session.</summary>
    public IReadOnlyCollection<string> ExpandedTopics => _expandedTopics;

    partial void OnSearchTextChanged(string value) => Rebuild();

    partial void OnFilterChanged(BrowserFilter value) => Rebuild();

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
        if (row is not { IsTopic: true })
        {
            return;
        }

        if (!_expandedTopics.Add(row.Name))
        {
            _expandedTopics.Remove(row.Name);
        }

        Rebuild();
    }

    /// <summary>
    /// Replaces the data with a fresh cache snapshot in one update, keeping selection and expansion.
    /// Rows in <paramref name="diff"/>.Added are flagged "new", except on the first load into an empty
    /// browser, where everything would be new and the flag says nothing.
    /// </summary>
    public void Load(IReadOnlyList<CachedEntity> entities, EntityCacheDiff? diff = null)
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
                _rows[entity.Path] = row;
            }

            row.IsNew = added.Contains(entity.Path);
        }

        foreach (var gone in _rows.Keys.Where(p => !keep.Contains(p)).ToList())
        {
            _rows.Remove(gone);
        }

        ApplyHideRules();

        _index.Replace(_rows.Values
            .Where(r => !r.Entity.Hidden)
            .Select(r => (r.Path, EntityIndex.KeywordsFor(r.Settings))));

        EntityCount = _rows.Values.Count(r => !r.IsRemoved);
        RemovedCount = _rows.Values.Count(r => r.IsRemoved);
        Rebuild();
        EntitiesLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Selects an entity from elsewhere (a routing link): expands its topic and, if search or a chip
    /// hides it, clears them. Returns false when the entity isn't known.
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

        if (row.IsUserHidden && !ShowHidden)
        {
            // Following a link to a hidden entity shows hidden entities rather than going nowhere.
            ShowHidden = true;
        }

        Rebuild();
        if (!Rows.Contains(row))
        {
            SearchText = string.Empty;
            Filter = row.IsRemoved ? BrowserFilter.RecentlyRemoved : BrowserFilter.All;
            Rebuild();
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
        Rows.Where(r => r.IsRemoved && !r.Entity.Hidden && Filter != BrowserFilter.RecentlyRemoved).Select(r => r.Path).ToList();

    private void Rebuild()
    {
        var selected = SelectedRow?.Path;
        var next = BuildRows();

        Rows.Clear();
        foreach (var row in next)
        {
            Rows.Add(row);
        }

        SelectedRow = selected is { } p && _rows.TryGetValue(p, out var keep) && next.Contains(keep) ? keep : null;
        RowsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    private List<EntityRowViewModel> BuildRows()
    {
        var shown = ShowHidden ? _rows.Values : _rows.Values.Where(r => !r.IsUserHidden);
        var visible = shown.Where(r => !r.Entity.Hidden);

        if (Filter == BrowserFilter.RecentlyRemoved)
        {
            return Flat(shown
                .Where(r => r.IsRemoved && MatchesSearch(r))
                .OrderByDescending(r => r.RemovedAt));
        }

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var hits = _index.SearchHits(SearchText);
            var result = new List<EntityRowViewModel>();
            foreach (var hit in hits)
            {
                if (_rows.TryGetValue(hit.Path, out var row) && PassesChip(row) && (ShowHidden || !row.IsUserHidden))
                {
                    row.MatchHint = hit.Hint;
                    result.Add(row);
                }
            }

            return Flat(result, keepHints: true);
        }

        if (Filter is BrowserFilter.Forwarding or BrowserFilter.DeadLetters)
        {
            return Flat(visible.Where(PassesChip).OrderBy(r => r.FullPath, StringComparer.OrdinalIgnoreCase));
        }

        // Tree: topics (with expanded subscriptions), then queues.
        var list = new List<EntityRowViewModel>();
        if (Filter != BrowserFilter.Queues)
        {
            var subs = visible.Where(r => r.IsSubscription).ToLookup(r => r.Path.Topic!, StringComparer.Ordinal);
            foreach (var topic in visible.Where(r => r.IsTopic).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                topic.IsExpanded = _expandedTopics.Contains(topic.Name);
                topic.ShowFullPath = false;
                topic.MatchHint = null;
                list.Add(topic);
                if (topic.IsExpanded)
                {
                    foreach (var sub in subs[topic.Name].OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        sub.ShowFullPath = false;
                        sub.MatchHint = null;
                        list.Add(sub);
                    }
                }
            }
        }

        if (Filter != BrowserFilter.Topics)
        {
            foreach (var queue in visible.Where(r => r.IsQueue).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
            {
                queue.ShowFullPath = false;
                queue.MatchHint = null;
                list.Add(queue);
            }
        }

        return list;
    }

    private void ApplyHideRules()
    {
        var hidden = 0;
        foreach (var row in _rows.Values)
        {
            row.HiddenReason = _hide.Reason(row.Path);
            if (row.IsUserHidden && !row.IsRemoved)
            {
                hidden++;
            }
        }

        HiddenCount = hidden;

        // A topic's "n subs" counts the subscriptions the list would show under it.
        var subsByTopic = _rows.Values
            .Where(r => r.IsSubscription && !r.Entity.Hidden && !r.IsRemoved && !r.IsUserHidden)
            .GroupBy(r => r.Path.Topic!)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        foreach (var topic in _rows.Values.Where(r => r.IsTopic))
        {
            topic.SubscriptionCount = subsByTopic.GetValueOrDefault(topic.Name);
        }
    }

    private bool PassesChip(EntityRowViewModel row) => Filter switch
    {
        BrowserFilter.Topics => row.IsTopic || row.IsSubscription,
        BrowserFilter.Queues => row.IsQueue,
        BrowserFilter.Forwarding => row.Settings is ReceivableSettings { ForwardTo: not null } or ReceivableSettings { ForwardDeadLetteredMessagesTo: not null },
        BrowserFilter.DeadLetters => row.HasDeadLetters,
        _ => true,
    };

    private bool MatchesSearch(EntityRowViewModel row) =>
        string.IsNullOrWhiteSpace(SearchText) || row.FullPath.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);

    private static List<EntityRowViewModel> Flat(IEnumerable<EntityRowViewModel> rows, bool keepHints = false)
    {
        var list = rows.ToList();
        foreach (var row in list)
        {
            row.ShowFullPath = true;
            if (!keepHints)
            {
                row.MatchHint = null;
            }
        }

        return list;
    }
}
