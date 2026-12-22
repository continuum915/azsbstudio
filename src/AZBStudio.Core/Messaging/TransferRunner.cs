namespace AZBStudio.Core.Messaging;

/// <summary>
/// Moves or copies messages one batch at a time, copy first: each batch's copies are sent, and only once the broker
/// has accepted them are the originals completed. A failure part-way can leave a message in both places but never
/// loses one. Kept free of the Service Bus SDK so every failure path can be tested without a broker.
/// </summary>
/// <typeparam name="T">The message type the caller works with (a received SDK message, or a loaded row).</typeparam>
public sealed class TransferRunner<T>
{
    /// <summary>Most messages sent and settled together; small enough to finish well inside a message lock.</summary>
    public const int BatchSize = 100;

    private const int SettleChunk = 50;

    private readonly Func<IReadOnlyList<T>, CancellationToken, Task> _send;
    private readonly Func<T, Task>? _complete;
    private readonly Func<T, Task>? _abandon;
    private readonly Func<T, long> _sequence;
    private readonly Func<Exception, TransferErrorKind> _classify;
    private readonly List<TransferFailure> _failures = [];

    /// <param name="send">Sends the copies of a batch; all or nothing.</param>
    /// <param name="complete">Removes an original after its copy was sent. Null for a copy.</param>
    /// <param name="abandon">Releases an original whose copy failed. Null for a copy.</param>
    /// <param name="sequence">The message's sequence number, for reporting.</param>
    /// <param name="classify">Says whether a send error is about the target or the messages.</param>
    public TransferRunner(
        Func<IReadOnlyList<T>, CancellationToken, Task> send,
        Func<T, Task>? complete,
        Func<T, Task>? abandon,
        Func<T, long> sequence,
        Func<Exception, TransferErrorKind> classify)
    {
        _send = send;
        _complete = complete;
        _abandon = abandon;
        _sequence = sequence;
        _classify = classify;
    }

    public int Done { get; private set; }

    /// <summary>Set when a target error stopped the run; nothing after it was tried.</summary>
    public string? StoppedReason { get; private set; }

    public bool Stopped => StoppedReason is not null;

    public TransferResult Result(IEnumerable<long>? notFound = null) => new(
        Done,
        [.. _failures, .. (notFound ?? []).Select(s => new TransferFailure(s, TransferProblem.NotFound, "No longer there, or held by another receiver"))],
        StoppedReason)
    {
        Cancelled = Cancelled,
    };

    /// <summary>
    /// Runs every message through in batches of <see cref="BatchSize"/>. Cancellation is checked only between batches:
    /// once a batch's copies are sent its originals are always completed, so Stop never leaves a batch half done.
    /// A stopped run doesn't throw; <see cref="Cancelled"/> says so and the rest are released.
    /// </summary>
    public async Task RunAsync(IReadOnlyList<T> messages, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        foreach (var batch in messages.Chunk(BatchSize))
        {
            if (Stopped)
            {
                await AbandonAsync(batch).ConfigureAwait(false);
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                await AbandonAsync(batch).ConfigureAwait(false);
                continue;
            }

            await RunBatchAsync(batch).ConfigureAwait(false);
            progress?.Report(Done);
        }

        Cancelled |= cancellationToken.IsCancellationRequested;
    }

    /// <summary>The run was stopped part-way; what was done stays done.</summary>
    public bool Cancelled { get; set; }

    /// <summary>
    /// Sends one batch and settles its originals. The send isn't cancellable: stopping between a send and its
    /// completes would leave every message of the batch in both places.
    /// </summary>
    private async Task RunBatchAsync(T[] batch)
    {
        try
        {
            await _send(batch, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A send split over several broker batches can fail after the first ones went: those are settled as sent.
            var sent = ex is PartialSendException partial ? Math.Clamp(partial.SentCount, 0, batch.Length) : 0;
            var cause = ex is PartialSendException { InnerException: { } inner } ? inner : ex;
            if (sent > 0)
            {
                await CompleteAsync([.. batch.Take(sent)]).ConfigureAwait(false);
            }

            T[] rest = [.. batch.Skip(sent)];
            if (rest.Length == 0)
            {
                return;
            }

            if (_classify(cause) == TransferErrorKind.Target || rest.Length == 1)
            {
                await FailAsync(rest, cause).ConfigureAwait(false);
                return;
            }

            // Nothing of the rest was sent: try them one at a time to find the messages at fault.
            foreach (var one in rest)
            {
                if (Stopped)
                {
                    await AbandonAsync([one]).ConfigureAwait(false);
                    continue;
                }

                await RunBatchAsync([one]).ConfigureAwait(false);
            }

            return;
        }

        await CompleteAsync(batch).ConfigureAwait(false);
    }

    private async Task FailAsync(T[] batch, Exception ex)
    {
        var reason = ex.Message;
        if (_classify(ex) == TransferErrorKind.Target)
        {
            StoppedReason = reason;
        }

        _failures.AddRange(batch.Select(m => new TransferFailure(_sequence(m), TransferProblem.SendFailed, reason)));
        await AbandonAsync(batch).ConfigureAwait(false);
    }

    private async Task CompleteAsync(T[] batch)
    {
        if (_complete is null)
        {
            Done += batch.Length;
            return;
        }

        foreach (var chunk in batch.Chunk(SettleChunk))
        {
            var outcomes = await Task.WhenAll(chunk.Select(async m =>
            {
                try
                {
                    await _complete(m).ConfigureAwait(false);
                    return null;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return new TransferFailure(_sequence(m), TransferProblem.CopiedNotRemoved, ex.Message);
                }
            })).ConfigureAwait(false);

            foreach (var outcome in outcomes)
            {
                if (outcome is null)
                {
                    Done++;
                }
                else
                {
                    _failures.Add(outcome);
                }
            }
        }
    }

    private async Task AbandonAsync(T[] batch)
    {
        if (_abandon is null)
        {
            return;
        }

        foreach (var chunk in batch.Chunk(SettleChunk))
        {
            await Task.WhenAll(chunk.Select(async m =>
            {
                try
                {
                    await _abandon(m).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The lock may have expired already, which releases the message anyway.
                }
            })).ConfigureAwait(false);
        }
    }
}
