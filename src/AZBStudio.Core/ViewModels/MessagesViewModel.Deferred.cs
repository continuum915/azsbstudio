using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Deferred messages. Peek shows them, but an ordinary receive or purge never returns them: they can only be fetched
/// by sequence number. The deferred bar does that and completes, dead-letters or returns them to the queue in one step.
/// </summary>
public sealed partial class MessagesViewModel
{
    private int DeferredCount => _all.Count(r => r.IsDeferred);

    public bool HasDeferred => IsNotForwarded && _all.Any(r => r.IsDeferred);

    public string DeferredText
    {
        get
        {
            var count = DeferredCount;
            var start = $"{count:N0} deferred {Plural(count, "message")} loaded. Consumers only get {(count == 1 ? "it" : "them")} by sequence number, and purge leaves {(count == 1 ? "it" : "them")} here.";
            return IsDeadLetter
                ? start + " Resubmit and Delete reach deferred dead letters too."
                : start + " Check or select deferred messages to act on them.";
        }
    }

    /// <summary>The bar's buttons; the dead-letter tab has its own that work on deferred messages too.</summary>
    public bool CanSettleDeferredHere => IsActiveQueue;

    private List<MessageRowViewModel> ChosenDeferred() => [.. Chosen().Where(r => r.IsDeferred)];

    private string DeferredSuffix => ChosenDeferred().Count is > 1 and var n ? $" {n:N0}…" : "…";

    public string CompleteDeferredLabel => "Complete" + DeferredSuffix;

    public string DeadLetterDeferredLabel => "Dead-letter" + DeferredSuffix;

    public string ReturnDeferredLabel => "Return to queue" + DeferredSuffix;

    private bool CanSettleDeferred() => CanChange() && IsActiveQueue && ChosenDeferred().Count > 0;

