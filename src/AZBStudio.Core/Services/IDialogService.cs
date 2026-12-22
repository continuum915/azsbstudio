using AZBStudio.Core.ViewModels;

namespace AZBStudio.Core.Services;

/// <summary>UI dialogs, abstracted so view models stay free of Avalonia.</summary>
public interface IDialogService
{
    /// <summary>
    /// Confirms a destructive action. The dialog names the entity and the profile;
    /// when <paramref name="typedConfirmation"/> is set the user must type it to proceed.
    /// </summary>
    Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? typedConfirmation = null);

    Task ShowErrorAsync(string title, string message);

    /// <summary>Shows the profile editor modally. Check <see cref="ProfileEditorViewModel.Saved"/> afterwards.</summary>
    Task EditProfileAsync(ProfileEditorViewModel editor);

    /// <summary>Shows the entity editor modally. Check <see cref="EntityEditorViewModel.Saved"/> afterwards.</summary>
    Task EditEntityAsync(EntityEditorViewModel editor);

    /// <summary>Shows the add-by-name dialog modally. Check <see cref="AddEntityViewModel.Saved"/> afterwards.</summary>
    Task AddEntityAsync(AddEntityViewModel dialog) => Task.CompletedTask;

    /// <summary>Opens the diagnostic log in the system's text viewer.</summary>
    Task OpenLogAsync() => Task.CompletedTask;

    /// <summary>Asks for one existing file, e.g. a contracts DLL. Separate several patterns with ";". Returns its local path, or null when cancelled.</summary>
    Task<string?> PickFileAsync(string title, string filterName, string pattern);

    /// <summary>Asks where to save a file. Returns its local path, or null when cancelled.</summary>
    Task<string?> PickSaveFileAsync(string title, string suggestedName, string filterName, string pattern);

    /// <summary>Asks for a line of text, e.g. a template name. Returns null when cancelled.</summary>
    Task<string?> PromptAsync(string title, string message, string confirmLabel, string initialText);

    /// <summary>Puts text on the clipboard.</summary>
    Task CopyTextAsync(string text) => Task.CompletedTask;

    /// <summary>Shows the edit-and-resubmit editor modally. Check <see cref="MessageEditorViewModel.Saved"/> afterwards.</summary>
    Task EditMessageAsync(MessageEditorViewModel editor);

    /// <summary>Shows the move-or-copy dialog modally. Check <see cref="MoveMessagesViewModel.Saved"/> afterwards.</summary>
    Task MoveMessagesAsync(MoveMessagesViewModel dialog);
}
