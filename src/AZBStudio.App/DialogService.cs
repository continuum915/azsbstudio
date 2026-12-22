using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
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

    public async Task CopyTextAsync(string text)
    {
        if (Owner?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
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

    public async Task AddEntityAsync(AddEntityViewModel dialog)
    {
        if (Owner is { } owner)
        {
            await new AddEntityWindow(dialog).ShowDialog(owner);
        }
    }

    public async Task OpenLogAsync()
    {
        if (Owner is not { } owner)
        {
            return;
        }

        var log = new FileInfo(AppPaths.LogFile);
        if (!log.Exists || !await owner.Launcher.LaunchFileInfoAsync(log))
        {
            await ShowErrorAsync("Couldn't open the log", $"The log is at {log.FullName}. No app on this computer opened it.");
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
            FileTypeFilter = [new FilePickerFileType(filterName) { Patterns = pattern.Split(';') }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> PickSaveFileAsync(string title, string suggestedName, string filterName, string pattern)
    {
        if (Owner is not { } owner)
        {
            return null;
        }

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedName,
            DefaultExtension = Path.GetExtension(pattern).TrimStart('.'),
            FileTypeChoices = [new FilePickerFileType(filterName) { Patterns = [pattern] }],
            ShowOverwritePrompt = true,
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> PromptAsync(string title, string message, string confirmLabel, string initialText)
    {
        if (Owner is not { } owner)
        {
            return null;
        }

        return await new PromptWindow(title, message, confirmLabel, initialText).ShowDialog<string?>(owner);
    }

    public async Task EditMessageAsync(MessageEditorViewModel editor)
    {
        if (Owner is { } owner)
        {
            await new MessageEditorWindow(editor).ShowDialog(owner);
        }
    }

    public async Task MoveMessagesAsync(MoveMessagesViewModel dialog)
    {
        if (Owner is { } owner)
        {
            await new MoveMessagesWindow(dialog).ShowDialog(owner);
        }
    }
}
