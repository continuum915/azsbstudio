using Avalonia.Controls;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

/// <summary>Adds an existing entity to the list by name.</summary>
public partial class AddEntityWindow : Window
{
    public AddEntityWindow()
    {
        InitializeComponent();
    }

    public AddEntityWindow(AddEntityViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
        Closed += (_, _) => viewModel.AddCommand.Cancel();
        Opened += (_, _) => NameBox.Focus();
    }
}
