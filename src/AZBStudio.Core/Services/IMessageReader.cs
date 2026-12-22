using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Services;

/// <summary>Reads one entity repeatedly over one open link.</summary>
public interface IMessageReader : IAsyncDisposable
{
    /// <summary>Peeks without locking, starting at <paramref name="fromSequenceNumber"/> (null: the oldest message).</summary>
    Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default);

    /// <summary>Receives with a lock, waiting up to <paramref name="maxWait"/> for the first message.</summary>
    Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default);

    /// <summary>Completes messages this reader received. One whose lock was lost is skipped: it will be delivered again.</summary>
    Task CompleteAsync(IReadOnlyList<ServiceBusMessageView> messages, CancellationToken cancellationToken = default);
}

/// <summary>A reader over the service's one-shot methods.</summary>
internal sealed class PerCallMessageReader(IMessageService messages, EntityPath path) : IMessageReader
{
    public Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default) =>
        messages.PeekAsync(path, SubQueue.None, fromSequenceNumber, maxMessages, cancellationToken);

    public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default) =>
        messages.ReceiveAsync(path, SubQueue.None, ReceiveMode.PeekLock, maxMessages, maxWait, cancellationToken);

    public async Task CompleteAsync(IReadOnlyList<ServiceBusMessageView> received, CancellationToken cancellationToken = default)
    {
        foreach (var message in received)
        {
            await messages.SettleAsync(message, SettleAction.Complete, cancellationToken).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
