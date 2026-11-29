using Avalonia.Controls;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

public partial class EntityEditorWindow : Window
{
    public EntityEditorWindow()
    {
        InitializeComponent();
    }

    public EntityEditorWindow(EntityEditorViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        viewModel.CloseRequested += (_, _) => Close();
    }
}
