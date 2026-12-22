using Avalonia.Controls;
using Avalonia.Input;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

public partial class MainWindow : Window
{
    private readonly IProfileStore? _profiles;
    private readonly ISecretStore? _secrets;
    private readonly UiSettings _uiSettings = new();

    // Parameterless constructor for the XAML designer.
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel, IProfileStore profiles, ISecretStore secrets, UiSettings uiSettings)
        : this()
    {
        DataContext = viewModel;
        _profiles = profiles;
        _secrets = secrets;

        // Live counts are fetched only for rows the virtualized list has realized on screen.
        EntityList.ContainerPrepared += (_, e) =>
        {
            if (e.Container.DataContext is EntityRowViewModel row)
            {
                viewModel.RowShown(row);
            }
        };
        EntityList.ContainerClearing += (_, e) =>
        {
            if (e.Container.DataContext is EntityRowViewModel row)
            {
                viewModel.RowHidden(row);
            }
        };
        EntityList.ContainerIndexChanged += (_, e) =>
        {
            if (e.Container.DataContext is EntityRowViewModel row)
            {
                viewModel.RowShown(row);
            }
        };

        // Right opens the selected group, topic or endpoint queue, Left closes it; Enter or Space toggles a group.
        EntityList.AddHandler(KeyDownEvent, (_, e) =>
        {
            var row = EntityList.SelectedItem as SidebarRow;
            e.Handled = e.Key switch
            {
                Key.Right => viewModel.Browser.Open(row),
                Key.Left => viewModel.Browser.Close(row),
                Key.Enter or Key.Space when row is GroupRowViewModel group => viewModel.Browser.ToggleGroupCommand.CanExecute(group)
                    && Toggle(viewModel.Browser, group),
                _ => false,
            };
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);

        // A selected row that moves (when it's pinned, say) is selected again in its new place, but the list stays where
        // it was scrolled to. Turning scrolling back on scrolls at once, so that waits until another row is selected.
        viewModel.Browser.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(EntityBrowserViewModel.IsRestoringSelection) && viewModel.Browser.IsRestoringSelection)
            {
                EntityList.AutoScrollToSelectedItem = false;
            }
            else if (e.PropertyName == nameof(EntityBrowserViewModel.SelectedRow))
            {
                EntityList.AutoScrollToSelectedItem = true;
            }
        };

        // Restore the sidebar width the user last dragged it to.
        _uiSettings = uiSettings;
        if (_uiSettings.SidebarWidth is double width && double.IsFinite(width))
        {
            var sidebar = MainGrid.ColumnDefinitions[0];
            sidebar.Width = new GridLength(Math.Clamp(width, sidebar.MinWidth, sidebar.MaxWidth));
        }

        Activated += (_, _) => viewModel.IsWindowActive = true;
        Deactivated += (_, _) => viewModel.IsWindowActive = false;
    }

    private static bool Toggle(EntityBrowserViewModel browser, GroupRowViewModel group)
    {
        browser.ToggleGroupCommand.Execute(group);
        return true;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is not MainWindowViewModel vm || _profiles is null || _secrets is null)
        {
            return;
        }

        _ = vm.Updates?.RunAsync();
        try
        {
            await DefaultProfiles.EnsureAsync(_profiles, _secrets);
            await vm.LoadProfilesCommand.ExecuteAsync(null);
        }
#pragma warning disable CA1031 // async void handler: never let a startup failure crash the window.
        catch (Exception ex)
        {
            Core.Diagnostics.AppLog.Failure("Loading profiles failed", ex);
            vm.ErrorText = $"Could not load profiles: {ex.Message}";
        }
#pragma warning restore CA1031
    }

    private bool _capturesClosed;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        // Running captures and live tails have a temporary subscription to remove first; then the window closes for real.
        if (!e.Cancel && !_capturesClosed && DataContext is MainWindowViewModel { IsWatching: true } vm)
        {
            e.Cancel = true;
            _ = CloseAfterCapturesAsync(vm);
            return;
        }

        if (!e.Cancel && _profiles is not null)
        {
            _uiSettings.SidebarWidth = MainGrid.ColumnDefinitions[0].ActualWidth;
            _uiSettings.Save(AppPaths.UiSettingsFile);
        }
    }

    private async Task CloseAfterCapturesAsync(MainWindowViewModel vm)
    {
        if (!IsEnabled)
        {
            return; // Closed twice: already on its way.
        }

        IsEnabled = false;
        vm.StatusMessage = "Stopping captures…";
        try
        {
            // An unreachable namespace mustn't keep the window open: the subscription also deletes itself when idle.
            await vm.CloseCapturesAsync().WaitAsync(TimeSpan.FromSeconds(8));
        }
#pragma warning disable CA1031 // Closing anyway.
        catch (Exception ex)
        {
            Core.Diagnostics.AppLog.Failure("Stopping captures failed", ex);
        }
#pragma warning restore CA1031
        _capturesClosed = true;
        Close();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is MainWindowViewModel { IsProfileMenuOpen: true } vm)
        {
            vm.IsProfileMenuOpen = false;
            e.Handled = true;
            return;
        }

        // Ctrl+K (Cmd+K on macOS) jumps to search.
        if (e.Key == Key.K && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }
}
