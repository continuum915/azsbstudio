using AZBStudio.Core.Services;

namespace AZBStudio.Core.ViewModels;

// Sending one message many times. Like an import, a run isn't tied to the open entity.
public sealed partial class MainWindowViewModel
{
    /// <summary>The running or last bulk send, shown in a bar over the window.</summary>
    public BulkSendViewModel BulkSend { get; }

    private BulkSendViewModel NewBulkSend(IDialogService dialogs)
    {
        var bulk = new BulkSendViewModel(dialogs);
        bulk.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(BulkSendViewModel.IsRunning))
            {
                Detail?.Routing?.SendCommand.NotifyCanExecuteChanged();
            }
        };
        bulk.Finished += async (_, request) =>
        {
            // Show what arrived if the target, or a subscription of it, is open.
            var target = request.Composer.Target;
            if (ReferenceEquals(_connection?.Messages, request.Messages) && Detail is { } detail && (detail.Path == target || detail.Path.Parent == target))
            {
                await detail.ReloadAsync().ConfigureAwait(true);
            }
        };
        return bulk;
    }
}
