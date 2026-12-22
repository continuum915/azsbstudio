using System.Globalization;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

public enum EntityTab
{
    Routing,
    Messages,
    DeadLetter,
    Live,
    Scheduled,
    Rules,
    Settings,
}

public sealed record TabItem(EntityTab Tab, string Label);

public sealed record SettingRow(string Label, string Value);

public sealed record Crumb(string Label, EntityPath? Path);

/// <summary>
/// The main pane for one entity: breadcrumb, title, live stats, and tabs. Every entity opens on
/// "Routing &amp; send"; topics add Live, Scheduled and Settings, subscriptions add Messages, Dead-letter, Live
/// and Rules, queues add Messages, Dead-letter, Live and Scheduled.
/// </summary>
public sealed partial class EntityDetailViewModel : ViewModelBase
{
    private readonly IEntityManager? _entities;
    private readonly ConnectionProfile? _profile;

    public EntityDetailViewModel(
        EntityRowViewModel row,
        IEntityManager? entities,
        ConnectionProfile? profile = null,
        RoutingViewModel? routing = null,
        IMessageService? messages = null,
        IDialogService? dialogs = null,
        MessageTypeCatalog? massTransit = null,
        Action<EntityPath, string, string>? useAsTemplate = null,
        IScheduledLog? scheduledLog = null,
        LiveTailViewModel? live = null)
    {
        ArgumentNullException.ThrowIfNull(row);
        Row = row;
        Routing = routing;
        Live = live;
        if (routing is not null)
        {
            routing.Sent += (_, _) => _ = RefreshStatsCommand.ExecuteAsync(null);
        }
        if (row.Kind is EntityKind.Queue or EntityKind.Topic && !row.IsRemoved)
        {
            Func<EntityPath, bool>? duplicates = routing is null ? null : p => HasDuplicateDetection(routing.Graph, p);
            Scheduled = new ScheduledMessagesViewModel(row.Path, messages, profile, dialogs, scheduledLog, () => RefreshStatsAsync(CancellationToken.None), () => Row.Counts,
                routing is null ? null : ShowInSend, duplicates);
        }

        if (row.HasCounts && !row.IsRemoved)
        {
            var receivable = row.Settings as ReceivableSettings;
            // "Use as template" sends from where the message belongs: an error queue's messages go back to its endpoint.
            var templateTarget = routing?.Topology.SideQueue(row.Path.Name) is { } side && row.Kind == EntityKind.Queue
                ? EntityPath.Queue(side.Endpoint)
                : row.Path;
            Action<string, string>? template = useAsTemplate is null ? null : (type, payload) => useAsTemplate(templateTarget, type, payload);
            Action<ServiceBusMessageView>? editAndSend = routing is null ? null : ShowInSend;
            Func<EntityPath, bool>? duplicateDetection = routing is null ? null : p => HasDuplicateDetection(routing.Graph, p);
            Func<MoveContext>? Targets(SubQueue subQueue) => routing is null ? null : () => MoveContext.From(routing.Graph, routing.Topology, row.Path, subQueue);
            Messages = new MessagesViewModel(row.Path, SubQueue.None, messages, profile, dialogs, () => RefreshStatsAsync(CancellationToken.None), receivable?.ForwardTo, massTransit, template,
                editAndSend, duplicateDetection, () => Row.Counts, requiresSession: receivable?.RequiresSession == true, moveContext: Targets(SubQueue.None));
            DeadLetters = new MessagesViewModel(row.Path, SubQueue.DeadLetter, messages, profile, dialogs, () => RefreshStatsAsync(CancellationToken.None), receivable?.ForwardDeadLetteredMessagesTo, massTransit, template,
                editAndSend, duplicateDetection, () => Row.Counts, moveContext: Targets(SubQueue.DeadLetter));
        }

        _entities = entities;
        _profile = profile;
        Tabs = BuildTabs(row.Kind);
        SelectedTab = Tabs[0];
        Settings = BuildSettings(row.Settings);
        Rules = BuildRules(row.Settings);
        Crumbs = row.Kind == EntityKind.Subscription
            ? [new Crumb(row.Path.Topic!, EntityPath.TopicPath(row.Path.Topic!)), new Crumb("subscriptions", null)]
            : [new Crumb(row.KindName + "s", null)];
    }

    public EntityRowViewModel Row { get; }

    /// <summary>The "Routing &amp; send" tab; null only in tests that don't need it.</summary>
    public RoutingViewModel? Routing { get; }

    public bool HasRouting => Routing is not null;

    /// <summary>The Messages tab (queues and subscriptions that still exist).</summary>
    public MessagesViewModel? Messages { get; }

    public MessagesViewModel? DeadLetters { get; }

    public bool HasMessages => Messages is not null;

