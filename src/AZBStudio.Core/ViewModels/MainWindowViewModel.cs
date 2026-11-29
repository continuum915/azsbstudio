using System.Collections.ObjectModel;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Search;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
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
    private readonly EntityIndex _index = new();
    private readonly Dictionary<EntityPath, EntityRowViewModel> _rows = [];
    private IProfileConnection? _connection;

    public MainWindowViewModel(
        IProfileStore profileStore,
        ISecretStore secrets,
        IConnectionService connectionService,
        IDialogService dialogs,
        SecretStoreStatus? secretStatus = null)
    {
        _profileStore = profileStore;
        _secrets = secrets;
        _connectionService = connectionService;
        _dialogs = dialogs;
        SecretWarning = secretStatus?.Warning;
    }

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    /// <summary>The filtered, flattened entity list bound to the virtualized list.</summary>
    public ObservableCollection<EntityRowViewModel> VisibleEntities { get; } = [];

    /// <summary>Shown when the OS has no secret store and keys only live for this session.</summary>
    public string? SecretWarning { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveProfileName), nameof(ActiveProfileDot), nameof(ActiveProfileKind), nameof(WindowTitle))]
    public partial ProfileItemViewModel? ActiveProfile { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmulatorConnected), nameof(IsReadOnlyConnected), nameof(IsConnected), nameof(StatusProfileText))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial ConnectionProfile? ConnectedProfile { get; set; }

    [ObservableProperty]
    public partial EntityRowViewModel? SelectedEntity { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsProfileMenuOpen { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText))]
    public partial bool IsSyncing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SyncText), nameof(StatusSyncText))]
    public partial DateTimeOffset? LastSyncedAt { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusEntityText))]
    public partial int EntityCount { get; set; }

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

    public string StatusEntityText => $"{EntityCount} entities";

    public string StatusSyncText => LastSyncedAt is { } at ? $"Last sync {at.ToLocalTime():HH:mm:ss}" : "Never synced";

    public string StatusRefreshText => ConnectedProfile?.AutoRefresh switch
    {
        null or AutoRefreshInterval.Off => "Auto-refresh off",
        AutoRefreshInterval.OneMinute => "Auto-refresh 1 min",
        var interval => $"Auto-refresh {(int)interval} min",
    };

    partial void OnSearchTextChanged(string value) => ApplyFilter();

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

        await DisconnectAsync().ConfigureAwait(true);
        ErrorText = null;
        IsSyncing = true;
        try
        {
            _connection = await _connectionService.ConnectAsync(ActiveProfile.Profile, cancellationToken).ConfigureAwait(true);
            ConnectedProfile = _connection.Profile;
            OnPropertyChanged(nameof(StatusRefreshText));
            await SyncAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            ErrorText = "Connect cancelled.";
        }
#pragma warning disable CA1031 // Surface any connect failure in the UI rather than crash.
        catch (Exception ex)
        {
            ErrorText = $"Could not connect to {ActiveProfile.Name}. {ErrorMessages.Describe(ex, ActiveProfile.Profile)}";
        }
#pragma warning restore CA1031
        finally
        {
            IsSyncing = false;
        }
    }

    private async Task DisconnectAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(true);
            _connection = null;
        }

        ConnectedProfile = null;
        LastSyncedAt = null;
        SetEntities([]);
    }

    /// <summary>Reconnects to the active profile after a failure.</summary>
    [RelayCommand]
    private Task RetryAsync(CancellationToken cancellationToken) => ConnectAsync(cancellationToken);

    private bool CanRefresh() => ConnectedProfile is not null;

    /// <summary>Manual refresh (F5).</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync(CancellationToken cancellationToken)
    {
        ErrorText = null;
        IsSyncing = true;
        try
        {
            await SyncAsync(cancellationToken).ConfigureAwait(true);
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

    // TODO(M2): show the SQLite cache first, then reconcile in the background via IEntityCache.
    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
        {
            return;
        }

        var found = new List<EntityPath>();
        await foreach (var entity in _connection.Entities.ListQueuesAndTopicsAsync(cancellationToken).ConfigureAwait(true))
        {
            found.Add(entity.Path);
        }

        SetEntities(found);
        LastSyncedAt = DateTimeOffset.Now;
    }

    internal void SetEntities(IReadOnlyCollection<EntityPath> paths)
    {
        _rows.Clear();
        foreach (var path in paths)
        {
            _rows[path] = new EntityRowViewModel(path);
        }

        _index.Replace(paths);
        EntityCount = paths.Count;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var selected = SelectedEntity?.Path;
        VisibleEntities.Clear();
        foreach (var path in _index.Search(SearchText))
        {
            VisibleEntities.Add(_rows[path]);
        }

        SelectedEntity = selected is { } p && _rows.TryGetValue(p, out var row) && VisibleEntities.Contains(row) ? row : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }
    }
}
