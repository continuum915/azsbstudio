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

    /// <summary>
    /// Schedules messages on a queue or topic for <paramref name="enqueueAt"/>. Returns their sequence numbers, which
    /// are what cancelling needs (a topic's are the topic's own, not a subscription's).
    /// </summary>
    Task<IReadOnlyList<long>> ScheduleAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, DateTimeOffset enqueueAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cancels scheduled messages on a queue or topic (a subscription's path means its topic). Returns how many were
    /// cancelled; ones already enqueued or cancelled are skipped where the broker says so.
    /// </summary>
    Task<int> CancelScheduledAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default);

    /// <summary>
    /// Clones dead-lettered messages back to their source entity (a subscription's go to its topic), applying
    /// <paramref name="edit"/> to each copy, then completes the originals. Returns how many were moved;
    /// <paramref name="progress"/> reports the running count.
    /// </summary>
    Task<int> ResubmitAsync(
        EntityPath path,
        IReadOnlyList<long> sequenceNumbers,
        MessageEdit? edit = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the given messages from a sub-queue. Returns how many were found and deleted.</summary>
    Task<int> DeleteAsync(
        EntityPath path,
        SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Empties an entity or one of its sub-queues. Reports the running count deleted.</summary>
    Task<long> PurgeAsync(EntityPath path, SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a reader that keeps its link between calls, for reading the same entity over and over (a capture).
    /// By default each call goes through this service's own methods.
    /// </summary>
    IMessageReader OpenReader(EntityPath path) => new PerCallMessageReader(this, path);
}
