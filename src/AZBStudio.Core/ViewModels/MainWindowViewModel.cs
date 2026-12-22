using System.Collections.ObjectModel;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Navigation;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Shell view model: profile switcher, entity list with search, selected entity, banners and status bar.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IProfileStore _profileStore;
    private readonly ISecretStore _secrets;
    private readonly IConnectionService _connectionService;
    private readonly IDialogService _dialogs;
    private readonly IEmulatorControl? _emulator;
    private readonly IEntityCache _cache;
    private readonly EntitySyncService _sync;
    private readonly ISendTemplateStore? _templates;
    private readonly IScheduledLog? _scheduledLog;
    private readonly IViewFilterStore _viewFilters;
    private readonly ISidebarLayoutStore _layouts;
    private readonly ICaptureStore? _captureStore;
    private IProfileConnection? _connection;
    private RuntimeCountsLoader? _counts;
    private CancellationTokenSource? _backgroundCts;

    // The connect in flight. A newer connect cancels it, so its late result can't overwrite the newer one.
    private CancellationTokenSource? _connectCts;
    private int _syncGeneration;

    public MainWindowViewModel(
        IProfileStore profileStore,
        ISecretStore secrets,
        IConnectionService connectionService,
        IDialogService dialogs,
        IEntityCache cache,
        SecretStoreStatus? secretStatus = null,
        IEmulatorControl? emulator = null,
        ISendTemplateStore? templates = null,
        IScheduledLog? scheduledLog = null,
        IViewFilterStore? viewFilters = null,
        ISidebarLayoutStore? sidebarLayouts = null,
        ICaptureStore? captures = null,
        UpdateViewModel? updates = null)
    {
        Updates = updates;
        BulkSend = NewBulkSend(dialogs);
        updates?.IsAppBusy = () => IsImporting || BulkSend.IsRunning || (Detail is { } d && (d.Messages?.IsBusy == true || d.DeadLetters?.IsBusy == true || d.Scheduled?.IsBusy == true));
        _captureStore = captures;
        _viewFilters = viewFilters ?? new InMemoryViewFilterStore();
        _layouts = sidebarLayouts ?? new InMemorySidebarLayoutStore();
        Browser.ViewFilterChanged += (_, _) => _ = OnViewFilterChangedAsync();
        Browser.LayoutChanged += (_, _) => _ = OnLayoutChangedAsync();
        _templates = templates;
        _scheduledLog = scheduledLog;
        _profileStore = profileStore;
        _secrets = secrets;
        _connectionService = connectionService;
        _dialogs = dialogs;
        _cache = cache;
        _emulator = emulator;
        _sync = new EntitySyncService(cache, TimeProvider.System);
        SecretWarning = secretStatus?.Warning;
        MassTransit = NewCatalog();
        Browser.EntitiesLoaded += (_, _) => RebuildRouting();
        Browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EntityBrowserViewModel.SelectedRow))
            {
                OnSelectedRowChanged();
            }
            else if (e.PropertyName is nameof(EntityBrowserViewModel.EntityCount) or nameof(EntityBrowserViewModel.RemovedCount))
            {
                OnPropertyChanged(nameof(StatusEntityText));
            }
        };
    }

    /// <summary>The app's version and updates.</summary>
    public UpdateViewModel? Updates { get; }

    /// <summary>The sidebar.</summary>
    public EntityBrowserViewModel Browser { get; } = new();

    /// <summary>The selected entity's main pane, or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ShowDetail), nameof(ShowEmptyState), nameof(SelectedTopicName))]
    [NotifyCanExecuteChangedFor(nameof(EditEntityCommand), nameof(DeleteEntityCommand), nameof(RefreshEntityCommand),
        nameof(PeekMessagesCommand), nameof(OpenDeadLetterCommand), nameof(SendToCommand), nameof(PurgeMessagesCommand), nameof(CaptureEntityCommand), nameof(WatchLiveCommand), nameof(MoveDeadLettersCommand), nameof(MoveAllMessagesCommand), nameof(ImportMessagesCommand))]
    public partial EntityDetailViewModel? Detail { get; set; }

    public bool HasSelection => Detail is not null;

    /// <summary>The namespace's routing, rebuilt from the entity list on every load.</summary>
    public RoutingGraph Routing { get; private set; } = new([]);

    /// <summary>MassTransit message types known for this connection (peeked, from topic names, from a contracts DLL).</summary>
    public MessageTypeCatalog MassTransit { get; private set; }

    /// <summary>The routing map page; open instead of an entity when set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRoutingMapOpen), nameof(ShowEmptyState), nameof(ShowDetail))]
    public partial RoutingMapViewModel? RoutingMap { get; set; }

    public bool IsRoutingMapOpen => RoutingMap is not null;

    /// <summary>The live counts dashboard; open instead of an entity when set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardOpen), nameof(ShowEmptyState), nameof(ShowDetail))]
    public partial DashboardViewModel? Dashboard { get; set; }

    public bool IsDashboardOpen => Dashboard is not null;

    public bool ShowDetail => Detail is not null && RoutingMap is null && Dashboard is null && !IsCaptureOpen && !IsCompareOpen;

    public bool ShowEmptyState => Detail is null && RoutingMap is null && Dashboard is null && !IsCaptureOpen && !IsCompareOpen;

    partial void OnDashboardChanged(DashboardViewModel? oldValue, DashboardViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.Refreshed -= OnDashboardRefreshed;
            oldValue.Dispose();
        }

        if (newValue is not null)
        {
            newValue.Refreshed += OnDashboardRefreshed;
            newValue.Start();
        }
    }

    /// <summary>Opens the live counts dashboard for every queue and subscription.</summary>
    [RelayCommand(CanExecute = nameof(CanReadEverything))]
    private void OpenDashboard()
    {
        if (_connection is null)
        {
            return;
        }

        RoutingMap = null;
        IsCaptureOpen = false;
        IsCompareOpen = false;
        Browser.SelectedRow = null;
        Dashboard = new DashboardViewModel(Browser.AllRows, _connection.Entities.GetRuntimeCountsAsync, Navigate, ConnectedProfile, () => IsWindowActive, openScheduled: ShowScheduled, isShown: Browser.IsShownForCounts);
    }

    [RelayCommand]
    private void CloseDashboard() => Dashboard = null;

    /// <summary>The sidebar shows the same counts the dashboard just read.</summary>
    private void OnDashboardRefreshed(object? sender, EventArgs e)
    {
        foreach (var row in Dashboard?.AllRows ?? [])
        {
            if (row.Counts is { } counts && Browser.Find(row.Path) is { } entity)
            {
                entity.Counts = counts;
            }
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRoutingProblems), nameof(RoutingProblemsText))]
    public partial int RoutingProblemCount { get; set; }

    public bool HasRoutingProblems => RoutingProblemCount > 0;

    public string RoutingProblemsText => RoutingProblemCount.ToString(System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>Opens the routing map (problems first).</summary>
    [RelayCommand]
    private void OpenRoutingMap()
    {
        Dashboard = null;
        IsCaptureOpen = false;
        IsCompareOpen = false;
        Browser.SelectedRow = null;
        RoutingMap = new RoutingMapViewModel(Routing, LiveDescriptors(), CountsFor, Navigate, MassTransit.Topology);
        RoutingProblemCount = RoutingMap.Problems.Count;
    }

    [RelayCommand]
    private void CloseRoutingMap() => RoutingMap = null;

    /// <summary>Opens an entity from a routing link: selects it in the sidebar.</summary>
    public void Navigate(EntityPath path)
    {
        RoutingMap = null;
        Dashboard = null;
        IsCaptureOpen = false;
        IsCompareOpen = false;
        if (!Browser.Reveal(path))
        {
            StatusMessage = $"{path} isn't in this namespace.";
        }
    }

    /// <summary>Opens a queue or topic on its Scheduled tab.</summary>
    public void ShowScheduled(EntityPath path)
    {
        if (Detail?.Path != path)
        {
            Navigate(path);
        }

        if (Detail?.Path == path)
        {
            Detail.ShowScheduled();
        }
    }

    [ObservableProperty]
    public partial string? StatusMessage { get; set; }

    private IEnumerable<EntityDescriptor> LiveDescriptors() =>
        Browser.AllRows.Where(r => !r.IsRemoved).Select(r => r.Entity.Descriptor);

    private EntityRuntimeCounts? CountsFor(EntityPath path) => Browser.Find(path)?.Counts;

    private void RebuildRouting()
    {
        Routing = new RoutingGraph(LiveDescriptors());
        MassTransit.Topology = new MassTransitTopology(Routing);
        var problems = MassTransit.Topology.Problems(Routing, CountsFor);
        var byEntity = problems.GroupBy(p => p.Entity).ToDictionary(g => g.Key, g => string.Join("\n", g.Select(p => p.Message)));
        foreach (var row in Browser.AllRows)
        {
            row.ProblemText = byEntity.GetValueOrDefault(row.Path);
        }

        RoutingProblemCount = problems.Count;
        LiveTails?.RefreshPlans();
        if (RoutingMap is not null)
        {
            RoutingMap = new RoutingMapViewModel(Routing, LiveDescriptors(), CountsFor, Navigate, MassTransit.Topology);
        }
    }

    /// <summary>Set by the window; background count refresh pauses while the window is not focused.</summary>
    public bool IsWindowActive { get; set; } = true;

    /// <summary>Wired by the view: which rows are realized on screen.</summary>
    public void RowShown(EntityRowViewModel row) => _counts?.RowShown(row);

    public void RowHidden(EntityRowViewModel row) => _counts?.RowHidden(row);

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    /// <summary>Shown when the OS has no secret store and keys only live for this session.</summary>
    public string? SecretWarning { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveProfileName), nameof(ActiveProfileDot), nameof(ActiveProfileKind), nameof(WindowTitle))]
    public partial ProfileItemViewModel? ActiveProfile { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmulatorConnected), nameof(IsReadOnlyConnected), nameof(IsConnected), nameof(StatusProfileText))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(ClearCacheCommand), nameof(NewEntityCommand), nameof(EditEntityCommand),
        nameof(DeleteEntityCommand), nameof(RecreateCommand), nameof(SaveToConfigCommand), nameof(ResetEmulatorCommand), nameof(OpenDashboardCommand), nameof(OpenCaptureCommand),
        nameof(RefreshEntityCommand), nameof(PeekMessagesCommand), nameof(OpenDeadLetterCommand), nameof(SendToCommand), nameof(PurgeMessagesCommand), nameof(CaptureEntityCommand), nameof(WatchLiveCommand), nameof(MoveDeadLettersCommand), nameof(MoveAllMessagesCommand), nameof(ImportMessagesCommand))]
    [NotifyPropertyChangedFor(nameof(CanModifyEntities))]
    public partial ConnectionProfile? ConnectedProfile { get; set; }

    [ObservableProperty]
    public partial bool IsProfileMenuOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(SidebarFootText))]
    public partial bool IsSyncing { get; set; }

    /// <summary>True while the list shows cached data that the first sync hasn't confirmed yet.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SidebarFootText))]
    public partial bool IsFromCache { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(StatusSyncText), nameof(StatusSyncDetail))]
    public partial DateTimeOffset? LastSyncedAt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; set; }

    public bool HasError => ErrorText is not null;

    public string ActiveProfileName => ActiveProfile?.Name ?? "No profile";

    public string ActiveProfileDot => ActiveProfile?.DotColor ?? "#8A93A3";

    public string ActiveProfileKind => ActiveProfile?.KindLabel ?? string.Empty;

    public bool IsConnected => ConnectedProfile is not null;

    public bool IsEmulatorConnected => ConnectedProfile is EmulatorProfile;

    public bool IsReadOnlyConnected => ConnectedProfile?.IsReadOnly == true;

    public string WindowTitle => ActiveProfile is null ? "AZBStudio" : $"{ActiveProfile.Name} · AZBStudio";

    public string SyncText => IsSyncing
        ? "Syncing…"
        : LastSyncedAt is { } at ? $"Synced {at.ToLocalTime():HH:mm}" : "Not synced";

    public string StatusProfileText => ConnectedProfile is null ? "Not connected" : ConnectedProfile.Name;

    public string StatusEntityText => Browser.RemovedCount > 0
        ? $"{Browser.EntityCount:N0} entities · {Browser.RemovedCount} removed"
        : $"{Browser.EntityCount:N0} entities";

    public string SidebarFootText => IsLimitedAccess
        ? $"{Browser.EntityCount:N0} entities · can't list the rest"
        : IsFromCache ? $"From cache · {Browser.EntityCount:N0} entities · {(IsSyncing ? "syncing…" : "not synced")}"
        : IsSyncing ? "Syncing…" : $"{Browser.EntityCount:N0} entities · {SyncText}";

    public string StatusSyncText => LastSyncedAt is { } at
        ? $"Last sync {at.ToLocalTime():HH:mm:ss}" + (LastSyncStats is { } stats ? $" · {stats.Elapsed.TotalSeconds:0.0} s" : "")
        : "Never synced";

    /// <summary>Timing of the last sync, for the status bar tooltip.</summary>
    public string? StatusSyncDetail => LastSyncStats?.Describe();

    public SyncStats? LastSyncStats { get; private set; }

    public string StatusRefreshText => ConnectedProfile?.AutoRefresh switch
    {
        null or AutoRefreshInterval.Off => "Auto-refresh off",
        AutoRefreshInterval.OneMinute => "Auto-refresh 1 min",
        var interval => $"Auto-refresh {(int)interval} min",
    };

    [RelayCommand]
    private async Task LoadProfilesAsync(CancellationToken cancellationToken)
    {
        var profiles = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(true);
        Profiles.Clear();
        foreach (var profile in profiles)
        {
            Profiles.Add(new ProfileItemViewModel(profile));
        }

        if (ActiveProfile is null && Profiles.Count > 0)
        {
            await SelectProfileAsync(Profiles[0], cancellationToken).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private void ToggleProfileMenu() => IsProfileMenuOpen = !IsProfileMenuOpen;

    /// <summary>Switches to a profile and connects to it.</summary>
    [RelayCommand]
    private async Task SelectProfileAsync(ProfileItemViewModel? profile, CancellationToken cancellationToken)
    {
        IsProfileMenuOpen = false;
        if (profile is null)
        {
            return;
        }

        foreach (var p in Profiles)
        {
            p.IsActive = ReferenceEquals(p, profile);
        }

        ActiveProfile = profile;
        await ConnectAsync(cancellationToken).ConfigureAwait(true);
    }

    [RelayCommand]
    private async Task NewProfileAsync()
    {
        IsProfileMenuOpen = false;
        var editor = new ProfileEditorViewModel(_connectionService);
        await _dialogs.EditProfileAsync(editor).ConfigureAwait(true);
        if (editor.Saved)
        {
            var item = await SaveProfileAsync(editor).ConfigureAwait(true);
            await SelectProfileAsync(item, CancellationToken.None).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task EditProfileAsync(ProfileItemViewModel? profile)
    {
        IsProfileMenuOpen = false;
        if (profile is null)
        {
            return;
        }

        var secret = await _secrets.GetAsync(profile.Profile.SecretKey).ConfigureAwait(true);
        var editor = new ProfileEditorViewModel(_connectionService, profile.Profile, secret);
        await _dialogs.EditProfileAsync(editor).ConfigureAwait(true);
        if (!editor.Saved)
        {
            return;
        }

        var item = await SaveProfileAsync(editor).ConfigureAwait(true);
        if (ReferenceEquals(ActiveProfile, profile) || ActiveProfile?.Profile.Id == item.Profile.Id)
        {
            await SelectProfileAsync(item, CancellationToken.None).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private async Task DeleteProfileAsync(ProfileItemViewModel? profile)
    {
        IsProfileMenuOpen = false;
        if (profile is null)
        {
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "Delete profile",
            $"Delete the profile \"{profile.Name}\" and its saved key? Nothing in the namespace changes.",
            "Delete profile").ConfigureAwait(true);
        if (!confirmed)
        {
            return;
        }

        Profiles.Remove(profile);
        await _profileStore.SaveAsync(Profiles.Select(p => p.Profile).ToList()).ConfigureAwait(true);
        await _secrets.DeleteAsync(profile.Profile.SecretKey).ConfigureAwait(true);
        if (_templates is not null)
        {
            await _templates.DeleteProfileAsync(profile.Profile.Id).ConfigureAwait(true);
        }

        if (_scheduledLog is not null)
        {
            await _scheduledLog.DeleteProfileAsync(profile.Profile.Id).ConfigureAwait(true);
        }

        // A running capture still has its file open, so stop it first.
        if (ConnectedProfile?.Id == profile.Profile.Id)
        {
            await CloseCapturesAsync().ConfigureAwait(true);
        }

        if (_captureStore is not null)
        {
            await _captureStore.DeleteProfileAsync(profile.Profile.Id).ConfigureAwait(true);
        }

        await _viewFilters.DeleteProfileAsync(profile.Profile.Id).ConfigureAwait(true);
        await _layouts.DeleteProfileAsync(profile.Profile.Id).ConfigureAwait(true);

        if (ReferenceEquals(ActiveProfile, profile))
        {
            await DisconnectAsync().ConfigureAwait(true);
            ActiveProfile = null;
            if (Profiles.Count > 0)
            {
                await SelectProfileAsync(Profiles[0], CancellationToken.None).ConfigureAwait(true);
            }
        }
    }

    /// <summary>Saves the editor's profile and secret, replacing an existing profile with the same id.</summary>
    internal async Task<ProfileItemViewModel> SaveProfileAsync(ProfileEditorViewModel editor)
    {
        var (profile, secret) = editor.Build();
        var item = new ProfileItemViewModel(profile);
        var index = Profiles.ToList().FindIndex(p => p.Profile.Id == profile.Id);
        if (index >= 0)
        {
            Profiles[index] = item;
        }
        else
        {
            Profiles.Add(item);
        }

        if (secret is null)
        {
            await _secrets.DeleteAsync(profile.SecretKey).ConfigureAwait(true);
        }
        else
        {
            await _secrets.SetAsync(profile.SecretKey, secret).ConfigureAwait(true);
        }

        await _profileStore.SaveAsync(Profiles.Select(p => p.Profile).ToList()).ConfigureAwait(true);
        return item;
    }

    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (ActiveProfile is null)
        {
            return;
        }

        // Stop a connect still in flight (such as the one to the first profile at startup) before starting this one.
        _connectCts?.Cancel();
        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _connectCts = connectCts;
        var token = connectCts.Token;
        bool Superseded() => !ReferenceEquals(_connectCts, connectCts);

        var item = ActiveProfile;
        var profile = item.Profile;
        await DisconnectAsync().ConfigureAwait(true);
        ErrorText = null;
        IsSyncing = true;
        try
        {
            token.ThrowIfCancellationRequested();
            await LoadViewFilterAsync(profile.Id, token).ConfigureAwait(true);
            await LoadLayoutAsync(profile.Id, token).ConfigureAwait(true);

            // Show the last-known entity list at once; the sync below reconciles it.
            var cached = await _cache.LoadAsync(profile.Id, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (cached.Count > 0)
            {
                Browser.Load(cached);
                IsFromCache = true;
            }

            var connection = await _connectionService.ConnectAsync(profile, token).ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                await connection.DisposeAsync().ConfigureAwait(true);
                token.ThrowIfCancellationRequested();
            }

            _connection = connection;
            ConnectedProfile = _connection.Profile;
            await ReadNamespaceAsync(connection, token).ConfigureAwait(true);
            MassTransit = NewCatalog();
            MassTransit.Topology = new MassTransitTopology(Routing);
            OnPropertyChanged(nameof(StatusRefreshText));
            _counts = new RuntimeCountsLoader(_connection.Entities.GetRuntimeCountsAsync);
            _counts.EntityNotFound += OnEntityNotFound;
            StartBackgroundLoops();
            await OpenCapturesAsync(_connection, token).ConfigureAwait(true);
            await SyncAsync(token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (!Superseded())
        {
            ErrorText = "Connect cancelled.";
        }
#pragma warning disable CA1031 // Surface any connect failure in the UI rather than crash.
        catch (Exception ex) when (!Superseded() && ex is not OperationCanceledException)
        {
            // Name the profile this attempt was for, not whichever profile is active now.
            ErrorText = $"Could not connect to {item.Name}. {ErrorMessages.Describe(ex, profile)}";
        }
        catch (Exception) when (Superseded())
        {
            // A newer connect replaced this one. Its result, success or failure, is no longer of interest.
        }
#pragma warning restore CA1031
        finally
        {
            if (!Superseded())
            {
                _connectCts = null;
                IsSyncing = false;
            }
        }
    }

    private async Task DisconnectAsync()
    {
        _backgroundCts?.Cancel();
        _backgroundCts?.Dispose();
        _backgroundCts = null;
        if (_counts is not null)
        {
            _counts.EntityNotFound -= OnEntityNotFound;
            _counts.Dispose();
            _counts = null;
        }

        await CloseCompareAsync().ConfigureAwait(true);
        await CloseCapturesAsync().ConfigureAwait(true);
        await CloseImportAsync().ConfigureAwait(true);
        await BulkSend.CloseAsync().ConfigureAwait(true);
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(true);
            _connection = null;
        }

        Dashboard = null;
        ConnectedProfile = null;
        Namespace = null;
        IsLimitedAccess = false;
        LastSyncStats = null;
        LastSyncedAt = null;
        IsFromCache = false;
        Detail = null;
        Browser.Load([]);
        Browser.SetViewFilter(EntityViewFilter.Default);
    }

    /// <summary>Reconnects to the active profile after a failure.</summary>
    [RelayCommand]
    private Task RetryAsync(CancellationToken cancellationToken) => ConnectAsync(cancellationToken);

    private bool CanRefresh() => ConnectedProfile is not null;

    /// <summary>For what needs the whole list: without the right to list, clearing would lose the names added by hand.</summary>
    private bool CanReadEverything() => CanRefresh() && !IsLimitedAccess;

    /// <summary>Manual refresh (F5).</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        IsSyncing = true;
        try
        {
            // Counts too, however fresh: they'd otherwise wait up to 20 seconds for the background refresh.
            var counts = _counts?.ForceRefreshVisibleAsync(cancellationToken) ?? Task.CompletedTask;
            await SyncAsync(cancellationToken).ConfigureAwait(true);
            await counts.ConfigureAwait(true);
        }
#pragma warning disable CA1031
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ErrorText = $"Refresh failed. {ErrorMessages.Describe(ex, ConnectedProfile)}";
        }
#pragma warning restore CA1031
        finally
        {
            IsSyncing = false;
        }
    }

    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        if (_connection is null || ConnectedProfile is null)
        {
            return;
        }

        var generation = ++_syncGeneration;
        var profileId = ConnectedProfile.Id;

        // Greyed-out rows the user has now seen leave the tree on this sync.
        await _cache.MarkSeenAsync(profileId, Browser.ShownRemovedPaths(), cancellationToken).ConfigureAwait(true);

        bool Current() => generation == _syncGeneration && ConnectedProfile?.Id == profileId;

        // A first load (empty tree) highlights nothing as new, even though partial results fill the tree first.
        var firstLoad = Browser.EntityCount == 0 && Browser.RemovedCount == 0;

        // Fill the tree as queues, topics and each topic's subscriptions arrive. Nothing is removed until the end.
        // Only with a UI context to marshal to; without one, Progress<T> would call back on the thread pool.
        var partialOpen = true;
        IProgress<IReadOnlyList<CachedEntity>>? progress = SynchronizationContext.Current is null ? null : new Progress<IReadOnlyList<CachedEntity>>(partial =>
        {
            if (partialOpen && Current())
            {
                Browser.Load(partial);
                OnPropertyChanged(nameof(SidebarFootText));
                OnPropertyChanged(nameof(StatusEntityText));
            }
        });

        SyncOutcome outcome;
        try
        {
            outcome = await _sync.SyncAsync(profileId, _connection.Entities, progress, HasTopics, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (Current() && TryLimitAccess(ex))
        {
            return;
        }
        finally
        {
            partialOpen = false;
        }

        if (!Current())
        {
            return; // A newer sync or a profile switch superseded this one.
        }

        Browser.Load(outcome.Entities, firstLoad ? null : outcome.Diff);
        IsLimitedAccess = false; // The listing worked, so a right that was missing has been granted.
        IsFromCache = false;
        LastSyncStats = outcome.Stats;
        LastSyncedAt = DateTimeOffset.Now;
        if (outcome.FailedTopics.Count > 0)
        {
            ErrorText = $"Could not list subscriptions for {string.Join(", ", outcome.FailedTopics.Take(3))}"
                + (outcome.FailedTopics.Count > 3 ? $" and {outcome.FailedTopics.Count - 3} more." : ".")
                + (outcome.TopicError is { } why ? $" {ErrorMessages.Describe(why, ConnectedProfile)}" : string.Empty);
        }

        OnPropertyChanged(nameof(SidebarFootText));
    }

    private bool CanRefreshEntity(EntityRowViewModel? row) =>
        ConnectedProfile is not null && (row ?? Detail?.Row) is { IsRemoved: false, IsRule: false };

    /// <summary>
    /// Re-reads one entity (right-click Refresh, Shift+F5, or ↻ in its header) without a full sync: its settings,
    /// and a topic's subscriptions; then its counts, and the open pane's counts and loaded lists. With no row, the
    /// open entity. A full sync started meanwhile wins: this refresh is then dropped. It never stops a full sync.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRefreshEntity), AllowConcurrentExecutions = true)]
    private async Task RefreshEntityAsync(EntityRowViewModel? row, CancellationToken cancellationToken)
    {
        row ??= Detail?.Row;
        if (_connection is null || ConnectedProfile is not { } profile || row is null || row.IsRemoved || row.IsRule || row.IsRefreshing)
        {
            return;
        }

        var path = row.Path;
        var generation = _syncGeneration;
        bool Current() => generation == Volatile.Read(ref _syncGeneration) && ConnectedProfile?.Id == profile.Id;
        row.IsRefreshing = true;
        try
        {
            if (IsLimitedAccess)
            {
                // Its settings can't be read, but its messages may be.
                if (Detail?.Row == row)
                {
                    await Detail.ReloadAsync(cancellationToken).ConfigureAwait(true);
                }

                return;
            }

            var outcome = await _sync.SyncOneAsync(profile.Id, _connection.Entities, path, Current, cancellationToken).ConfigureAwait(true);
            if (outcome is null || !Current())
            {
                return; // A full sync or a profile switch superseded this refresh.
            }

            Browser.Load(outcome.Entities, outcome.Diff, outcome.Scope);

            var tasks = new List<Task>();
            if (Detail is { } detail && outcome.Scope(detail.Path))
            {
                if (outcome.Diff.Added.Contains(detail.Path))
                {
                    // It came back (a topic's refresh found a removed subscription again): the pane had no message tabs.
                    Detail = null;
                    OnSelectedRowChanged();
                }
                else if (!detail.Row.IsRemoved)
                {
                    if (outcome.Diff.Changed.Contains(detail.Path))
                    {
                        detail.SettingsChanged();
                    }

                    tasks.Add(detail.ReloadAsync(cancellationToken));
                }
            }

            if (_counts is not null)
            {
                var inScope = Browser.AllRows.Where(r => outcome.Scope(r.Path) && r != Detail?.Row);
                tasks.Add(_counts.RefreshAsync(inScope, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(true);
            StatusMessage = RefreshedText(path, outcome);
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // Report the failure; the cache is unchanged.
        catch (Exception ex)
        {
            StatusMessage = $"Couldn't refresh {path}. {ErrorMessages.Describe(ex, profile)}";
        }
#pragma warning restore CA1031
        finally
        {
            row.IsRefreshing = false;
        }
    }

    private static string RefreshedText(EntityPath path, EntityRefreshOutcome outcome)
    {
        var at = DateTimeOffset.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);
        if (!outcome.Exists)
        {
            return $"{path} no longer exists · {at}";
        }

        var diff = outcome.Diff;
        var parts = new List<string>();
        if (diff.Added.Count > 0)
        {
            parts.Add($"{diff.Added.Count} new");
        }

        if (diff.Changed.Count > 0)
        {
            parts.Add($"{diff.Changed.Count} changed");
        }

        if (diff.Removed.Count > 0)
        {
            parts.Add($"{diff.Removed.Count} removed");
        }

        return parts.Count == 0 ? $"Refreshed {path} · {at}" : $"Refreshed {path} · {string.Join(", ", parts)} · {at}";
    }

    /// <summary>Clears this profile's entity cache and syncs from scratch.</summary>
    [RelayCommand(CanExecute = nameof(CanReadEverything))]
    private async Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        if (ConnectedProfile is null)
        {
            return;
        }

        await _cache.ClearAsync(ConnectedProfile.Id, cancellationToken).ConfigureAwait(true);
        Browser.Load([]);
        await RefreshAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Commands bound to the selected row (the sidebar menu, Shift+F5) check it again.</summary>
    private void NotifyRowCommands()
    {
        IRelayCommand[] commands =
        [
            RefreshEntityCommand, EditEntityCommand, DeleteEntityCommand, PurgeMessagesCommand, RecreateCommand,
            PeekMessagesCommand, OpenDeadLetterCommand, SendToCommand, CaptureEntityCommand, WatchLiveCommand, MoveDeadLettersCommand, MoveAllMessagesCommand, ImportMessagesCommand, ForgetEntityCommand,
        ];
        foreach (var command in commands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    private void OnSelectedRowChanged()
    {
        var row = Browser.SelectedRow;
        if (row is null)
        {
            Detail = null;
            NotifyRowCommands();
            return;
        }

        NotifyRowCommands();
        if (Detail?.Row == row)
        {
            return;
        }

        RoutingMap = null;
        Dashboard = null;
        IsCaptureOpen = false;
        IsCompareOpen = false;
        var routing = row.IsRemoved || row.IsRule
            ? null
            : new RoutingViewModel(row.Path, Routing, _connection?.Messages, ConnectedProfile, Navigate, massTransit: MassTransit, dialogs: _dialogs, templates: _templates, scheduledLog: _scheduledLog, showScheduled: ShowScheduled, bulk: BulkSend);
        Detail = new EntityDetailViewModel(row, _connection?.Entities, ConnectedProfile, routing, _connection?.Messages, _dialogs, MassTransit, ShowTemplate, _scheduledLog, row.IsRemoved || row.IsRule ? null : LiveTails?.For(row.Path));
        _ = Detail.RefreshStatsCommand.ExecuteAsync(null);
    }

    /// <summary>Opens an entity's "Routing &amp; send" in MassTransit mode with a peeked message's type and payload.</summary>
    private void ShowTemplate(EntityPath target, string messageType, string payload)
    {
        if (Detail?.Path != target)
        {
            Navigate(target);
        }

        Detail?.ShowTemplate(messageType, payload);
    }

    private MessageTypeCatalog NewCatalog()
    {
        var catalog = new MessageTypeCatalog();
        catalog.Changed += (_, _) => Detail?.Routing?.RefreshMessageTypes();
        return catalog;
    }

    /// <summary>An operation got "not found": mark the stale entry removed on the spot, as a sync would.</summary>
    private async void OnEntityNotFound(object? sender, EntityPath path)
    {
        if (ConnectedProfile is not { } profile)
        {
            return;
        }

        try
        {
            await _cache.MarkRemovedAsync(profile.Id, path, DateTimeOffset.UtcNow).ConfigureAwait(true);
            Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
            StatusMessage = $"{path} no longer exists, so it's marked removed.";
        }
#pragma warning disable CA1031 // async void event handler: report rather than crash.
        catch (Exception ex)
        {
            Diagnostics.AppLog.Failure($"Marking {path} removed failed", ex);
            StatusMessage = $"{path} no longer exists, but it couldn't be marked removed. {ErrorMessages.Describe(ex, profile)}";
        }
#pragma warning restore CA1031
    }

    private void StartBackgroundLoops()
    {
        _backgroundCts = new CancellationTokenSource();
        _ = CountsLoopAsync(_backgroundCts.Token);
        if (ConnectedProfile?.AutoRefresh is { } interval and not AutoRefreshInterval.Off)
        {
            _ = AutoSyncLoopAsync(TimeSpan.FromMinutes((int)interval), _backgroundCts.Token);
        }
    }

    /// <summary>Refreshes visible counts every 20 seconds while the window is focused.</summary>
    private async Task CountsLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                if (IsWindowActive && _counts is not null)
                {
                    await _counts.RefreshVisibleAsync(cancellationToken).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task AutoSyncLoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                if (!IsSyncing)
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dashboard = null;
        _backgroundCts?.Cancel();
        _backgroundCts?.Dispose();
        _counts?.Dispose();
        await CloseCompareAsync().ConfigureAwait(false);
        await CloseCapturesAsync().ConfigureAwait(false);
        await CloseImportAsync().ConfigureAwait(false);
        await BulkSend.StopSendingAsync().ConfigureAwait(false);
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
    }

    // ---- Entity management (M4) ----

    /// <summary>Create, edit, delete and recreate need a connection and a writable profile.</summary>
    public bool CanModifyEntities => CanModifyMessages && !IsLimitedAccess;

    /// <summary>Purge and move work on messages, which don't take the right to change entities.</summary>
    private bool CanModifyMessages => _connection is not null && ConnectedProfile is { IsReadOnly: false };

    /// <summary>The topic a new subscription goes under: the selected topic, or the selected subscription's topic.</summary>
    public string? SelectedTopicName => Detail?.Path.Kind switch
    {
        EntityKind.Topic => Detail.Path.Name,
        EntityKind.Subscription => Detail.Path.Topic,
        _ => null,
    };

    /// <summary>Edit and delete act on the row they're given (the sidebar menu), or on the open entity.</summary>
    private bool CanEditRow(EntityRowViewModel? row) => CanModifyEntities && (row ?? Detail?.Row) is { IsRemoved: false, IsRule: false };

    private bool CanCreate(string? kind) => CanModifyEntities && (HasTopics || kind is null or "queue");

    /// <summary>Opens the editor for a new queue, topic or subscription ("queue", "topic", "subscription").</summary>
    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task NewEntityAsync(string? kind)
    {
        if (_connection is null)
        {
            return;
        }

        var entityKind = kind switch
        {
            "topic" => EntityKind.Topic,
            "subscription" => EntityKind.Subscription,
            _ => EntityKind.Queue,
        };
        if (entityKind == EntityKind.Subscription && SelectedTopicName is null)
        {
            StatusMessage = "Select a topic first, then add a subscription to it.";
            return;
        }

        var editor = new EntityEditorViewModel(_connection.Entities, Routing, entityKind, SelectedTopicName, Namespace);
        await _dialogs.EditEntityAsync(editor).ConfigureAwait(true);
        await AfterSaveAsync(editor).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanEditRow))]
    private async Task EditEntityAsync(EntityRowViewModel? row)
    {
        row ??= Detail?.Row;
        if (_connection is null || row is null)
        {
            return;
        }

        var editor = new EntityEditorViewModel(_connection.Entities, Routing, row.Entity.Descriptor, Namespace);
        await _dialogs.EditEntityAsync(editor).ConfigureAwait(true);
        await AfterSaveAsync(editor).ConfigureAwait(true);
    }

    private async Task AfterSaveAsync(EntityEditorViewModel editor)
    {
        if (!editor.Saved || editor.Result is not { } result || ConnectedProfile is not { } profile)
        {
            return;
        }

        await _cache.UpsertAsync(profile.Id, result, DateTimeOffset.UtcNow).ConfigureAwait(true);
        Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
        Detail = null; // rebuild the pane from the new settings
        Navigate(result.Path);
        StatusMessage = editor.IsNew ? $"Created {editor.KindName} {result.Path}." : $"Saved {result.Path}.";
    }

    /// <summary>Deletes an entity (the open one by default) after a confirm naming it and the profile (typed on Azure).</summary>
    [RelayCommand(CanExecute = nameof(CanEditRow))]
    private async Task DeleteEntityAsync(EntityRowViewModel? row)
    {
        row ??= Detail?.Row;
        if (_connection is null || row is null || ConnectedProfile is not { } profile)
        {
            return;
        }

        var path = row.Path;
        var kindName = row.KindName.ToLowerInvariant();
        var inbound = path.Kind == EntityKind.Subscription ? [] : Routing.Inbound(path.Name);
        var subs = path.Kind == EntityKind.Topic ? Routing.SubscriptionsOf(path.Name).Count : 0;
        var details = new List<string> { $"Deletes {kindName} {path} and every message in it on {profile.Name}. This can't be undone." };
        if (subs > 0)
        {
            details.Add($"Its {subs} {(subs == 1 ? "subscription goes" : "subscriptions go")} with it.");
        }

        if (inbound.Count > 0)
        {
            details.Add($"{inbound.Count} {(inbound.Count == 1 ? "entity forwards" : "entities forward")} here and will start failing: {string.Join(", ", inbound.Take(3).Select(i => i.Source.ToString()))}{(inbound.Count > 3 ? "…" : string.Empty)}.");
        }

        details.Add("You can recreate it from Recently removed for 7 days, without its messages.");
        if (!await _dialogs.ConfirmAsync(
                $"Delete {kindName} {path.Name}?",
                string.Join(" ", details),
                "Delete",
                profile is AzureProfile ? path.Name : null).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await _connection.Entities.DeleteAsync(path).ConfigureAwait(true);
            var now = DateTimeOffset.UtcNow;
            await _cache.MarkRemovedAsync(profile.Id, path, now).ConfigureAwait(true);
            foreach (var sub in path.Kind == EntityKind.Topic ? Routing.SubscriptionsOf(path.Name) : [])
            {
                await _cache.MarkRemovedAsync(profile.Id, sub.Path, now).ConfigureAwait(true);
            }

            if (Browser.SelectedRow?.Path == path || (path.Kind == EntityKind.Topic && Browser.SelectedRow?.Path.Topic == path.Name))
            {
                Browser.SelectedRow = null;
            }

            Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
            StatusMessage = $"Deleted {kindName} {path}.";
        }
#pragma warning disable CA1031 // Report the failure; nothing changed locally.
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync($"Couldn't delete {path}", ErrorMessages.Describe(ex, profile)).ConfigureAwait(true);
        }
#pragma warning restore CA1031
    }

    // ---- The sidebar's right-click menu ----

    private static bool IsLive(EntityRowViewModel? row) => row is { IsRemoved: false, IsRule: false };

    private bool CanOpenMessages(EntityRowViewModel? row) => _connection is not null && (row ?? Detail?.Row) is { HoldsMessages: true };

    private bool CanSendTo(EntityRowViewModel? row) => _connection is not null && IsLive(row ?? Detail?.Row);

    private bool CanPurge(EntityRowViewModel? row) => CanModifyMessages && (row ?? Detail?.Row) is { HoldsMessages: true };

    /// <summary>Opens an entity's Messages tab (peeking them, or peeking again when it's already open).</summary>
    [RelayCommand(CanExecute = nameof(CanOpenMessages))]
    private void PeekMessages(EntityRowViewModel? row) => OpenTab(row, EntityTab.Messages);

    /// <summary>Opens an entity's Dead-letter tab.</summary>
    [RelayCommand(CanExecute = nameof(CanOpenMessages))]
    private void OpenDeadLetter(EntityRowViewModel? row) => OpenTab(row, EntityTab.DeadLetter);

    /// <summary>Opens an entity's "Routing &amp; send" tab.</summary>
    [RelayCommand(CanExecute = nameof(CanSendTo))]
    private void SendTo(EntityRowViewModel? row) => OpenTab(row, EntityTab.Routing);

    /// <summary>Purges an entity's active messages (after the usual confirm), showing the progress on its Messages tab.</summary>
    [RelayCommand(CanExecute = nameof(CanPurge))]
    private async Task PurgeMessagesAsync(EntityRowViewModel? row)
    {
        if (OpenRow(row) is { } detail)
        {
            await detail.PurgeAsync().ConfigureAwait(true);
        }
    }

    private bool CanMoveDeadLetters(EntityRowViewModel? row) => CanPurge(row);

    private bool CanMoveAllMessages(EntityRowViewModel? row) => CanPurge(row) && (row ?? Detail?.Row) is { IsSideQueue: true };

    /// <summary>Moves every dead letter of an entity somewhere, from its Dead-letter tab.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveDeadLetters))]
    private async Task MoveDeadLettersAsync(EntityRowViewModel? row)
    {
        if (OpenRow(row) is { } detail)
        {
            await detail.MoveAllAsync(EntityTab.DeadLetter).ConfigureAwait(true);
        }
    }

    /// <summary>Moves everything in a MassTransit error or skipped queue somewhere, usually back to its endpoint.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveAllMessages))]
    private async Task MoveAllMessagesAsync(EntityRowViewModel? row)
    {
        if (OpenRow(row) is { } detail)
        {
            await detail.MoveAllAsync(EntityTab.Messages).ConfigureAwait(true);
        }
    }

    [RelayCommand]
    private Task CopyNameAsync(EntityRowViewModel? row) => CopyAsync(row?.Name);

    [RelayCommand]
    private Task CopyPathAsync(EntityRowViewModel? row) => CopyAsync(row?.FullPath);

    private async Task CopyAsync(string? text)
    {
        if (text is null)
        {
            return;
        }

        await _dialogs.CopyTextAsync(text).ConfigureAwait(true);
        StatusMessage = $"Copied {text}";
    }

    /// <summary>The pane for <paramref name="row"/> (the open entity when null), opening it first if need be.</summary>
    private EntityDetailViewModel? OpenRow(EntityRowViewModel? row)
    {
        row ??= Detail?.Row;
        if (row is null)
        {
            return null;
        }

        if (Detail?.Row != row)
        {
            Navigate(row.Path);
        }

        return Detail?.Row == row ? Detail : null;
    }

    private void OpenTab(EntityRowViewModel? row, EntityTab tab) => OpenRow(row)?.OpenTab(tab);

    /// <summary>Recreates a removed entity from its cached settings (messages are gone for good).</summary>
    [RelayCommand(CanExecute = nameof(CanModifyEntities))]
    private async Task RecreateAsync(EntityRowViewModel? row)
    {
        if (_connection is null || row is not { IsRemoved: true } || ConnectedProfile is not { } profile)
        {
            return;
        }

        if (row.Kind == EntityKind.Subscription && !Routing.Exists(row.Path.Topic!))
        {
            StatusMessage = $"Recreate topic {row.Path.Topic} first.";
            return;
        }

        try
        {
            var created = await _connection.Entities.CreateAsync(row.Entity.Descriptor).ConfigureAwait(true);
            await _cache.UpsertAsync(profile.Id, created, DateTimeOffset.UtcNow).ConfigureAwait(true);
            Browser.Load(await _cache.LoadAsync(profile.Id).ConfigureAwait(true));
            Navigate(created.Path);
            StatusMessage = $"Recreated {created.Path}.";
        }
#pragma warning disable CA1031
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync($"Couldn't recreate {row.Path}", ErrorMessages.Describe(ex, profile)).ConfigureAwait(true);
        }
#pragma warning restore CA1031
    }

    private bool CanUseEmulatorTools() => _emulator is not null && ConnectedProfile is EmulatorProfile;

    /// <summary>Writes every live entity to the emulator's Config.json so it survives a restart.</summary>
    [RelayCommand(CanExecute = nameof(CanUseEmulatorTools))]
    private async Task SaveToConfigAsync(CancellationToken cancellationToken)
    {
        if (_emulator is null || ConnectedProfile is not EmulatorProfile profile)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(profile.ConfigJsonPath))
        {
            await _dialogs.ShowErrorAsync(
                "Where is Config.json?",
                $"Edit the profile \"{profile.Name}\" and set the path to the Config.json your emulator container mounts (in this repo: emulator/Config.json).").ConfigureAwait(true);
            return;
        }

        try
        {
            // A capture's temporary subscription isn't part of the setup.
            var entities = LiveDescriptors().Where(e => !CaptureSubscription.Is(e.Path)).ToList();
            await _emulator.SaveToConfigAsync(profile, entities, cancellationToken).ConfigureAwait(true);
            StatusMessage = $"Saved {entities.Count(e => e.Path.Kind != EntityKind.Subscription)} queues and topics to {profile.ConfigJsonPath}.";
        }
#pragma warning disable CA1031
        catch (Exception ex)
        {
            await _dialogs.ShowErrorAsync("Couldn't save Config.json", ErrorMessages.Describe(ex, profile)).ConfigureAwait(true);
        }
#pragma warning restore CA1031
    }

    /// <summary>Restores the baseline Config.json and restarts the emulator container.</summary>
    [RelayCommand(CanExecute = nameof(CanUseEmulatorTools))]
    private async Task ResetEmulatorAsync(CancellationToken cancellationToken)
    {
        if (_emulator is null || ConnectedProfile is not EmulatorProfile profile)
        {
            return;
        }

        var container = string.IsNullOrWhiteSpace(profile.ContainerName) ? "the emulator container" : $"container {profile.ContainerName}";
        if (!await _dialogs.ConfirmAsync(
                $"Reset {profile.Name}?",
                $"Restores Config.json to how it was before your first save from AZBStudio, then restarts {container}. Entities and messages created since are lost.",
                "Reset emulator").ConfigureAwait(true))
        {
            return;
        }

        try
        {
            StatusMessage = "Restarting the emulator…";
            await _emulator.ResetAsync(profile, cancellationToken).ConfigureAwait(true);
            StatusMessage = "Emulator restarted. Syncing once it's back up…";
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(true);
            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            StatusMessage = "Emulator reset.";
        }
#pragma warning disable CA1031
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            StatusMessage = null;
            await _dialogs.ShowErrorAsync("Couldn't reset the emulator", ErrorMessages.Describe(ex, profile)).ConfigureAwait(true);
        }
#pragma warning restore CA1031
    }
}
