using System.Collections.Concurrent;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;
using SdkReceiveMode = Azure.Messaging.ServiceBus.ServiceBusReceiveMode;
using SdkSubQueue = Azure.Messaging.ServiceBus.SubQueue;

namespace AZBStudio.ServiceBus;

/// <summary>
/// Messaging over one long-lived <see cref="ServiceBusClient"/> per profile.
/// Senders and receivers are created per operation and disposed.
/// </summary>
public sealed partial class ServiceBusMessageService(ServiceBusClient client) : IMessageService
{
    private readonly ConcurrentDictionary<string, (ReceiverLease Lease, ServiceBusReceivedMessage Message)> _locked = new(StringComparer.Ordinal);

    private readonly ServiceBusSessionService _sessions = new(client);

    public ISessionService Sessions => _sessions;

    public async Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        long? fromSequenceNumber,
        int maxMessages,
        CancellationToken cancellationToken = default)
    {
        var receiver = CreateReceiver(path, subQueue, SdkReceiveMode.PeekLock);
        await using (receiver.ConfigureAwait(false))
        {
            var messages = await receiver.PeekMessagesAsync(maxMessages, fromSequenceNumber, cancellationToken).ConfigureAwait(false);
            return messages.Select(ToView).ToList();
        }
    }

    public async Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        Core.Messaging.ReceiveMode mode,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken cancellationToken = default)
    {
        if (mode == Core.Messaging.ReceiveMode.ReceiveAndDelete)
        {
            var deleting = CreateReceiver(path, subQueue, SdkReceiveMode.ReceiveAndDelete);
            await using (deleting.ConfigureAwait(false))
            {
                var taken = await deleting.ReceiveMessagesAsync(maxMessages, maxWait, cancellationToken).ConfigureAwait(false);
                return taken.Select(ToView).ToList();
            }
        }

        // Peek-locked messages must be settled on the receiver that locked them, so the receiver
        // stays open until every message it returned is settled or the service is disposed.
        var receiver = CreateReceiver(path, subQueue, SdkReceiveMode.PeekLock);
        IReadOnlyList<ServiceBusReceivedMessage> messages;
        try
        {
            messages = await receiver.ReceiveMessagesAsync(maxMessages, maxWait, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        if (messages.Count == 0)
        {
            await receiver.DisposeAsync().ConfigureAwait(false);
            return [];
        }

        var lease = new ReceiverLease(receiver, messages.Count);
        foreach (var m in messages)
        {
            _locked[m.LockToken] = (lease, m);
        }

        return messages.Select(m => ToView(m) with { LockToken = m.LockToken }).ToList();
    }

    public async Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (message.LockToken is null || !_locked.TryRemove(message.LockToken, out var entry))
        {
            throw new InvalidOperationException("This message isn't locked by AZBStudio any more. Receive it again to settle it.");
        }

        var (lease, received) = entry;
        try
        {
            await SettleAsync(lease.Receiver, received, action, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (lease.Release())
            {
                await lease.Receiver.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static Task SettleAsync(ServiceBusReceiver receiver, ServiceBusReceivedMessage message, SettleAction action, CancellationToken cancellationToken) => action switch
    {
        SettleAction.Complete => receiver.CompleteMessageAsync(message, cancellationToken),
        SettleAction.Abandon => receiver.AbandonMessageAsync(message, cancellationToken: cancellationToken),
        SettleAction.DeadLetter => receiver.DeadLetterMessageAsync(message, "ManualDeadLetter", "Dead-lettered from AZBStudio", cancellationToken),
        SettleAction.Defer => receiver.DeferMessageAsync(message, cancellationToken: cancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(action)),
    };

    public async Task SendAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var sender = client.CreateSender(SendTarget(path));
        await using (sender.ConfigureAwait(false))
        {
            foreach (var message in messages)
            {
                var sdkMessage = ToSdkMessage(message);
                if (message.ScheduledEnqueueTime is { } at)
                {
                    await sender.ScheduleMessageAsync(sdkMessage, at, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await sender.SendMessageAsync(sdkMessage, cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    public async Task<IReadOnlyList<long>> ScheduleAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, DateTimeOffset enqueueAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var sender = client.CreateSender(SendTarget(path));
        await using (sender.ConfigureAwait(false))
        {
            // One at a time, so a large message never has to share a request with others.
            var sequences = new List<long>(messages.Count);
            foreach (var message in messages)
            {
                sequences.Add(await sender.ScheduleMessageAsync(ToSdkMessage(message), enqueueAt, cancellationToken).ConfigureAwait(false));
            }

            return sequences;
        }
    }

    public async Task<int> CancelScheduledAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceNumbers);
        if (sequenceNumbers.Count == 0)
        {
            return 0;
        }

        var target = path.Kind == EntityKind.Subscription ? path.Topic! : SendTarget(path);
        var sender = client.CreateSender(target);
        await using (sender.ConfigureAwait(false))
        {
            try
            {
                await sender.CancelScheduledMessagesAsync(sequenceNumbers, cancellationToken).ConfigureAwait(false);
                return sequenceNumbers.Count;
            }
            catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessageNotFound)
            {
                // Some were already enqueued or cancelled: cancel the rest one by one and count those.
                var cancelled = 0;
                foreach (var sequence in sequenceNumbers)
                {
                    try
                    {
                        await sender.CancelScheduledMessageAsync(sequence, cancellationToken).ConfigureAwait(false);
                        cancelled++;
                    }
                    catch (ServiceBusException one) when (one.Reason == ServiceBusFailureReason.MessageNotFound)
                    {
                    }
                }

                return cancelled;
            }
        }
    }

    /// <summary>
    /// Finds the given messages with a locking scan, sends a copy of each to <paramref name="target"/> and completes
    /// the original once its copy is accepted. See <see cref="TransferRunner{T}"/> for how failures are handled.
    /// </summary>
    public async Task<TransferResult> MoveAsync(
        EntityPath source,
        Core.Messaging.SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        EntityPath target,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceNumbers);
        ArgumentNullException.ThrowIfNull(options);
        var sender = client.CreateSender(SendTarget(target));
        await using (sender.ConfigureAwait(false))
        {
            ServiceBusReceiver? current = null;
            var runner = new TransferRunner<ServiceBusReceivedMessage>(
                (batch, token) => SendAllAsync(sender, [.. batch.Select(m => CloneForTransfer(m, options))], token),
                m => current!.CompleteMessageAsync(m, CancellationToken.None),
                m => current!.AbandonMessageAsync(m, cancellationToken: CancellationToken.None),
                m => m.SequenceNumber,
                Classify);
            var notFound = await ProcessSelectedAsync(source, subQueue, sequenceNumbers, async (receiver, hits) =>
            {
                current = receiver;
                await runner.RunAsync(hits, null, cancellationToken).ConfigureAwait(false);
                progress?.Report(runner.Done);
                return !runner.Stopped && !runner.Cancelled;
            }, cancellationToken).ConfigureAwait(false);
            runner.Cancelled |= cancellationToken.IsCancellationRequested;

            // After a stop, what wasn't reached was never tried, so it isn't "not found".
            return runner.Result(runner.Stopped || runner.Cancelled ? [] : notFound);
        }
    }

    public async Task<TransferResult> CopyAsync(
        EntityPath target,
        IReadOnlyList<ServiceBusMessageView> messages,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(options);
        var sender = client.CreateSender(SendTarget(target));
        await using (sender.ConfigureAwait(false))
        {
            var runner = new TransferRunner<ServiceBusMessageView>(
                (batch, token) => SendAllAsync(sender, [.. batch.Select(m => ToSdkMessage(MessageEdit.ToOutgoing(m, options)))], token),
                complete: null,
                abandon: null,
                m => m.SequenceNumber,
                Classify);
            await runner.RunAsync(messages, progress, cancellationToken).ConfigureAwait(false);
            return runner.Result();
        }
    }

    /// <summary>
    /// Sorts a send failure: one the target as a whole gives (missing, disabled, no rights, full, busy) stops a
    /// move; one about a message (too big, invalid for this target) skips that message. Unknown errors stop, which
    /// is the safe side: nothing more is sent and nothing is lost.
    /// </summary>
    internal static TransferErrorKind Classify(Exception ex) => ex switch
    {
        ServiceBusException { Reason: ServiceBusFailureReason.MessageSizeExceeded } => TransferErrorKind.Message,
        ServiceBusException => TransferErrorKind.Target,
        UnauthorizedAccessException => TransferErrorKind.Target,
        ArgumentException or InvalidOperationException => TransferErrorKind.Message,
        _ => TransferErrorKind.Target,
    };

    public async Task<int> DeleteAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceNumbers);
        var done = 0;
        await ProcessSelectedAsync(path, subQueue, sequenceNumbers, async (receiver, hits) =>
        {
            foreach (var m in hits)
            {
                await receiver.CompleteMessageAsync(m, cancellationToken).ConfigureAwait(false);
            }

            done += hits.Count;
            progress?.Report(done);
            return true;
        }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return done;
    }

    /// <summary>
    /// Receives with a lock until every wanted message is found or the queue has been read through, handing the
    /// wanted ones to <paramref name="act"/>. Others stay locked while the scan continues (abandoning them at once
    /// would hand them straight back and the scan would never get past them), then are abandoned at the end.
    /// Only use on dead-letter queues: abandoning raises the delivery count, which on an active queue could
    /// dead-letter a message nobody asked to touch.
    /// </summary>
    private async Task<IReadOnlyCollection<long>> ProcessSelectedAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        Func<ServiceBusReceiver, IReadOnlyList<ServiceBusReceivedMessage>, Task<bool>> act,
        CancellationToken cancellationToken)
    {
        var wanted = sequenceNumbers.ToHashSet();
        if (wanted.Count == 0)
        {
            return [];
        }

        var missing = new List<long>();
        var receiver = CreateReceiver(path, subQueue, SdkReceiveMode.PeekLock);
        await using (receiver.ConfigureAwait(false))
        {
            // The scan below never sees deferred messages, so those go first, by sequence number.
            foreach (var chunk in (await FindDeferredAsync(receiver, wanted, cancellationToken).ConfigureAwait(false)).Chunk(TransferRunner<long>.BatchSize))
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return [.. wanted, .. missing];
                }

                var (deferred, _) = await ReceiveDeferredAsync(receiver, chunk).ConfigureAwait(false);
                wanted.ExceptWith(chunk);
                missing.AddRange(chunk.Except(deferred.Select(m => m.SequenceNumber)));
                if (deferred.Count > 0 && !await act(receiver, deferred).ConfigureAwait(false))
                {
                    return [.. wanted, .. missing];
                }
            }

            var held = new List<ServiceBusReceivedMessage>();
            var seen = new HashSet<long>();
            var extraWaits = 0;
            try
            {
                var emptyRounds = 0;
                while (wanted.Count > 0 && emptyRounds < 3 && !cancellationToken.IsCancellationRequested)
                {
                    IReadOnlyList<ServiceBusReceivedMessage> batch;
                    try
                    {
                        batch = await receiver.ReceiveMessagesAsync(250, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    var hits = new List<ServiceBusReceivedMessage>();
                    var fresh = false;
                    foreach (var m in batch)
                    {
                        fresh |= seen.Add(m.SequenceNumber);
                        if (wanted.Remove(m.SequenceNumber))
                        {
                            hits.Add(m);
                        }
                        else
                        {
                            held.Add(m);
                        }
                    }

                    // Nothing new means the scan has come round again (held locks expired) or the queue is read
                    // through: the rest are gone. Three quiet rounds of 5 s, because the emulator (and a busy
                    // namespace) can pause between batches.
                    emptyRounds = fresh ? 0 : emptyRounds + 1;

                    // Before calling the rest gone, peek for them: messages another receiver just released (an earlier
                    // scan's abandons) can take a while to be handed out again, and peek sees them meanwhile. Wait for
                    // them a little longer rather than report them missing.
                    if (emptyRounds == 3 && wanted.Count > 0 && extraWaits < MaxExtraWaits
                        && await AnyStillThereAsync(receiver, wanted, cancellationToken).ConfigureAwait(false))
                    {
                        extraWaits++;
                        emptyRounds = 2;
                    }
                    if (hits.Count > 0 && !await act(receiver, hits).ConfigureAwait(false))
                    {
                        break;
                    }
                }
            }
            finally
            {
                await AbandonAllAsync(receiver, held).ConfigureAwait(false);
            }

            return [.. wanted, .. missing];
        }
    }

    /// <summary>Extra 5-second rounds a scan waits for messages that peek still shows (about a minute).</summary>
    private const int MaxExtraWaits = 12;

    /// <summary>True when a peek still finds any of <paramref name="wanted"/>, locked or not.</summary>
    private static async Task<bool> AnyStillThereAsync(ServiceBusReceiver receiver, HashSet<long> wanted, CancellationToken cancellationToken)
    {
        try
        {
            long from = wanted.Min();
            var last = wanted.Max();
            while (from <= last)
            {
                var page = await receiver.PeekMessagesAsync(250, from, cancellationToken).ConfigureAwait(false);
                if (page.Count == 0)
                {
                    return false;
                }

                if (page.Any(m => wanted.Contains(m.SequenceNumber)))
                {
                    return true;
                }

                from = page.Max(m => m.SequenceNumber) + 1;
            }

            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task AbandonAllAsync(ServiceBusReceiver receiver, List<ServiceBusReceivedMessage> held)
    {
        foreach (var chunk in held.Chunk(50))
        {
            await Task.WhenAll(chunk.Select(async m =>
            {
                try
                {
                    await receiver.AbandonMessageAsync(m).ConfigureAwait(false);
                }
                catch (ServiceBusException)
                {
                    // The lock already expired, so the message is available again anyway.
                }
            })).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends in as few batches as fit; a message too big for a batch goes alone. When a later batch fails after
    /// earlier ones went, throws <see cref="PartialSendException"/> saying how many were sent.
    /// </summary>
    private static async Task SendAllAsync(ServiceBusSender sender, IReadOnlyList<ServiceBusMessage> messages, CancellationToken cancellationToken)
    {
        var pending = new Queue<ServiceBusMessage>(messages);
        var sent = 0;
        while (pending.Count > 0)
        {
            try
            {
                using var batch = await sender.CreateMessageBatchAsync(cancellationToken).ConfigureAwait(false);
                var taken = new List<ServiceBusMessage>();
                while (pending.Count > 0 && batch.TryAddMessage(pending.Peek()))
                {
                    taken.Add(pending.Dequeue());
                }

                if (batch.Count == 0)
                {
                    await sender.SendMessageAsync(pending.Peek(), cancellationToken).ConfigureAwait(false);
                    pending.Dequeue();
                    sent++;
                }
                else
                {
                    await sender.SendMessagesAsync(batch, cancellationToken).ConfigureAwait(false);
                    sent += taken.Count;
                }
            }
            catch (Exception ex) when (sent > 0 && ex is not OperationCanceledException)
            {
                throw new PartialSendException(sent, ex);
            }
        }
    }

    /// <summary>
    /// Deletes everything in the entity or sub-queue with receive-and-delete in batches of 500,
    /// reporting the running count. (Server-side batch delete isn't public in the SDK yet.)
    /// </summary>
    public async Task<long> PurgeAsync(EntityPath path, Core.Messaging.SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        long total = 0;
        var receiver = CreateReceiver(path, subQueue, SdkReceiveMode.ReceiveAndDelete);
        await using (receiver.ConfigureAwait(false))
        {
            var emptyRounds = 0;
            while (emptyRounds < 2)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int deleted;
                try
                {
                    deleted = (await receiver.ReceiveMessagesAsync(500, TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false)).Count;
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains("auto-forwarding", StringComparison.OrdinalIgnoreCase))
                {
                    return total; // Forwarded on arrival: nothing is ever held here.
                }

                emptyRounds = deleted == 0 ? emptyRounds + 1 : 0;
                total += deleted;
                progress?.Report(total);
            }
        }

        return total;
    }

    public IMessageSender OpenSender(EntityPath path) => new BatchSender(client.CreateSender(SendTarget(path)));

    private sealed class BatchSender(ServiceBusSender sender) : IMessageSender
    {
        public Task SendAsync(IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default) =>
            SendAllAsync(sender, [.. messages.Select(ToSdkMessage)], cancellationToken);

        public ValueTask DisposeAsync() => sender.DisposeAsync();
    }

    public IMessageReader OpenReader(EntityPath path) =>
        new ServiceBusMessageReader(CreateReceiver(path, Core.Messaging.SubQueue.None, SdkReceiveMode.PeekLock));

    public async ValueTask DisposeAsync()
    {
        foreach (var lease in _locked.Values.Select(v => v.Lease).Distinct())
        {
            await lease.Receiver.DisposeAsync().ConfigureAwait(false);
        }

        _locked.Clear();
        await client.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// A copy of a received message to send elsewhere. The SDK's clone keeps what the producer set and drops what the
    /// broker set (sequence number, enqueued time, lock, delivery count). On top of that this drops the dead-letter
    /// reason, the schedule (a dead letter's is in the past), the partition key (the source's means nothing on the
    /// target, and one that differs from the session ID is refused), and MassTransit's fault headers when asked.
    /// </summary>
    internal static ServiceBusMessage CloneForTransfer(ServiceBusReceivedMessage received, TransferOptions? options = null)
    {
        options ??= TransferOptions.Default;
        var copy = new ServiceBusMessage(received);
        foreach (var name in options.PropertiesToDrop(copy.ApplicationProperties.Keys))
        {
            copy.ApplicationProperties.Remove(name);
        }

        copy.ScheduledEnqueueTime = default;
        if (copy.SessionId is null)
        {
            copy.PartitionKey = null; // With a session ID the SDK keeps the key equal to it.
        }

        ApplyEdit(copy, options.Edit);
        return copy;
    }

    /// <summary>Applies an edit to an outgoing copy: null keeps a value, empty clears it.</summary>
    internal static void ApplyEdit(ServiceBusMessage message, MessageEdit? edit)
    {
        if (edit is null)
        {
            return;
        }

        if (edit.Body is { } body)
        {
            message.Body = new BinaryData(body);
        }

        message.Subject = MessageEdit.Apply(edit.Subject, message.Subject);
        message.CorrelationId = MessageEdit.Apply(edit.CorrelationId, message.CorrelationId);
        message.SessionId = MessageEdit.Apply(edit.SessionId, message.SessionId);
        message.ContentType = MessageEdit.Apply(edit.ContentType, message.ContentType);
        if (edit.NewMessageId)
        {
            message.MessageId = Guid.NewGuid().ToString("N");
        }
        else if (!string.IsNullOrEmpty(edit.MessageId))
        {
            message.MessageId = edit.MessageId;
        }

        foreach (var name in edit.RemoveProperties)
        {
            message.ApplicationProperties.Remove(name);
        }

        foreach (var (name, value) in edit.SetProperties)
        {
            message.ApplicationProperties[name] = value;
        }
    }

    private sealed class ReceiverLease(ServiceBusReceiver receiver, int count)
    {
        private int _remaining = count;

        public ServiceBusReceiver Receiver { get; } = receiver;

        /// <summary>Returns true when the last outstanding message was settled.</summary>
        public bool Release() => Interlocked.Decrement(ref _remaining) == 0;
    }

    private ServiceBusReceiver CreateReceiver(EntityPath path, Core.Messaging.SubQueue subQueue, SdkReceiveMode mode)
    {
        var options = new ServiceBusReceiverOptions
        {
            ReceiveMode = mode,
            SubQueue = subQueue switch
            {
                Core.Messaging.SubQueue.DeadLetter => SdkSubQueue.DeadLetter,
                Core.Messaging.SubQueue.TransferDeadLetter => SdkSubQueue.TransferDeadLetter,
                _ => SdkSubQueue.None,
            },
        };

        return path.Kind switch
        {
            EntityKind.Queue => client.CreateReceiver(path.Name, options),
            EntityKind.Subscription => client.CreateReceiver(path.Topic, path.Name, options),
            _ => throw new NotSupportedException($"Cannot receive from a {path.Kind}."),
        };
    }

    private static string SendTarget(EntityPath path) => path.Kind switch
    {
        EntityKind.Queue or EntityKind.Topic => path.Name,
        _ => throw new NotSupportedException($"Cannot send to a {path.Kind}."),
    };

    internal static ServiceBusMessage ToSdkMessage(OutgoingMessage message)
    {
        var sdk = new ServiceBusMessage(message.Body)
        {
            CorrelationId = message.CorrelationId,
            SessionId = message.SessionId,
            Subject = message.Subject,
            ContentType = message.ContentType,
            ReplyTo = message.ReplyTo,
            ReplyToSessionId = message.ReplyToSessionId,
            To = message.To,
        };

        if (message.TimeToLive is { } ttl)
        {
            sdk.TimeToLive = ttl;
        }

        if (message.MessageId is not null)
        {
            sdk.MessageId = message.MessageId;
        }

        foreach (var (key, value) in message.ApplicationProperties)
        {
            sdk.ApplicationProperties[key] = value;
        }

        return sdk;
    }

    internal static ServiceBusMessageView ToView(ServiceBusReceivedMessage m) => new(
        m.SequenceNumber,
        m.MessageId,
        m.CorrelationId,
        m.SessionId,
        m.Subject,
        m.ContentType,
        m.EnqueuedTime,
        m.ScheduledEnqueueTime == default ? null : m.ScheduledEnqueueTime,
        m.DeliveryCount,
        m.DeadLetterReason,
        m.DeadLetterErrorDescription,
        m.ApplicationProperties.ToDictionary(p => p.Key, p => (object?)p.Value),
        m.Body.ToMemory())
    {
        State = m.State switch
        {
            ServiceBusMessageState.Scheduled => MessageState.Scheduled,
            ServiceBusMessageState.Deferred => MessageState.Deferred,
            _ => MessageState.Active,
        },
        ReplyTo = m.ReplyTo,
        ReplyToSessionId = m.ReplyToSessionId,
        To = m.To,

        // The SDK reports TimeSpan.MaxValue when the message sets none and the entity's default applies.
        TimeToLive = m.TimeToLive == TimeSpan.MaxValue || m.TimeToLive <= TimeSpan.Zero ? null : m.TimeToLive,
    };
}
