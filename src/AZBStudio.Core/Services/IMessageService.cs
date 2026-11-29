using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Services;

/// <summary>
/// Messaging for one profile. Implementations hold one long-lived client per profile and
/// create senders and receivers per operation.
/// </summary>
public interface IMessageService : IAsyncDisposable
{
    /// <summary>Peeks without locking, starting at <paramref name="fromSequenceNumber"/>.</summary>
    Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(
        EntityPath path,
        SubQueue subQueue,
        long? fromSequenceNumber,
        int maxMessages,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(
        EntityPath path,
        SubQueue subQueue,
        ReceiveMode mode,
        int maxMessages,
        TimeSpan maxWait,
        CancellationToken cancellationToken = default);

    Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default);

    Task SendAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default);

    /// <summary>Clones dead-lettered messages back to their source entity, then completes the originals.</summary>
    Task<int> ResubmitAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default);

    /// <summary>Empties an entity or one of its sub-queues. Reports the running count deleted.</summary>
    Task<long> PurgeAsync(EntityPath path, SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}
