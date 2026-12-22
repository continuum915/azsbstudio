using AZBStudio.Core.Comparison;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

// The Compare page. It's about two profiles rather than the connection, so its result outlives a profile switch.
public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    public partial CompareViewModel? Compare { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowDetail))]
    public partial bool IsCompareOpen { get; private set; }

    [RelayCommand]
    private void OpenCompare()
    {
        IsProfileMenuOpen = false;
        Compare ??= new CompareViewModel(
            Profiles,
            new NamespaceReader(_connectionService, _cache, id => _connection is { } open && open.Profile.Id == id ? open : null),
            () => ConnectedProfile?.Id,
            Navigate,
            _dialogs);
        RoutingMap = null;
        Dashboard = null;
        IsCaptureOpen = false;
        Browser.SelectedRow = null;
        IsCompareOpen = true;
        Compare.Open(ActiveProfile);
    }

    [RelayCommand]
    private void CloseCompare() => IsCompareOpen = false;

    /// <summary>Stops a read, which may be using the connection. Call before the connection closes.</summary>
    private Task CloseCompareAsync()
    {
        IsCompareOpen = false;
        return Compare?.StopAsync() ?? Task.CompletedTask;
    }
}
