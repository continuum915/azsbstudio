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

    // TODO(M3): keep peek-locked receivers alive until settled, so lock tokens stay valid.
    public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(
        EntityPath path,
        Core.Messaging.SubQueue subQueue,
        Core.Messaging.ReceiveMode mode,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Receive lands in milestone M3.");

    public Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Settle lands in milestone M3.");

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

    public Task<int> ResubmitAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Resubmit lands in milestone M3.");

    // TODO(M3): try batch delete (PurgeMessagesAsync) first, fall back to receive-and-delete loops.
    public Task<long> PurgeAsync(EntityPath path, Core.Messaging.SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Purge lands in milestone M3.");

    public ValueTask DisposeAsync() => client.DisposeAsync();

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
        m.Body.ToMemory());
}
