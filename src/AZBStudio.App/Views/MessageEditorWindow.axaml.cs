using Avalonia.Controls;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

/// <summary>Edit-and-resubmit dialog for one dead letter or several.</summary>
public partial class MessageEditorWindow : Window
{
    public MessageEditorWindow()
    {
        InitializeComponent();
    }

    public MessageEditorWindow(MessageEditorViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        ConfirmButton.Click += (_, _) =>
        {
            viewModel.SaveCommand.Execute(null);
            Close();
        };
        CancelButton.Click += (_, _) => Close();
    }
}
