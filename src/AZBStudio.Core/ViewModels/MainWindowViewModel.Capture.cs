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

    /// <summary>The connection's live tails, shown on each entity's Live tab.</summary>
    [ObservableProperty]
    public partial LiveTailsViewModel? LiveTails { get; private set; }

    /// <summary>Something here may have a temporary subscription to remove before the app closes.</summary>
    public bool IsWatching => Captures?.IsRecording == true || LiveTails?.IsAnyRunning == true;

    /// <summary>Opens an entity on its Live tab. It isn't started: that can add temporary subscriptions.</summary>
    [RelayCommand(CanExecute = nameof(CanCapture))]
    private void WatchLive(EntityRowViewModel? row)
    {
        if ((row ?? Detail?.Row) is { } target)
        {
            OpenLive(target.Path);
        }
    }

    /// <summary>From the toolbar's list of running tails.</summary>
    [RelayCommand]
    private void OpenLiveTail(LiveTailViewModel? tail)
    {
        if (tail is not null)
        {
            OpenLive(tail.Path);
        }
    }

    private void OpenLive(EntityPath path)
    {
        Navigate(path);
        if (Detail?.Path == path)
        {
            Detail.OpenTab(EntityTab.Live);
        }
    }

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
        LiveTails = new LiveTailsViewModel(new LiveTailContext(connection.Profile, connection.Entities, connection.Messages, _captureStore, () => Routing, MassTransit, _dialogs, EditAndSendCaptured));
        return Captures.LoadAsync(cancellationToken);
    }

    /// <summary>Stops every capture and live tail and removes their temporary subscriptions. Call before the connection closes.</summary>
    public async Task CloseCapturesAsync()
    {
        IsCaptureOpen = false;
        var captures = Captures;
        var tails = LiveTails;
        await Task.WhenAll(
            captures?.DisposeAsync().AsTask() ?? Task.CompletedTask,
            tails?.DisposeAsync().AsTask() ?? Task.CompletedTask).ConfigureAwait(true);
        Captures = null;
        LiveTails = null;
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
