using Avalonia.Controls;
using Avalonia.Interactivity;

namespace AZBStudio.App.Views;

/// <summary>Confirmation for destructive actions; optionally requires typing the entity name.</summary>
public partial class ConfirmWindow : Window
{
    private readonly string? _typed;

    public ConfirmWindow()
    {
        InitializeComponent();
    }

    public ConfirmWindow(string title, string message, string confirmLabel, string? typedConfirmation)
        : this()
    {
        _typed = typedConfirmation;
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
        if (typedConfirmation is not null)
        {
            TypedPanel.IsVisible = true;
            TypedHint.Text = $"Type {typedConfirmation} to confirm.";
            ConfirmButton.IsEnabled = false;
            TypedBox.TextChanged += (_, _) => ConfirmButton.IsEnabled = TypedBox.Text == _typed;
        }

        ConfirmButton.Click += OnConfirm;
        CancelButton.Click += (_, _) => Close(false);
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);
}
