using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

// The Capture page. Captures belong to the connection, not to the page: they keep recording while it's closed.
public sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    public partial CapturesViewModel? Captures { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowDetail))]
    public partial bool IsCaptureOpen { get; private set; }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private void OpenCapture()
    {
        if (Captures is null)
        {
            return;
        }

        RoutingMap = null;
        Dashboard = null;
        IsCompareOpen = false;
        Browser.SelectedRow = null;
        IsCaptureOpen = true;
        Captures.RefreshTargets();
    }

    private bool CanCapture(EntityRowViewModel? row) => _connection is not null && IsLive(row ?? Detail?.Row);

    /// <summary>Opens the Capture page with an entity filled in (a subscription means its topic).</summary>
    [RelayCommand(CanExecute = nameof(CanCapture))]
    private void CaptureEntity(EntityRowViewModel? row)
    {
        row ??= Detail?.Row;
        if (row is null)
        {
            return;
        }

        var name = row.Path.Topic ?? row.Path.Name;
        OpenCapture();
        if (Captures is not null)
        {
            Captures.TargetText = name;
        }
    }

    /// <summary>
    /// Sets the page up before its saved captures are read, so a profile switch during the read closes this one
    /// rather than being overwritten by it.
    /// </summary>
    private Task OpenCapturesAsync(IProfileConnection connection, CancellationToken cancellationToken)
    {
        if (_captureStore is null)
        {
            return Task.CompletedTask;
        }

        Captures = new CapturesViewModel(connection.Profile, connection.Entities, connection.Messages, _captureStore, () => Routing, _dialogs, EditAndSendCaptured);
        return Captures.LoadAsync(cancellationToken);
    }

    /// <summary>Stops every capture and removes its temporary subscription. Call before the connection closes.</summary>
    public async Task CloseCapturesAsync()
    {
        IsCaptureOpen = false;
        if (Captures is not { } captures)
        {
            return;
        }

        await captures.DisposeAsync().ConfigureAwait(true);
        Captures = null;
    }

    private void EditAndSendCaptured(EntityPath path, Messaging.ServiceBusMessageView message)
    {
        Navigate(path);
        if (Detail?.Path != path)
        {
            return;
        }

        if (MassTransitEnvelope.TryRead(message.Body, message.ContentType) is { MessageType: { } type } envelope)
        {
            Detail.ShowTemplate(type, envelope.Payload);
        }
        else
        {
            Detail.ShowInSend(message);
        }
    }
}