    /// <summary>The Live tab. It belongs to the connection and outlives this pane.</summary>
    public LiveTailViewModel? Live { get; }

    public bool HasLive => Live is not null;

    /// <summary>The Scheduled tab (queues and topics that still exist).</summary>
    public ScheduledMessagesViewModel? Scheduled { get; }

    public bool HasScheduled => Scheduled is not null;

    /// <summary>Switches to the Scheduled tab and reads it again.</summary>
    public void ShowScheduled()
    {
        if (Tabs.FirstOrDefault(t => t.Tab == EntityTab.Scheduled) is not { } tab)
        {
            return;
        }

        var wasOpen = SelectedTab == tab;
        SelectedTab = tab;
        if ((wasOpen || Scheduled!.IsLoaded) && Scheduled!.RefreshCommand.CanExecute(null))
        {
            _ = Scheduled.RefreshCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Set while a tab is opened for something other than reading it (a purge), so it isn't peeked first.</summary>
    private bool _noAutoPeek;

    /// <summary>Switches to a tab; a message list that's already open is peeked again.</summary>
    public void OpenTab(EntityTab tab)
    {
        if (Tabs.FirstOrDefault(t => t.Tab == tab) is not { } item)
        {
            return;
        }

        var wasOpen = SelectedTab == item;
        SelectedTab = item;
        if (wasOpen && ListFor(tab) is { IsLoaded: true } list && list.PeekCommand.CanExecute(null))
        {
            _ = list.PeekCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Purges the active messages on the Messages tab, so its progress, Stop button and result show there.</summary>
    public async Task PurgeAsync()
    {
        if (Messages is null || Tabs.FirstOrDefault(t => t.Tab == EntityTab.Messages) is not { } tab)
        {
            return;
        }

        _noAutoPeek = true;
        try
        {
            SelectedTab = tab;
        }
        finally
        {
            _noAutoPeek = false;
        }

        if (Messages.PurgeCommand.CanExecute(null))
        {
            await Messages.PurgeCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        // Cancelled at the confirm: show the list as opening the tab would.
        if (!Messages.IsLoaded && Messages.PeekCommand.CanExecute(null))
        {
            await Messages.PeekCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Opens the Messages or Dead-letter tab and starts "Move all" there, so its reading, dialog, progress and result
    /// show in the list they're about.
    /// </summary>
    public async Task MoveAllAsync(EntityTab tab)
    {
        if (ListFor(tab) is not { } list || Tabs.FirstOrDefault(t => t.Tab == tab) is not { } item)
        {
            return;
        }

        _noAutoPeek = true;
        try
        {
            SelectedTab = item;
        }
        finally
        {
            _noAutoPeek = false;
        }

        if (list.MoveAllCommand.CanExecute(null))
        {
            await list.MoveAllCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        if (!list.IsLoaded && list.PeekCommand.CanExecute(null))
        {
            await list.PeekCommand.ExecuteAsync(null).ConfigureAwait(true);
        }
    }

    private MessagesViewModel? ListFor(EntityTab tab) => tab switch
    {
        EntityTab.Messages => Messages,
        EntityTab.DeadLetter => DeadLetters,
        _ => null,
    };

    partial void OnSelectedTabChanged(TabItem value)
    {
        // Peek lazily the first time a message tab opens.
        var list = _noAutoPeek ? null : ListFor(value.Tab);
        if (list is { IsLoaded: false } && list.PeekCommand.CanExecute(null))
        {
            _ = list.PeekCommand.ExecuteAsync(null);
        }

        if (value.Tab == EntityTab.Scheduled && Scheduled is { IsLoaded: false } scheduled && scheduled.RefreshCommand.CanExecute(null))
        {
            _ = scheduled.RefreshCommand.ExecuteAsync(null);
        }

        // Something may have been scheduled from the send panel since the counts were read.
        if (value.Tab == EntityTab.Scheduled)
        {
            _ = RefreshStatsCommand.ExecuteAsync(null);
        }
    }

    public EntityPath Path => Row.Path;

    public string Title => Row.Name;

    public IReadOnlyList<Crumb> Crumbs { get; }

    public IReadOnlyList<TabItem> Tabs { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRoutingTab), nameof(IsMessagesTab), nameof(IsDeadLetterTab), nameof(IsMessagesOrDeadLetterTab), nameof(IsLiveTab), nameof(IsScheduledTab), nameof(IsRulesTab), nameof(IsSettingsTab), nameof(IsListTab), nameof(IsScrollingTab))]
    public partial TabItem SelectedTab { get; set; }

    public bool IsRoutingTab => SelectedTab.Tab == EntityTab.Routing;

    public bool IsMessagesTab => SelectedTab.Tab == EntityTab.Messages;

    public bool IsDeadLetterTab => SelectedTab.Tab == EntityTab.DeadLetter;

    public bool IsMessagesOrDeadLetterTab => IsMessagesTab || IsDeadLetterTab;

    public bool IsScheduledTab => SelectedTab.Tab == EntityTab.Scheduled;

    public bool IsLiveTab => SelectedTab.Tab == EntityTab.Live;

    /// <summary>Messages, Dead-letter, Live and Scheduled fill the window and scroll their own lists.</summary>
    public bool IsListTab => IsMessagesOrDeadLetterTab || IsLiveTab || IsScheduledTab;

    /// <summary>The other tabs scroll as one page.</summary>
    public bool IsScrollingTab => !IsListTab;

    public bool IsRulesTab => SelectedTab.Tab == EntityTab.Rules;

    public bool IsSettingsTab => SelectedTab.Tab == EntityTab.Settings;

    [ObservableProperty]
    public partial IReadOnlyList<SettingRow> Settings { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<RuleRow> Rules { get; private set; }

    /// <summary>
    /// Shows settings re-read from the namespace (the row's entity changed) in place, so the selected tab, peeked
    /// messages and anything typed in "Routing &amp; send" stay as they are.
    /// </summary>
    public void SettingsChanged()
    {
        Settings = BuildSettings(Row.Settings);
        Rules = BuildRules(Row.Settings);
    }

    /// <summary>Reads the pane's data again after a refresh: the header counts, and lists already loaded.</summary>
    public Task ReloadAsync(CancellationToken cancellationToken = default)
    {
        var tasks = new List<Task> { RefreshStatsAsync(cancellationToken) };
        foreach (var list in new[] { Messages, DeadLetters })
        {
            if (list is { IsLoaded: true } && list.PeekCommand.CanExecute(null))
            {
                tasks.Add(list.PeekCommand.ExecuteAsync(null));
            }
        }

        if (Scheduled is { IsLoaded: true } scheduled && scheduled.RefreshCommand.CanExecute(null))
        {
            tasks.Add(scheduled.RefreshCommand.ExecuteAsync(null));
        }

        return Task.WhenAll(tasks);
    }

    private static List<RuleRow> BuildRules(EntitySettings? settings) =>
        (settings as SubscriptionSettings)?.Rules.Select(r => new RuleRow(r)).ToList() ?? [];

    public bool HasStats => Row.HasCounts;

    [ObservableProperty]
    public partial string? StatsError { get; set; }

    /// <summary>Puts a MassTransit type and payload into "Routing &amp; send" and switches to it.</summary>
    public void ShowTemplate(string messageType, string payload)
    {
        if (Routing is null)
        {
            return;
        }

        Routing.ApplyTemplate(messageType, payload);
        SelectedTab = Tabs[0];
    }

    /// <summary>Loads a peeked message into "Routing &amp; send" and switches to it.</summary>
    public void ShowInSend(ServiceBusMessageView message)
    {
        if (Routing is null)
        {
            return;
        }

        Routing.LoadMessage(message);
        SelectedTab = Tabs[0];
    }

    internal static bool HasDuplicateDetection(RoutingGraph graph, EntityPath path) =>
        graph.Find(path)?.Settings is QueueSettings { RequiresDuplicateDetection: true } or TopicSettings { RequiresDuplicateDetection: true };

    [RelayCommand]
    private void SelectTab(TabItem? tab)
    {
        if (tab is not null)
        {
            SelectedTab = tab;
        }
    }

    /// <summary>Fetches fresh counts for the header stats.</summary>
    [RelayCommand]
    private async Task RefreshStatsAsync(CancellationToken cancellationToken)
    {
        // A topic has no header stats, but its scheduled count goes on the Scheduled tab.
        // An entity added by name has a key that can't count either.
        if (_entities is null || Row.IsAddedByName || !(Row.HasCounts || Row.IsTopic) || Row.IsRemoved)
        {
            return;
        }

        try
        {
            Row.Counts = await _entities.GetRuntimeCountsAsync(Path, cancellationToken).ConfigureAwait(true);
            Scheduled?.CountsChanged();
            StatsError = null;
        }
#pragma warning disable CA1031
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatsError = ErrorMessages.Describe(ex, _profile);
        }
#pragma warning restore CA1031
    }

    internal static IReadOnlyList<TabItem> BuildTabs(EntityKind kind)
    {
        var tabs = new List<TabItem> { new(EntityTab.Routing, "Routing & send") };
        if (kind is EntityKind.Queue or EntityKind.Subscription)
        {
            tabs.Add(new(EntityTab.Messages, "Messages"));
            tabs.Add(new(EntityTab.DeadLetter, "Dead-letter"));
        }

        tabs.Add(new(EntityTab.Live, "Live"));

        // A topic holds the messages scheduled on it; its subscriptions only see them once they're enqueued.
        if (kind is EntityKind.Queue or EntityKind.Topic)
        {
            tabs.Add(new(EntityTab.Scheduled, "Scheduled"));
        }

        if (kind == EntityKind.Subscription)
        {
            tabs.Add(new(EntityTab.Rules, "Rules"));
        }

        tabs.Add(new(EntityTab.Settings, "Settings"));
        return tabs;
    }

    internal static IReadOnlyList<SettingRow> BuildSettings(EntitySettings? settings)
    {
        var rows = new List<SettingRow>();
        if (settings is null)
        {
            return rows;
        }

        void Add(string label, object? value)
        {
            if (value is not null)
            {
                rows.Add(new SettingRow(label, FormatValue(value)));
            }
        }

        if (settings.AddedByName == true)
        {
            Add("Settings", "Not known. This entity was added by name, because the key or account can't read its settings.");
            if (settings is ReceivableSettings known)
            {
                Add("Requires session", $"{FormatValue(known.RequiresSession)} (as you entered it)");
            }

            return rows;
        }

        Add("Status", settings.Status);
        if (settings is ReceivableSettings r)
        {
            Add("Forward to", r.ForwardTo ?? "—");
            Add("Forward dead-letters to", r.ForwardDeadLetteredMessagesTo ?? "—");
            Add("Max delivery count", r.MaxDeliveryCount);
            Add("Lock duration", r.LockDuration);
            Add("Requires session", r.RequiresSession);
            Add("Dead-letter on expiration", r.DeadLetteringOnMessageExpiration);
        }

        if (settings is SubscriptionSettings s)
        {
            Add("Dead-letter on filter errors", s.DeadLetteringOnFilterEvaluationExceptions);
            Add("Rules", s.Rules.Count);
        }

        if (settings is QueueSettings q)
        {
            Add("Max size", q.MaxSizeInMegabytes is { } mb ? $"{mb:N0} MB" : null);
            Add("Max message size", q.MaxMessageSizeInKilobytes is { } kb ? $"{kb:N0} KB" : null);
            Add("Duplicate detection", q.RequiresDuplicateDetection);
            Add("Duplicate detection window", q.RequiresDuplicateDetection ? q.DuplicateDetectionHistoryTimeWindow : null);
            Add("Partitioned", q.EnablePartitioning);
        }

        if (settings is TopicSettings t)
        {
            Add("Max size", t.MaxSizeInMegabytes is { } mb ? $"{mb:N0} MB" : null);
            Add("Max message size", t.MaxMessageSizeInKilobytes is { } kb ? $"{kb:N0} KB" : null);
            Add("Duplicate detection", t.RequiresDuplicateDetection);
            Add("Duplicate detection window", t.RequiresDuplicateDetection ? t.DuplicateDetectionHistoryTimeWindow : null);
            Add("Partitioned", t.EnablePartitioning);
            Add("Support ordering", t.SupportOrdering);
        }

        Add("Default message TTL", settings.DefaultMessageTimeToLive);
        Add("Auto-delete on idle", settings.AutoDeleteOnIdle);
        Add("Batched operations", settings.EnableBatchedOperations);
        Add("User metadata", string.IsNullOrEmpty(settings.UserMetadata) ? null : settings.UserMetadata);
        return rows;
    }

    internal static string FormatValue(object value) => value switch
    {
        bool b => b ? "Yes" : "No",
        TimeSpan ts when ts >= TimeSpan.FromDays(3650) => "Never",
        TimeSpan ts => FormatSpan(ts),
        IFormattable f => f.ToString(null, CultureInfo.CurrentCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static string FormatSpan(TimeSpan ts)
    {
        var parts = new List<string>();
        if (ts.Days > 0) parts.Add($"{ts.Days} d");
        if (ts.Hours > 0) parts.Add($"{ts.Hours} h");
        if (ts.Minutes > 0) parts.Add($"{ts.Minutes} min");
        if (ts.Seconds > 0 || parts.Count == 0) parts.Add($"{ts.Seconds} s");
        return string.Join(" ", parts);
    }
}

/// <summary>A rule on the Rules tab.</summary>
public sealed class RuleRow(RuleSettings rule)
{
    public RuleSettings Rule { get; } = rule;

    public string Name => Rule.Name;

    public string KindLabel => Rule.Filter.Kind switch
    {
        FilterKind.Sql => "SQL",
        FilterKind.Correlation => "Correlation",
        FilterKind.True => "True",
        _ => "False",
    };

    public string Filter => Rule.Filter.Describe();

    public string? Action => Rule.Action;

    public bool HasAction => Rule.Action is not null;
}
