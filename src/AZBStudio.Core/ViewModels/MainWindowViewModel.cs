using System.Collections.ObjectModel;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Search;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Shell view model: profile list, entity list with search, selected entity and status bar.
/// </summary>
public sealed partial class MainWindowViewModel : ViewModelBase, IAsyncDisposable
{
    private readonly IProfileStore _profileStore;
    private readonly IConnectionService _connectionService;
    private readonly EntityIndex _index = new();
    private readonly Dictionary<EntityPath, EntityRowViewModel> _rows = [];
    private IProfileConnection? _connection;

    public MainWindowViewModel(IProfileStore profileStore, IConnectionService connectionService)
    {
        _profileStore = profileStore;
        _connectionService = connectionService;
    }

    public ObservableCollection<ProfileItemViewModel> Profiles { get; } = [];

    /// <summary>The filtered, flattened entity list bound to the virtualized list.</summary>
    public ObservableCollection<EntityRowViewModel> VisibleEntities { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConnectCommand))]
    public partial ProfileItemViewModel? SelectedProfile { get; set; }

    [ObservableProperty]
    public partial EntityRowViewModel? SelectedEntity { get; set; }

    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Not connected";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    public partial ConnectionProfile? ConnectedProfile { get; set; }

    public string WindowTitle => ConnectedProfile is null ? "AZBStudio" : $"AZBStudio · {ConnectedProfile.Name}";

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    partial void OnConnectedProfileChanged(ConnectionProfile? value) => OnPropertyChanged(nameof(WindowTitle));

    [RelayCommand]
    private async Task LoadProfilesAsync(CancellationToken cancellationToken)
    {
        var profiles = await _profileStore.LoadAsync(cancellationToken).ConfigureAwait(true);
        Profiles.Clear();
        foreach (var profile in profiles)
        {
            Profiles.Add(new ProfileItemViewModel(profile));
        }

        SelectedProfile ??= Profiles.FirstOrDefault();
    }

    private bool CanConnect() => SelectedProfile is not null;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync(CancellationToken cancellationToken)
    {
        if (SelectedProfile is null)
        {
            return;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(true);
            _connection = null;
            ConnectedProfile = null;
        }

        StatusText = $"Connecting to {SelectedProfile.Name}…";
        try
        {
            _connection = await _connectionService.ConnectAsync(SelectedProfile.Profile, cancellationToken).ConfigureAwait(true);
            ConnectedProfile = _connection.Profile;
            await SyncAsync(cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            StatusText = "Connect cancelled";
        }
#pragma warning disable CA1031 // Surface any connect failure in the status bar rather than crash the UI.
        catch (Exception ex)
        {
            StatusText = $"Connect failed: {ex.Message}";
        }
#pragma warning restore CA1031
    }

    private bool CanRefresh() => ConnectedProfile is not null;

    /// <summary>Manual refresh (F5).</summary>
    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private Task RefreshAsync(CancellationToken cancellationToken) => SyncAsync(cancellationToken);

    // TODO(M2): show the SQLite cache first, then reconcile in the background via IEntityCache.
    private async Task SyncAsync(CancellationToken cancellationToken)
    {
        if (_connection is null)
        {
            return;
        }

        StatusText = "Syncing…";
        var found = new List<EntityPath>();
        await foreach (var entity in _connection.Entities.ListQueuesAndTopicsAsync(cancellationToken).ConfigureAwait(true))
        {
            found.Add(entity.Path);
        }

        SetEntities(found);
        StatusText = $"Synced {DateTime.Now:HH:mm} · {found.Count} entities";
    }

    internal void SetEntities(IReadOnlyCollection<EntityPath> paths)
    {
        _rows.Clear();
        foreach (var path in paths)
        {
            _rows[path] = new EntityRowViewModel(path);
        }

        _index.Replace(paths);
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
