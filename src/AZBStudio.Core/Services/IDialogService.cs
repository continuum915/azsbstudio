namespace AZBStudio.Core.Services;

/// <summary>UI dialogs, abstracted so view models stay free of Avalonia.</summary>
public interface IDialogService
{
    /// <summary>
    /// Confirms a destructive action. The dialog names the entity and the profile;
    /// when <paramref name="typedConfirmation"/> is set the user must type it to proceed.
    /// </summary>
    Task<bool> ConfirmAsync(string title, string message, string? typedConfirmation = null);

    Task ShowErrorAsync(string title, string message);
}
