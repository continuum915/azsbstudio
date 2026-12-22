using System.Globalization;
using AZBStudio.Core.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// One row of the flattened, virtualized entity list. Counts are filled in lazily for rows on screen.
/// </summary>
public sealed partial class EntityRowViewModel : SidebarRow
{
    public EntityRowViewModel(CachedEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        Entity = entity;
    }

    public EntityRowViewModel(EntityPath path)
        : this(new CachedEntity(new EntityDescriptor(path, "{}"), DateTimeOffset.MinValue, DateTimeOffset.MinValue, null))
    {
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Settings), nameof(IsAddedByName), nameof(FilterTag), nameof(HasFilterTag), nameof(ForwardTarget), nameof(HasForward),
        nameof(IsRemoved), nameof(CanPin), nameof(HoldsMessages), nameof(RemovedAt), nameof(RemovedText), nameof(SubscriptionCountText), nameof(Tags), nameof(IfTagged), nameof(IfRemoved))]
    public partial CachedEntity Entity { get; set; }

    public EntityPath Path => Entity.Path;

    public EntitySettings? Settings => Entity.Descriptor.Settings;

    /// <summary>The user added it by name because the key can't list it, so its settings aren't known.</summary>
    public bool IsAddedByName => Settings?.AddedByName == true;

    public string Name => Path.Name;

    public string FullPath => Path.ToString();

    /// <summary>Full path in flat lists (search, chips), just the name when indented under a topic.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(Indent))]
    public partial bool ShowFullPath { get; set; }

    public string DisplayName => ShowFullPath ? FullPath : TreeLabel ?? Name;

    /// <summary>What the row shows in the tree under a name-prefix group: the rest of its name after the group's prefix.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName))]
    public partial string? TreeLabel { get; set; }

    /// <summary>Kept in the section at the top of the sidebar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanPin))]
    public partial bool IsPinned { get; set; }

    /// <summary>A queue or topic that exists and isn't pinned yet. A subscription comes with its topic.</summary>
    public bool CanPin => (IsQueue || IsTopic) && !IsRemoved && !IsPinned;

    public EntityKind Kind => Path.Kind;

    public string KindName => Kind switch
    {
        EntityKind.Queue => "Queue",
        EntityKind.Topic => "Topic",
        EntityKind.Subscription => "Subscription",
        _ => "Rule",
    };

    public string KindLetter => Kind switch
    {
        EntityKind.Queue => "Q",
        EntityKind.Topic => "T",
        EntityKind.Subscription => "S",
        _ => "R",
    };

    public bool IsQueue => Kind == EntityKind.Queue;

    public bool IsTopic => Kind == EntityKind.Topic;

    public bool IsSubscription => Kind == EntityKind.Subscription;

    public bool IsRule => Kind == EntityKind.Rule;

    /// <summary>Left indent in the tree; none in flat lists.</summary>
    public override double Indent => ShowFullPath ? 0 : base.Indent;

    /// <summary>True while this one entity is being re-read (right-click Refresh or Shift+F5).</summary>
    [ObservableProperty]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChevronGlyph), nameof(NestedFaultText), nameof(HasNestedFaults))]
    public partial bool IsExpanded { get; set; }

    /// <summary>A queue with its MassTransit _error / _skipped queues nested under it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IfExpandable), nameof(ExpandTip))]
    public partial bool HasNestedQueues { get; set; }

    /// <summary>Messages waiting in the nested _error and _skipped queues, from the counts loaded so far.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NestedFaultText), nameof(HasNestedFaults))]
    public partial long NestedFaults { get; set; }

    /// <summary>Shown on a closed endpoint row, so failed messages under it are seen without opening it.</summary>
    public bool HasNestedFaults => NestedFaults > 0 && !IsExpanded;

    public string NestedFaultText => HasNestedFaults ? $"{Format(NestedFaults)} failed" : string.Empty;

    public string ExpandTip => IsTopic ? "Show subscriptions" : "Show its _error and _skipped queues";

    /// <summary>This row when it can open (a topic, or a queue with nested queues), otherwise null. Like <see cref="IfTopic"/>.</summary>
    public EntityRowViewModel? IfExpandable => IsTopic || HasNestedQueues ? this : null;

    public string ChevronGlyph => IsExpanded ? "▾" : "▸";

    /// <summary>
    /// This row when it is a topic, otherwise null. The sidebar builds the expand button only for rows
    /// where this is set, so other rows stay cheap to create while scrolling.
    /// </summary>
    public EntityRowViewModel? IfTopic => IsTopic ? this : null;

    /// <summary>This row when it has been removed, otherwise null. Used like <see cref="IfTopic"/> for the Recreate row.</summary>
    public EntityRowViewModel? IfRemoved => IsRemoved ? this : null;

    /// <summary>Number of subscriptions, shown on topics.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubscriptionCountText))]
    public partial int SubscriptionCount { get; set; }

    public string SubscriptionCountText => IsTopic ? $"{SubscriptionCount} subs" : string.Empty;

    /// <summary>Filter summary on subscriptions: SQL, Correlation, All, None, or "3 rules".</summary>
    public string? FilterTag => Settings is SubscriptionSettings s
        ? s.Rules.Count switch
        {
            0 => "No rules",
            1 => s.Rules[0].Filter.Kind switch
            {
                FilterKind.Sql => "SQL",
                FilterKind.Correlation => "Correlation",
                FilterKind.True => "All",
                _ => "None",
            },
            var n => $"{n} rules",
        }
        : null;

    public bool HasFilterTag => FilterTag is not null;

    public string? ForwardTarget => (Settings as ReceivableSettings)?.ForwardTo;

    public bool HasForward => ForwardTarget is not null;

    public string ForwardTag => $"→ {ForwardTarget}";

    public bool IsRemoved => Entity.IsRemoved;

    public DateTimeOffset? RemovedAt => Entity.RemovedAt;

    public string RemovedText => RemovedAt is { } at ? $"removed {Ago(at)}" : string.Empty;

    /// <summary>Briefly highlighted after a sync adds it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags), nameof(IfTagged))]
    public partial bool IsNew { get; set; }

    /// <summary>Why the user hid this row from the right-click menu ("Hidden", or its topic is), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUserHidden), nameof(Tags), nameof(IfTagged))]
    public partial string? HiddenReason { get; set; }

    /// <summary>Hidden by the user (not to be confused with removed rows the cache has hidden).</summary>
    public bool IsUserHidden => HiddenReason is not null;

    /// <summary>"filtered out" when the row is listed only because a link led to it, otherwise null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tags), nameof(IfTagged))]
    public partial string? FilterNote { get; set; }

    /// <summary>A topic the filter leaves out, listed greyed only because some of its subscriptions pass.</summary>
    [ObservableProperty]
    public partial bool IsContext { get; set; }

    /// <summary>This row when it has any <see cref="Tags"/>, otherwise null. Used like <see cref="IfTopic"/>.</summary>
    public EntityRowViewModel? IfTagged => HasFilterTag || HasForward || IsNew || IsRemoved || IsUserHidden || FilterNote is not null ? this : null;

    /// <summary>
    /// The small tags shown after the name (filter, forward, new, deleted). Most rows have none, so the
    /// sidebar only builds tag controls for rows that need them, which keeps scrolling long lists fast.
    /// </summary>
    public IReadOnlyList<EntityRowTag> Tags
    {
        get
        {
            if (IfTagged is null)
            {
                return [];
            }

            var tags = new List<EntityRowTag>(2);
            if (FilterTag is { } filter)
            {
                tags.Add(new FilterRowTag(filter));
            }

            if (HasForward)
            {
                tags.Add(new ForwardRowTag(ForwardTag));
            }

            if (IsNew)
            {
                tags.Add(new NewRowTag());
            }

            if (IsRemoved)
            {
                tags.Add(new RemovedRowTag());
            }

            if (HiddenReason is { } reason)
            {
                tags.Add(new HiddenRowTag("hidden", reason));
            }

            if (FilterNote is { } note)
            {
                tags.Add(new HiddenRowTag(note, "Listed because you opened it. The filter leaves it out."));
            }

            return tags;
        }
    }

    /// <summary>Why this row matched a search when the match wasn't on its name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMatchHint))]
    public partial string? MatchHint { get; set; }

    public bool HasMatchHint => MatchHint is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveCountText), nameof(DeadLetterCountText), nameof(HasDeadLetters))]
    public partial EntityRuntimeCounts? Counts { get; set; }

    public string ActiveCountText => Counts is { } c && !IsTopic ? Format(c.Active) : string.Empty;

    public bool HasDeadLetters => Counts is { DeadLetter: > 0 };

    public string DeadLetterCountText => Counts is { DeadLetter: > 0 } c ? Format(c.DeadLetter) : string.Empty;

    /// <summary>Whether live counts apply: topics and rules have no message counts of their own.</summary>
    public bool HasCounts => IsQueue || IsSubscription;

    /// <summary>A queue or subscription that still exists: it has messages to peek or purge.</summary>
    public bool HoldsMessages => HasCounts && !IsRemoved;

    /// <summary>A MassTransit error or skipped queue, judged by its name: everything in it is usually meant to leave.</summary>
    public bool IsSideQueue => Kind == EntityKind.Queue && !IsRemoved && Filtering.EntityViewFilter.RoleOf(Name) != Filtering.QueueRole.Endpoint;

    /// <summary>Routing problems on this entity (broken forward, no rules…), for the sidebar badge.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    public partial string? ProblemText { get; set; }

    public bool HasProblem => ProblemText is not null;

    internal static string Format(long value) => value switch
    {
        >= 1_000_000 => (value / 1_000_000d).ToString("0.#", CultureInfo.CurrentCulture) + "M",
        >= 10_000 => (value / 1_000d).ToString("0.#", CultureInfo.CurrentCulture) + "k",
        _ => value.ToString("N0", CultureInfo.CurrentCulture),
    };

    internal static string Ago(DateTimeOffset at)
    {
        var span = DateTimeOffset.UtcNow - at;
        return span.TotalMinutes < 1 ? "just now"
            : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min ago"
            : span.TotalDays < 1 ? $"{(int)span.TotalHours} h ago"
            : $"{(int)span.TotalDays} d ago";
    }
}
