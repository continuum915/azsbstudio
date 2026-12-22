using Avalonia.Controls;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App.Views;

/// <summary>Move or copy messages to any queue or topic.</summary>
public partial class MoveMessagesWindow : Window
{
    public MoveMessagesWindow()
    {
        InitializeComponent();
    }

    public MoveMessagesWindow(MoveMessagesViewModel viewModel)
        : this()
    {
        DataContext = viewModel;
        ConfirmButton.Click += (_, _) =>
        {
            viewModel.SaveCommand.Execute(null);
            if (viewModel.Saved)
            {
                Close();
            }
        };
        CancelButton.Click += (_, _) => Close();
    }
}