    /// <summary>
    /// Peeks through the whole queue and lists only its deferred messages. Unlike "Search all" it isn't limited in how
    /// many messages it reads, only in how many deferred ones it lists.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task FindDeferredAsync(CancellationToken cancellationToken)
    {
        await RunAsync(async token =>
        {
            var session = Sessions?.SelectedId;
            var found = new List<ServiceBusMessageView>();
            long looked = 0;
            long? from = null;
            var stopped = false;
            while (found.Count < MaxScan)
            {
                IReadOnlyList<ServiceBusMessageView> page;
                try
                {
                    page = await _messages!.PeekAsync(Path, SubQueue, from, ScanPage, token).ConfigureAwait(true);
                }
                catch (OperationCanceledException)
                {
                    stopped = true;
                    break;
                }

                if (page.Count == 0)
                {
                    break;
                }

                _catalog?.Record(Path, page);
                looked += page.Count;
                found.AddRange(page.Where(m => m.State == MessageState.Deferred && (session is null || m.SessionId == session)).Take(MaxScan - found.Count));
                from = page.Max(m => m.SequenceNumber) + 1;
                Status = $"Looking for deferred messages… {found.Count:N0} in {looked:N0} read";
            }

            var read = $"{looked:N0} {Plural(looked, "message")} read{(stopped ? " before stopping" : string.Empty)}";
            if (found.Count == 0)
            {
                // Nothing to list, so what was there stays.
                Status = $"No deferred messages{(session is null ? string.Empty : $" in session {session}")}: {read}.";
                return;
            }

            Replace(found);
            HasMore = false;
            Status = found.Count >= MaxScan
                ? $"Showing the first {MaxScan:N0} deferred messages. Peek shows the rest of the queue again."
                : $"Found {found.Count:N0} deferred {Plural(found.Count, "message")}: {read}. Peek shows everything again.";
        }, cancellationToken, busyText: "Looking for deferred messages…").ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanSettleDeferred))]
    private Task CompleteDeferredAsync(CancellationToken cancellationToken) => SettleDeferredAsync(DeferredAction.Complete, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanSettleDeferred))]
    private Task DeadLetterDeferredAsync(CancellationToken cancellationToken) => SettleDeferredAsync(DeferredAction.DeadLetter, cancellationToken);

    [RelayCommand(CanExecute = nameof(CanSettleDeferred))]
    private Task ReturnDeferredAsync(CancellationToken cancellationToken) => SettleDeferredAsync(DeferredAction.ReturnToQueue, cancellationToken);

    private async Task SettleDeferredAsync(DeferredAction action, CancellationToken cancellationToken)
    {
        List<ServiceBusMessageView> messages = [.. ChosenDeferred().Select(r => r.Message)];
        if (messages.Count == 0)
        {
            return;
        }

        var one = messages.Count == 1;
        var what = one ? $"deferred message {messages[0].SequenceNumber}" : $"{messages.Count:N0} deferred messages";
        var them = one ? "it" : "them";
        var note = $" A consumer waiting to pick {them} up by sequence number won't find {them} any more.";
        var (title, text, label) = action switch
        {
            DeferredAction.Complete => ($"Complete {what}?", $"Completing deletes {what} from {Where} on {ProfileName}. This can't be undone.{note}", "Complete"),
            DeferredAction.DeadLetter => ($"Dead-letter {what}?", $"Moves {what} from {Where} on {ProfileName} to its dead-letter queue.{note}", "Dead-letter"),
            _ => ($"Return {what} to the queue?",
                $"Sends a copy of {what} to {ResubmitTarget} on {ProfileName} so consumers receive {them} as usual, then removes the original{(one ? string.Empty : "s")}.{note}{DuplicateNote}",
                "Return to queue"),
        };
        if (!await ConfirmAsync(title, text, label, action == DeferredAction.Complete && _profile is AzureProfile ? Path.Name : null).ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async token =>
        {
            // Our own lock on one of these sessions would keep us out like anyone else's.
            if (Sessions?.Held is { } held && messages.Any(m => m.SessionId == held.SessionId))
            {
                await Sessions.ReleaseForPurgeAsync().ConfigureAwait(true);
            }

            var finished = false;
            var progress = new Progress<int>(n =>
            {
                if (!finished)
                {
                    Status = $"{label}… {n:N0} of {messages.Count:N0}";
                }
            });
            var result = await _messages!.SettleDeferredAsync(Path, messages, action, Sessions is not null, TransferOptions.WithEdit(DefaultEdit), progress, token).ConfigureAwait(true);
            finished = true;
            if (result.Cancelled || result.StoppedReason is not null)
            {
                // Some were never tried, so read the queue again to see which are still here.
                var left = await PeekManyAsync(null, BatchSize, CancellationToken.None).ConfigureAwait(true);
                Replace(left.Messages);
                HasMore = left.Full;
                _nextPeek = left.Next;
            }
            else
            {
                RemoveSettled(messages, result);
            }

            var verb = action switch
            {
                DeferredAction.Complete => "Completed",
                DeferredAction.DeadLetter => "Dead-lettered",
                _ => "Returned to the queue:",
            };
            Status = DescribeTransfer(verb, result, messages.Count, "gone or no longer deferred");
            StatusIsError = !result.Succeeded;
            await NotifyChangedAsync().ConfigureAwait(true);
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Takes the settled messages out of the list, and the ones that are gone.</summary>
    private void RemoveSettled(IReadOnlyList<ServiceBusMessageView> messages, TransferResult result)
    {
        var left = result.Failures.Where(f => f.Problem != TransferProblem.NotFound).Select(f => f.SequenceNumber).ToHashSet();
        var settled = messages.Select(m => m.SequenceNumber).Where(s => !left.Contains(s)).ToHashSet();
        foreach (var row in _all.Where(r => settled.Contains(r.SequenceNumber)).ToList())
        {
            Remove(row);
        }
    }

    /// <summary>Said after a purge when what's left includes deferred messages.</summary>
    private string DeferredLeftNote => !HasDeferred ? string.Empty
        : IsDeadLetter ? " Deferred messages are still here, because purge can't reach them. Check them and use Delete."
        : " Deferred messages are still here, because purge can't reach them. Check them and use Complete.";

    private void OnDeferredChanged()
    {
        OnPropertyChanged(nameof(HasDeferred));
        OnPropertyChanged(nameof(DeferredText));
        OnPropertyChanged(nameof(CompleteDeferredLabel));
        OnPropertyChanged(nameof(DeadLetterDeferredLabel));
        OnPropertyChanged(nameof(ReturnDeferredLabel));
        CompleteDeferredCommand.NotifyCanExecuteChanged();
        DeadLetterDeferredCommand.NotifyCanExecuteChanged();
        ReturnDeferredCommand.NotifyCanExecuteChanged();
    }
}
