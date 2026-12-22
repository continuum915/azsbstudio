using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>One template to send many times: messages <paramref name="First"/> to <paramref name="Last"/>.</summary>
/// <param name="PerSecond">Most messages a second, or null for no limit.</param>
/// <param name="Routes">Where each message goes, for the confirmation, e.g. "Lands in 3 places".</param>
public sealed record BulkSendRequest(IMessageService Messages, MessageComposer Composer, int First, int Last, double? PerSecond, string? Routes = null)
{
    public int Count => Last - First + 1;
}

/// <summary>
/// The running or last bulk send. It belongs to the window, not to the open entity, so a long run keeps going while you
/// look at where its messages arrive; its progress shows in a bar over the whole window.
/// </summary>
public sealed partial class BulkSendViewModel(IDialogService? dialogs, TimeProvider? time = null) : ViewModelBase
{
    /// <summary>More than this to Azure needs the entity's name typed.</summary>
    public const int ConfirmAbove = 100;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private CancellationTokenSource? _stop;
    private Task _sending = Task.CompletedTask;
    private BulkSendRequest? _rest;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; private set; }

    public bool HasStatus => Status is not null;

    [ObservableProperty]
    public partial bool Failed { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDone))]
    [NotifyCanExecuteChangedFor(nameof(SendRestCommand))]
    public partial bool IsRunning { get; private set; }

    public bool IsDone => !IsRunning;

    public bool HasRest => _rest is not null;

    public string RestLabel => $"Send the other {_rest?.Count ?? 0:N0}";

    /// <summary>The current or last run; completes when it ends and never fails.</summary>
    public Task<BulkSendResult?> Run { get; private set; } = Task.FromResult<BulkSendResult?>(null);

    /// <summary>Raised when a run ends, with what it was.</summary>
    public event EventHandler<BulkSendRequest>? Finished;

    /// <summary>Asks first when it's a lot for Azure, then starts. False when it wasn't started; <see cref="Run"/> is the run.</summary>
    public async Task<bool> StartAsync(BulkSendRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var target = request.Composer.Target;
        if (IsRunning)
        {
            return false;
        }

        if (request.Count > ConfirmAbove && request.Composer.Profile is AzureProfile profile && dialogs is not null)
        {
            var pace = request.PerSecond is { } rate ? $"at up to {rate:0.##} a second" : "as fast as Azure takes them";
            var routes = string.IsNullOrEmpty(request.Routes) ? string.Empty : $" {request.Routes}.";
            if (!await dialogs.ConfirmAsync(
                    $"Send {request.Count:N0} messages?",
                    $"Sends {request.Count:N0} messages to {target.Name} on {profile.Name}, {pace}.{routes} Sending can't be undone.",
                    $"Send {request.Count:N0}",
                    target.Name).ConfigureAwait(true) || IsRunning)
            {
                return false;
            }
        }

        Run = RunAsync(request);
        return true;
    }

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void Dismiss() => Show(null, failed: false, rest: null);

    private bool CanSendRest() => HasRest && !IsRunning;

    /// <summary>Goes on after a stop or failure with the messages that weren't sent, numbered on from there.</summary>
    [RelayCommand(CanExecute = nameof(CanSendRest))]
    private Task SendRestAsync() => _rest is { } rest ? StartAsync(rest) : Task.CompletedTask;

    /// <summary>Stops after the batch being sent and waits for it. Call before the connection closes.</summary>
    public async Task CloseAsync()
    {
        _stop?.Cancel();
        await Run.ConfigureAwait(true);
        Dismiss();
    }

    /// <summary>
    /// As <see cref="CloseAsync"/>, for when the app exits: the window's thread is blocked then, so this waits only for the
    /// sending and not for its result to be shown.
    /// </summary>
    public async Task StopSendingAsync()
    {
        _stop?.Cancel();
        await _sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task<BulkSendResult?> RunAsync(BulkSendRequest request)
    {
        using var stop = new CancellationTokenSource();
        _stop = stop;
        IsRunning = true;
        var (name, profile) = (request.Composer.Target.Name, request.Composer.Profile);
        Show($"Sending to {name}… 0 of {request.Count:N0}", failed: false, rest: null);
        var progress = new StatusProgress<BulkSendProgress>(p => Status = $"Sending to {name}… {p.Sent:N0} of {request.Count:N0}"
            + (p.BusyWait is { } wait ? $". The namespace is busy, so it goes on in {BulkSender.Describe(wait)}." : string.Empty));
        BulkSendResult result;
        try
        {
            // Composing thousands of messages would hold up the window.
            var sending = Task.Run(() => SendAsync(request, progress, stop.Token));
            _sending = sending;
            result = await sending.ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Show any failure in the bar.
        catch (Exception ex)
        {
            result = new BulkSendResult(0, ex, Cancelled: false, TimeSpan.Zero);
        }
#pragma warning restore CA1031

        progress.Finish();
        _stop = null;
        var rest = result.Sent < request.Count ? request with { First = request.First + result.Sent } : null;
        Show(Describe(request, result, profile), failed: result.Error is not null, rest);
        IsRunning = false;
        Finished?.Invoke(this, request);
        return result;
    }

    private async Task<BulkSendResult> SendAsync(BulkSendRequest request, IProgress<BulkSendProgress> progress, CancellationToken cancellationToken)
    {
        var sender = request.Messages.OpenSender(request.Composer.Target);
        await using (sender.ConfigureAwait(false))
        {
            return await new BulkSender(sender, number => Compose(request.Composer, number), _time)
                .RunAsync(request.First, request.Last, request.PerSecond, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every message gets its own ID, so they can be told apart and duplicate detection keeps them all.</summary>
    private OutgoingMessage Compose(MessageComposer composer, int number)
    {
        var message = composer.Compose(_time.GetUtcNow(), _time.LocalTimeZone, number)?.Message
            ?? throw new InvalidOperationException($"Message {number:N0} isn't valid JSON once its placeholders are filled in.");
        return message.MessageId is null ? message with { MessageId = Guid.NewGuid().ToString() } : message;
    }

    private static string Describe(BulkSendRequest request, BulkSendResult result, ConnectionProfile? profile)
    {
        var name = request.Composer.Target.Name;
        var took = $"in {BulkSender.Describe(result.Elapsed)}";
        if (result.Sent == request.Count)
        {
            var rate = result.Elapsed.TotalSeconds >= 1 && result.Sent > 1 ? $" ({result.Sent / result.Elapsed.TotalSeconds:N0} a second)" : string.Empty;
            return $"Sent {result.Sent:N0} {(result.Sent == 1 ? "message" : "messages")} to {name} {took}{rate}.";
        }

        var sent = $"{result.Sent:N0} of {request.Count:N0} messages sent to {name}";
        return result.Error is null
            ? $"Stopped. {sent} {took}."
            : $"{sent}, then sending failed. {ErrorMessages.Describe(result.Error, profile)}"
                + (result.LastBatchUncertain ? " The last few may have arrived anyway, so sending the rest could repeat them." : string.Empty);
    }

    private void Show(string? status, bool failed, BulkSendRequest? rest)
    {
        _rest = rest;
        Failed = failed;
        Status = status;
        OnPropertyChanged(nameof(HasRest));
        OnPropertyChanged(nameof(RestLabel));
        SendRestCommand.NotifyCanExecuteChanged();
    }
}
