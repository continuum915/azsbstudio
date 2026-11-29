using Avalonia.Controls;

namespace AZBStudio.App.Views;

/// <summary>Asks for one line of text, such as a template name.</summary>
public partial class PromptWindow : Window
{
    public PromptWindow()
    {
        InitializeComponent();
    }

    public PromptWindow(string title, string message, string confirmLabel, string initialText)
        : this()
    {
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ConfirmButton.Content = confirmLabel;
        InputBox.Text = initialText;
        ConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(initialText);
        InputBox.TextChanged += (_, _) => ConfirmButton.IsEnabled = !string.IsNullOrWhiteSpace(InputBox.Text);
        ConfirmButton.Click += (_, _) => Close(InputBox.Text?.Trim());
        CancelButton.Click += (_, _) => Close(null);
        Opened += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }
}
