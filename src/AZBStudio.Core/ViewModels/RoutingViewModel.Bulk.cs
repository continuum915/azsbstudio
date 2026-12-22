using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

// "Send many": the panel's message, sent a number of times.
public sealed partial class RoutingViewModel
{
    private int? _bulkCount;
    private double? _bulkRate;

    /// <summary>The window's bulk send, which does the sending and shows the progress.</summary>
    public BulkSendViewModel Bulk { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsBulk { get; set; }

    [ObservableProperty]
    public partial string BulkCountText { get; set; } = "10";

    /// <summary>Messages a second; empty for no limit. Starts at a gentle rate on Azure, which live apps share.</summary>
    [ObservableProperty]
    public partial string BulkRateText { get; set; }

    /// <summary>"1,000 messages in about 20 s."</summary>
    [ObservableProperty]
    public partial string? BulkPreview { get; private set; }

    [ObservableProperty]
    public partial string? BulkWarning { get; private set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string? BulkError { get; private set; }

    partial void OnIsBulkChanged(bool value)
    {
        if (value)
        {
            IsScheduling = false;
        }

        RescanPlaceholders();
    }

    partial void OnBulkCountTextChanged(string value) => RescanPlaceholders();

    partial void OnBulkRateTextChanged(string value) => RescanPlaceholders();

    /// <summary>Re-reads the "Send many" boxes, given the built-ins the message uses.</summary>
    private void UpdateBulk(IReadOnlyCollection<string> builtIns)
    {
        _bulkCount = null;
        _bulkRate = null;
        string? error = null, preview = null, warning = null;
        if (IsBulk)
        {
            var count = BulkSender.ParseCount(BulkCountText, out error);
            var rate = BulkSender.ParseRate(BulkRateText, out var rateError);
            error ??= rateError;
            if (count is { } n && error is null)
            {
                (_bulkCount, _bulkRate) = (n, rate);

                // The first goes at once, so it's the gaps between them that take time.
                preview = $"{n:N0} {(n == 1 ? "message" : "messages")}, "
                    + (rate is { } r ? $"in about {BulkSender.Describe(TimeSpan.FromSeconds((n - 1) / r))}." : "as fast as the namespace takes them.");
                if (n > 1 && !builtIns.Any(b => b is "$number" or "$guid"))
                {
                    preview += " They differ only in their IDs and times: use {{$number}} (1, 2, 3…) or {{$guid}} to tell them apart.";
                }

                warning = BulkWarningFor(n, rate);
            }
        }

        BulkError = error;
        BulkPreview = preview;
        BulkWarning = warning;
        OnPropertyChanged(nameof(SendLabel));
    }

    private string? BulkWarningFor(int count, double? rate)
    {
        var detectsDuplicates = _graph.Find(SendTarget)?.Settings is QueueSettings { RequiresDuplicateDetection: true } or TopicSettings { RequiresDuplicateDetection: true };
        if (count > 1 && detectsDuplicates && !IsMassTransitMode && HasFixedMessageId())
        {
            return $"{SendTarget.Name} detects duplicates and every message has the same MessageId, so only the first is kept. Remove it, or use {{{{$guid}}}} in it.";
        }

        return rate is null && count > BulkSendViewModel.ConfirmAbove && _profile is AzureProfile
            ? "Without a limit this can use up what the namespace allows each second and slow down other apps on it."
            : null;
    }

    /// <summary>Whether the JSON names a MessageId that comes out the same in every message.</summary>
    private bool HasFixedMessageId()
    {
        if (!IsJsonMode)
        {
            return false;
        }

        var composer = Composer();
        string? Id(int number) => composer.Compose(_time.GetUtcNow(), _time.LocalTimeZone, number)?.Message.MessageId;
        return Id(1) is { } first && first == Id(2);
    }

    private async Task SendManyAsync(IMessageService messages)
    {
        if (_bulkCount is not { } count || Bulk.IsRunning)
        {
            return;
        }

        var composer = Composer();
        if (!await Bulk.StartAsync(new BulkSendRequest(messages, composer, 1, count, _bulkRate, ResultSummary)).ConfigureAwait(true))
        {
            return;
        }

        LastSendScheduled = false;
        SendFailed = false;
        SendStatus = $"Sending {count:N0}. Progress is at the top of the window.";

        // Not awaited, so the panel can send something else meanwhile.
        _ = ReportRunAsync(Bulk.Run, SendStatus, composer);
    }

    private async Task ReportRunAsync(Task<BulkSendResult?> run, string started, MessageComposer composer)
    {
        if (await run.ConfigureAwait(true) is not { } result)
        {
            return;
        }

        if (composer.IsMassTransit && result.Sent > 0 && composer.Compose(_time.GetUtcNow(), _time.LocalTimeZone) is { } sample)
        {
            _catalog.RecordSent(SendTarget, composer.MessageType.Trim(), sample.Body, _time.GetUtcNow());
            RefreshMessageTypes();
        }

        // Unless a later send has replaced it.
        if (SendStatus == started)
        {
            SendStatus = result.Error is null ? $"Sent {result.Sent:N0} to {SendTarget}." : $"Sent {result.Sent:N0}, then sending failed. See the top of the window.";
            SendFailed = result.Error is not null;
        }
    }
}
