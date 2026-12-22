using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Services;

/// <summary>
/// Messaging for one profile. Implementations hold one long-lived client per profile and
/// create senders and receivers per operation.
/// </summary>
public interface IMessageService : IAsyncDisposable
{
    /// <summary>Listing, locking and purging the sessions of a session-enabled entity.</summary>
    ISessionService Sessions { get; }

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
    /// Moves messages from <paramref name="source"/> (or its <paramref name="subQueue"/>) to <paramref name="target"/>,
    /// a queue or topic (a subscription's path means its topic). Copy first: each batch of copies is sent, and only
    /// once the broker accepts them are the originals completed, so a failure part-way can leave a message in both
    /// places but never loses one. The messages are found with a locking scan that stops once all are found; on an
    /// active queue the messages it passes over get one more delivery. <paramref name="progress"/> reports the
    /// running count moved. A stop part-way doesn't throw: the result says so. Deferred messages, which the scan never
    /// sees, are fetched by sequence number instead (not in session-enabled entities: see <see cref="SettleDeferredAsync"/>).
    /// </summary>
    Task<TransferResult> MoveAsync(
        EntityPath source,
        SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        EntityPath target,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends copies of already-read messages to <paramref name="target"/> (a subscription's path means its topic),
    /// leaving the originals where they are. Sent in batches; a message the target refuses is reported and the rest
    /// still go, unless the target itself refuses, which stops the run.
    /// </summary>
    Task<TransferResult> CopyAsync(
        EntityPath target,
        IReadOnlyList<ServiceBusMessageView> messages,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Settles deferred messages of a queue or subscription. They are received by sequence number, which is the only
    /// way to reach them, and through their session when <paramref name="requiresSession"/>. Returning to the queue
    /// sends a copy to the queue (or the subscription's topic) before completing the original, with
    /// <paramref name="options"/> applied. Messages that are gone, no longer deferred or in a session another consumer
    /// holds are reported and the rest still go. A stop part-way doesn't throw: the result says so.
    /// </summary>
    Task<TransferResult> SettleDeferredAsync(
        EntityPath path,
        IReadOnlyList<ServiceBusMessageView> messages,
        DeferredAction action,
        bool requiresSession,
        TransferOptions options,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes the given messages from a sub-queue, deferred ones included. Returns how many were found and deleted.</summary>
    Task<int> DeleteAsync(
        EntityPath path,
        SubQueue subQueue,
        IReadOnlyList<long> sequenceNumbers,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Empties an entity or one of its sub-queues. Reports the running count deleted. Deferred and scheduled messages
    /// stay, because receiving never returns them.
    /// </summary>
    Task<long> PurgeAsync(EntityPath path, SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a reader that keeps its link between calls, for reading the same entity over and over (a capture).
    /// By default each call goes through this service's own methods.
    /// </summary>
    IMessageReader OpenReader(EntityPath path) => new PerCallMessageReader(this, path);

    /// <summary>
    /// Opens a sender that keeps its link between calls, for sending to a queue or topic over and over (a bulk send).
    /// By default each call goes through <see cref="SendAsync"/>.
    /// </summary>
    IMessageSender OpenSender(EntityPath path) => new PerCallMessageSender(this, path);
}
