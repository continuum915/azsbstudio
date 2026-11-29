using Avalonia.Controls;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

public partial class ProfileEditorWindow : Window
{
    public ProfileEditorWindow()
    {
        InitializeComponent();
    }

    public ProfileEditorWindow(ProfileEditorViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
        Closed += (_, _) => viewModel.TestConnectionCancelCommand.Execute(null);
    }
}
