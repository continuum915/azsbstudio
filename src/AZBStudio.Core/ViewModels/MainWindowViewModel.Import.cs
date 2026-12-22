using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

// Importing messages from a file. It isn't tied to a message list (a topic has none), so its progress and result
// show in a bar over the whole window.
public sealed partial class MainWindowViewModel
{
    private CancellationTokenSource? _importStop;
    private Task _importRun = Task.CompletedTask;

    /// <summary>What a run left unsent, and where it was going.</summary>
    private (MessageFile File, EntityPath Target)? _importRest;

    /// <summary>The running or last import; null when there's nothing to show.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImportStatus))]
    public partial string? ImportStatus { get; private set; }

    public bool HasImportStatus => ImportStatus is not null;

    [ObservableProperty]
    public partial bool ImportFailed { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsImportDone))]
    [NotifyCanExecuteChangedFor(nameof(ImportMessagesCommand), nameof(ImportRestCommand))]
    public partial bool IsImporting { get; private set; }

    public bool IsImportDone => !IsImporting;

    public bool HasImportRest => _importRest is not null;

    public string ImportRestLabel => $"Import the other {_importRest?.File.Messages.Count ?? 0:N0}…";

    private bool CanImport(EntityRowViewModel? row) => CanModifyMessages && !IsImporting && IsLive(row ?? Detail?.Row);

    /// <summary>
    /// Sends the messages in an exported or captured file to a queue or topic: the given entity (a subscription's topic)
    /// unless another is picked in the dialog, which is also the confirmation.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportMessagesAsync(EntityRowViewModel? row)
    {
        if ((row ?? Detail?.Row) is not { } opened)
        {
            return;
        }

        var picked = await _dialogs.PickFileAsync("Import messages", "Exported or captured messages", "*.json;*.jsonl").ConfigureAwait(true);
        if (picked is null)
        {
            return;
        }

        MessageFile file;
        try
        {
            file = await MessageImport.ReadAsync(picked).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            await _dialogs.ShowErrorAsync($"Couldn't read {Path.GetFileName(picked)}", ex.Message).ConfigureAwait(true);
            return;
        }

        if (file.Messages.Count == 0)
        {
            await _dialogs.ShowErrorAsync(
                "Nothing to import",
                file.Problems.Count > 0 ? $"None of the messages in {file.Name} can be read. {file.Problems[0]}" : $"{file.Name} has no messages in it.").ConfigureAwait(true);
            return;
        }

        await ConfirmAndImportAsync(file, opened.Path).ConfigureAwait(true);
    }

    private bool CanImportRest() => CanModifyMessages && !IsImporting && HasImportRest;

    /// <summary>Opens the dialog again with only the messages the last import didn't send.</summary>
    [RelayCommand(CanExecute = nameof(CanImportRest))]
    private Task ImportRestAsync() => _importRest is { } rest ? ConfirmAndImportAsync(rest.File, rest.Target) : Task.CompletedTask;

    [RelayCommand]
    private void StopImport() => _importStop?.Cancel();

    [RelayCommand]
    private void DismissImport() => ShowImport(null, failed: false, rest: null);

    private async Task ConfirmAndImportAsync(MessageFile file, EntityPath opened)
    {
        if (_connection is not { } connection || ConnectedProfile is not { } profile)
        {
            return;
        }

        var dialog = MoveMessagesViewModel.ForImport(file, opened, MoveContext.ForImport(Routing, MassTransit.Topology, opened, file), profile.Name, _dialogs);
        await _dialogs.MoveMessagesAsync(dialog).ConfigureAwait(true);
        if (!dialog.Saved || dialog.Target is not { } target)
        {
            return;
        }

        var count = dialog.Count;
        if (count > 100 && profile is AzureProfile && !await _dialogs.ConfirmAsync(
                $"Import {count:N0} messages?",
                $"Sends {count:N0} messages from {file.Name} to {target.Name} on {profile.Name}. Sending can't be undone.",
                "Import",
                target.Name).ConfigureAwait(true))
        {
            return;
        }

        // The profile may have been switched while a dialog was open.
        if (!ReferenceEquals(_connection, connection) || IsImporting)
        {
            return;
        }

        _importRun = RunImportAsync(connection, profile, file, target.Path, dialog.BuildOptions());
        await _importRun.ConfigureAwait(true);
    }

    private async Task RunImportAsync(IProfileConnection connection, ConnectionProfile profile, MessageFile file, EntityPath target, TransferOptions options)
    {
        using var stop = new CancellationTokenSource();
        _importStop = stop;
        IsImporting = true;
        var messages = file.Messages;
        ShowImport($"Importing to {target.Name}… 0 of {messages.Count:N0}", failed: false, rest: null);
        var progress = new StatusProgress<int>(n => ImportStatus = $"Importing to {target.Name}… {n:N0} of {messages.Count:N0}");
        try
        {
            var result = await connection.Messages.CopyAsync(target, messages, options, progress, stop.Token).ConfigureAwait(true);
            progress.Finish();
            var rest = file.Without(messages, result);
            ShowImport(
                MessagesViewModel.DescribeTransfer($"Imported to {target.Name}:", result, messages.Count, "not found"),
                failed: !result.Succeeded,
                rest.Messages.Count > 0 ? (rest, target) : null);
        }
#pragma warning disable CA1031 // Show any service failure in the bar.
        catch (Exception ex)
        {
            progress.Finish();
            ShowImport($"Couldn't import to {target.Name}. {ErrorMessages.Describe(ex, profile)}", failed: true, rest: null);
        }
#pragma warning restore CA1031
        finally
        {
            _importStop = null;
            IsImporting = false;
        }

        // Show what arrived if the target, or a subscription of it, is open.
        if (ReferenceEquals(_connection, connection) && !stop.IsCancellationRequested && Detail is { } detail && (detail.Path == target || detail.Path.Parent == target))
        {
            await detail.ReloadAsync().ConfigureAwait(true);
        }
    }

    private void ShowImport(string? status, bool failed, (MessageFile File, EntityPath Target)? rest)
    {
        _importRest = rest;
        ImportFailed = failed;
        ImportStatus = status;
        OnPropertyChanged(nameof(HasImportRest));
        OnPropertyChanged(nameof(ImportRestLabel));
        ImportRestCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Stops an import at the end of its batch and waits for it. Call before the connection closes.</summary>
    private async Task CloseImportAsync()
    {
        _importStop?.Cancel();
        await _importRun.ConfigureAwait(true);
        DismissImport();
    }
}
