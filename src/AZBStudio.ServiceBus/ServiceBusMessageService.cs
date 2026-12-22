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
public sealed class ServiceBusMessageService(ServiceBusClient client) : IMessageService
{
    private readonly ConcurrentDictionary<string, (ReceiverLease Lease, ServiceBusReceivedMessage Message)> _locked = new(StringComparer.Ordinal);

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
            switch (action)
            {
                case SettleAction.Complete:
                    await lease.Receiver.CompleteMessageAsync(received, cancellationToken).ConfigureAwait(false);
                    break;
                case SettleAction.Abandon:
                    await lease.Receiver.AbandonMessageAsync(received, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
                case SettleAction.DeadLetter:
                    await lease.Receiver.DeadLetterMessageAsync(received, "ManualDeadLetter", "Dead-lettered from AZBStudio", cancellationToken).ConfigureAwait(false);
                    break;
                case SettleAction.Defer:
                    await lease.Receiver.DeferMessageAsync(received, cancellationToken: cancellationToken).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            if (lease.Release())
            {
                await lease.Receiver.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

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
    /// Finds the given dead-lettered messages, sends a clean copy of each (with <paramref name="edit"/> applied) to the
    /// entity they came from, then completes the dead-lettered original. A subscription's copy goes to its topic, so
    /// every matching subscription receives it. Copies are sent before originals are completed, so a failure
    /// part-way can leave a duplicate but never loses a message.
    /// </summary>
    public async Task<int> ResubmitAsync(
        EntityPath path,
        IReadOnlyList<long> sequenceNumbers,
        MessageEdit? edit = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceNumbers);
        var target = path.Kind == EntityKind.Subscription ? path.Topic! : path.Name;
        var sender = client.CreateSender(target);
        await using (sender.ConfigureAwait(false))
        {
            return await ProcessSelectedAsync(path, Core.Messaging.SubQueue.DeadLetter, sequenceNumbers, async (receiver, hits) =>
            {
                await SendAllAsync(sender, [.. hits.Select(m => CloneForResubmit(m, edit))], cancellationToken).ConfigureAwait(false);
                foreach (var m in hits)
                {
                    await receiver.CompleteMessageAsync(m, cancellationToken).ConfigureAwait(false);
                }
            }, progress, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<int> DeleteAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sequenceNumbers);
        return ProcessSelectedAsync(path, subQueue, sequenceNumbers, async (receiver, hits) =>
        {
            foreach (var m in hits)
            {
                await receiver.CompleteMessageAsync(m, cancellationToken).ConfigureAwait(false);
            }
        }, progress, cancellationToken);
    }

    /// <summary>
    /// Receives with a lock until every wanted message is found or the queue has been read through, handing the
    /// wanted ones to <paramref name="act"/>. Others stay locked while the scan continues (abandoning them at once
    /// would hand them straight back and the scan would never get past them), then are abandoned at the end.
    /// Only use on dead-letter queues: abandoning raises the delivery count, which on an active queue could
    /// dead-letter a message nobody asked to touch.
    /// </summary>
    private async Task<int> ProcessSelectedAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        Func<ServiceBusReceiver, IReadOnlyList<ServiceBusReceivedMessage>, Task> act,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var wanted = sequenceNumbers.ToHashSet();
        if (wanted.Count == 0)
        {
            return 0;
        }

        var receiver = CreateReceiver(path, subQueue, SdkReceiveMode.PeekLock);
        await using (receiver.ConfigureAwait(false))
        {
            var held = new List<ServiceBusReceivedMessage>();
            var seen = new HashSet<long>();
            var done = 0;
            try
            {
                var emptyRounds = 0;
                while (wanted.Count > 0 && emptyRounds < 3)
                {
                    var batch = await receiver.ReceiveMessagesAsync(250, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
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
                    if (hits.Count > 0)
                    {
                        await act(receiver, hits).ConfigureAwait(false);
                        done += hits.Count;
                        progress?.Report(done);
                    }
                }
            }
            finally
            {
                await AbandonAllAsync(receiver, held).ConfigureAwait(false);
            }

            return done;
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

    /// <summary>Sends in as few batches as fit; a message too big for a batch goes alone.</summary>
    private static async Task SendAllAsync(ServiceBusSender sender, IReadOnlyList<ServiceBusMessage> messages, CancellationToken cancellationToken)
    {
        var pending = new Queue<ServiceBusMessage>(messages);
        while (pending.Count > 0)
        {
            using var batch = await sender.CreateMessageBatchAsync(cancellationToken).ConfigureAwait(false);
            while (pending.Count > 0 && batch.TryAddMessage(pending.Peek()))
            {
                pending.Dequeue();
            }

            if (batch.Count == 0)
            {
                await sender.SendMessageAsync(pending.Dequeue(), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await sender.SendMessagesAsync(batch, cancellationToken).ConfigureAwait(false);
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

    internal static ServiceBusMessage CloneForResubmit(ServiceBusReceivedMessage received, MessageEdit? edit = null)
    {
        var copy = new ServiceBusMessage(received);
        copy.ApplicationProperties.Remove("DeadLetterReason");
        copy.ApplicationProperties.Remove("DeadLetterErrorDescription");
        ApplyEdit(copy, edit);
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
        };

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
    };
}
