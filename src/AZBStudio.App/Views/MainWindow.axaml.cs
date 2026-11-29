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

    // Parameterless constructor for the XAML designer.
    public MainWindow()
    {
        InitializeComponent();
    }

    public MainWindow(MainWindowViewModel viewModel, IProfileStore profiles, ISecretStore secrets)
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

        Activated += (_, _) => viewModel.IsWindowActive = true;
        Deactivated += (_, _) => viewModel.IsWindowActive = false;
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (DataContext is not MainWindowViewModel vm || _profiles is null || _secrets is null)
        {
            return;
        }

        try
        {
            await DefaultProfiles.EnsureAsync(_profiles, _secrets);
            await vm.LoadProfilesCommand.ExecuteAsync(null);
        }
#pragma warning disable CA1031 // async void handler: never let a startup failure crash the window.
        catch (Exception ex)
        {
            vm.ErrorText = $"Could not load profiles: {ex.Message}";
        }
#pragma warning restore CA1031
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
