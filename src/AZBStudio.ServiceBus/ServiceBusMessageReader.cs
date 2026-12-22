using System.Collections.Concurrent;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;

namespace AZBStudio.ServiceBus;

/// <summary>One receiver kept open, so reading the same entity several times a second doesn't open a link each time.</summary>
internal sealed class ServiceBusMessageReader(ServiceBusReceiver receiver) : IMessageReader
{
    private readonly ConcurrentDictionary<string, ServiceBusReceivedMessage> _locked = new(StringComparer.Ordinal);

    public async Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default)
    {
        // Without a sequence number the SDK carries on from this receiver's last peek, not from the oldest message.
        var page = await receiver.PeekMessagesAsync(maxMessages, fromSequenceNumber ?? 0, cancellationToken).ConfigureAwait(false);
        return [.. page.Select(ServiceBusMessageService.ToView)];
    }

    public async Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        var batch = await receiver.ReceiveMessagesAsync(maxMessages, maxWait, cancellationToken).ConfigureAwait(false);
        var views = new List<ServiceBusMessageView>(batch.Count);
        foreach (var m in batch)
        {
            _locked[m.LockToken] = m;
            views.Add(ServiceBusMessageService.ToView(m) with { LockToken = m.LockToken });
        }

        return views;
    }

    public Task CompleteAsync(IReadOnlyList<ServiceBusMessageView> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        return Task.WhenAll(messages.Select(async view =>
        {
            if (view.LockToken is null || !_locked.TryRemove(view.LockToken, out var message))
            {
                return;
            }

            try
            {
                await receiver.CompleteMessageAsync(message, cancellationToken).ConfigureAwait(false);
            }
            catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessageLockLost)
            {
            }
        }));
    }

    public ValueTask DisposeAsync() => receiver.DisposeAsync();
}
