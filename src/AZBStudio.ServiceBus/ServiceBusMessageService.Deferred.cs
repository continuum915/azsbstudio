using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;
using SdkReceiveMode = Azure.Messaging.ServiceBus.ServiceBusReceiveMode;

namespace AZBStudio.ServiceBus;

/// <summary>Deferred messages: found with peek, received by sequence number, then settled like any locked message.</summary>
public sealed partial class ServiceBusMessageService
{
    private const string GoneReason = "No longer there, or no longer deferred";

    public async Task<TransferResult> SettleDeferredAsync(
        EntityPath path,
        IReadOnlyList<ServiceBusMessageView> messages,
        DeferredAction action,
        bool requiresSession,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);
        var total = TransferResult.Empty;

        // A session's messages can only be received by whoever holds the session, so go session by session.
        var groups = requiresSession
            ? messages.GroupBy(m => m.SessionId, StringComparer.Ordinal).Select(g => (Session: g.Key, Messages: g.ToList()))
            : [(Session: null, Messages: messages.ToList())];
        foreach (var (session, group) in groups)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return total with { Cancelled = true };
            }

            ServiceBusReceiver receiver;
            try
            {
                receiver = requiresSession
                    ? await _sessions.AcceptAsync(path, session ?? string.Empty, SdkReceiveMode.PeekLock, cancellationToken).ConfigureAwait(false)
                    : CreateReceiver(path, Core.Messaging.SubQueue.None, SdkReceiveMode.PeekLock);
            }
            catch (SessionException ex)
            {
                total = total with { Failures = [.. total.Failures, .. group.Select(m => new TransferFailure(m.SequenceNumber, TransferProblem.SendFailed, ex.Message))] };
                continue;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return total with { Cancelled = true };
            }

            await using (receiver.ConfigureAwait(false))
            {
                var before = total.Done;
                var part = await SettleDeferredAsync(receiver, path, [.. group.Select(m => m.SequenceNumber)], action, options,
                    done => progress?.Report(before + done), cancellationToken).ConfigureAwait(false);
                total = new TransferResult(total.Done + part.Done, [.. total.Failures, .. part.Failures], part.StoppedReason) { Cancelled = part.Cancelled };
                if (part.StoppedReason is not null || part.Cancelled)
                {
                    return total;
                }
            }
        }

        return total;
    }

    private async Task<TransferResult> SettleDeferredAsync(
        ServiceBusReceiver receiver,
        EntityPath path,
        IReadOnlyList<long> sequenceNumbers,
        DeferredAction action,
        TransferOptions options,
        Action<int> progress,
        CancellationToken cancellationToken)
    {
        // Only returning to the queue sends anything; for the rest the runner has nothing to copy and just settles.
        var target = path.Kind == EntityKind.Subscription ? EntityPath.TopicPath(path.Topic!) : path;
        var sender = client.CreateSender(SendTarget(target));
        await using (sender.ConfigureAwait(false))
        {
            var failures = new List<TransferFailure>();
            var done = 0;
            var runner = new TransferRunner<ServiceBusReceivedMessage>(
                (batch, token) => SendAllAsync(sender, [.. batch.Select(m => CloneForTransfer(m, options))], token),
                m => receiver.CompleteMessageAsync(m, CancellationToken.None),
                m => receiver.AbandonMessageAsync(m, cancellationToken: CancellationToken.None),
                m => m.SequenceNumber,
                Classify);
            foreach (var chunk in sequenceNumbers.Chunk(TransferRunner<long>.BatchSize))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    runner.Cancelled = true;
                    break;
                }

                var (received, problems) = await ReceiveDeferredAsync(receiver, chunk).ConfigureAwait(false);
                failures.AddRange(problems);
                if (action == DeferredAction.ReturnToQueue)
                {
                    await runner.RunAsync(received, null, CancellationToken.None).ConfigureAwait(false);
                    if (runner.Stopped)
                    {
                        break;
                    }
                }
                else
                {
                    var settle = action == DeferredAction.Complete ? SettleAction.Complete : SettleAction.DeadLetter;
                    var outcomes = await Task.WhenAll(received.Select(m => TrySettleAsync(receiver, m, settle))).ConfigureAwait(false);
                    done += outcomes.Count(o => o is null);
                    failures.AddRange(outcomes.OfType<TransferFailure>());
                }

                progress(done + runner.Done);
            }

            var result = runner.Result();
            return result with { Done = result.Done + done, Failures = [.. result.Failures, .. failures] };
        }
    }

    private static async Task<TransferFailure?> TrySettleAsync(ServiceBusReceiver receiver, ServiceBusReceivedMessage message, SettleAction action)
    {
        try
        {
            await SettleAsync(receiver, message, action, CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        catch (ServiceBusException ex)
        {
            return new TransferFailure(message.SequenceNumber, TransferProblem.SendFailed, ex.Message);
        }
    }

    /// <summary>
    /// Locks deferred messages by sequence number. One that's gone fails the whole request, so then they are asked for
    /// one at a time to get the others. Not cancellable, so a stop never leaves messages locked and unaccounted for.
    /// </summary>
    private static async Task<(IReadOnlyList<ServiceBusReceivedMessage> Received, IReadOnlyList<TransferFailure> Problems)> ReceiveDeferredAsync(
        ServiceBusReceiver receiver,
        IReadOnlyList<long> sequenceNumbers)
    {
        List<ServiceBusReceivedMessage> received;
        var problems = new List<TransferFailure>();
        try
        {
            received = [.. await receiver.ReceiveDeferredMessagesAsync(sequenceNumbers, CancellationToken.None).ConfigureAwait(false)];
        }
        catch (ServiceBusException ex) when (IsAboutOneMessage(ex))
        {
            received = [];
            foreach (var sequence in sequenceNumbers)
            {
                try
                {
                    received.AddRange(await receiver.ReceiveDeferredMessagesAsync([sequence], CancellationToken.None).ConfigureAwait(false));
                }
                catch (ServiceBusException one) when (one.Reason == ServiceBusFailureReason.MessageLockLost)
                {
                    problems.Add(new TransferFailure(sequence, TransferProblem.SendFailed, "Another consumer has it locked"));
                }
                catch (ServiceBusException one) when (one.Reason == ServiceBusFailureReason.MessageNotFound)
                {
                }
            }
        }

        // The broker may also leave out the ones it can't find instead of failing.
        problems.AddRange(sequenceNumbers.Except(received.Select(m => m.SequenceNumber)).Except(problems.Select(p => p.SequenceNumber))
            .Select(s => new TransferFailure(s, TransferProblem.NotFound, GoneReason)));
        return (received, problems);
    }

    private static bool IsAboutOneMessage(ServiceBusException ex) =>
        ex.Reason is ServiceBusFailureReason.MessageNotFound or ServiceBusFailureReason.MessageLockLost;

    /// <summary>Which of <paramref name="wanted"/> are deferred, by peeking where they are.</summary>
    private static async Task<IReadOnlyList<long>> FindDeferredAsync(ServiceBusReceiver receiver, IReadOnlyCollection<long> wanted, CancellationToken cancellationToken)
    {
        var deferred = new List<long>();
        var left = new SortedSet<long>(wanted);
        try
        {
            while (left.Count > 0)
            {
                var page = await receiver.PeekMessagesAsync(ScanPageSize, left.Min, cancellationToken).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    break;
                }

                deferred.AddRange(page.Where(m => m.State == ServiceBusMessageState.Deferred && left.Contains(m.SequenceNumber)).Select(m => m.SequenceNumber));

                // Everything up to the end of the page has been looked at; jump to the next wanted one.
                var last = page.Max(m => m.SequenceNumber);
                left.RemoveWhere(s => s <= last);
            }
        }
        catch (OperationCanceledException)
        {
            // The caller checks for the stop.
        }

        return deferred;
    }

    private const int ScanPageSize = 250;
}
