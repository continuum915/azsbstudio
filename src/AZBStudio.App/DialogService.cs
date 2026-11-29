using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using AZBStudio.App.Views;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.App;

/// <summary>Shows dialogs modally over the main window.</summary>
internal sealed class DialogService : IDialogService
{
    private static Window? Owner =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public async Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? typedConfirmation = null)
    {
        var dialog = new ConfirmWindow(title, message, confirmLabel, typedConfirmation);
        return Owner is { } owner && await dialog.ShowDialog<bool>(owner);
    }

    public async Task ShowErrorAsync(string title, string message)
    {
        if (Owner is { } owner)
        {
            var dialog = new ConfirmWindow(title, message, "OK", null);
            await dialog.ShowDialog<bool>(owner);
        }
    }

    public async Task EditProfileAsync(ProfileEditorViewModel editor)
    {
        if (Owner is { } owner)
        {
            await new ProfileEditorWindow(editor).ShowDialog(owner);
        }
    }

    public async Task EditEntityAsync(EntityEditorViewModel editor)
    {
        if (Owner is { } owner)
        {
            await new EntityEditorWindow(editor).ShowDialog(owner);
        }
    }

    public async Task<string?> PickFileAsync(string title, string filterName, string pattern)
    {
        if (Owner is not { } owner)
        {
            return null;
        }

        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = [pattern] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }
}
