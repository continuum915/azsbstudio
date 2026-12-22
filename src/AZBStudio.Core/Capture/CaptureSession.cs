using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;

namespace AZBStudio.Core.Capture;

/// <summary>Timings and limits of a capture; tests shorten them.</summary>
public sealed record CaptureOptions
{
    /// <summary>How long a queue capture waits after finding nothing new.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>How long one receive on the temporary subscription waits. Stopping can take this long.</summary>
    public TimeSpan ReceiveWait { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan MaxRetry { get; init; } = TimeSpan.FromSeconds(30);

    public int MaxMessages { get; init; } = 20_000;

    public long MaxBytes { get; init; } = 256L * 1024 * 1024;
}

/// <summary>
/// Records new messages on a topic or queue without taking them from anyone.
/// A topic gets a temporary subscription, which receives its own copy of every message, so the record is complete.
/// Service Bus can't copy a queue's messages, so a queue is peeked over and over: a message that's consumed between two
/// peeks isn't seen. Queue sequence numbers have no gaps, so a jump tells how many were missed.
/// </summary>
public sealed class CaptureSession : IAsyncDisposable
{
    /// <summary>
    /// The temporary subscription deletes itself after this long without a read, in case the app can't
    /// (Service Bus allows 5 minutes or more). The emulator ignores this, so leftovers are also removed on connect.
    /// </summary>
    public static readonly TimeSpan IdleDelete = TimeSpan.FromMinutes(10);

    private const int ReceiveBatch = 100;
    private const int PeekPage = 250;

    /// <summary>A tail is about now, so its subscription doesn't hold on to messages for long if reading stops.</summary>
    private static readonly TimeSpan TailTimeToLive = TimeSpan.FromMinutes(5);

    private readonly IEntityManager _entities;
    private readonly IMessageService _messages;
    private readonly ICaptureStore _store;
    private readonly ConnectionProfile? _profile;
    private readonly CaptureOptions _options;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _stop = new();
    private readonly List<CaptureNote> _notes = [];
    private ICaptureWriter? _writer;
    private Task? _run;
    private bool _subscriptionRemoved;
    private long _bytes;
    private DateTimeOffset _lastRead;

    public CaptureSession(
        CaptureInfo info,
        IEntityManager entities,
        IMessageService messages,
        ICaptureStore store,
        ConnectionProfile? profile = null,
        CaptureOptions? options = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(info);
        if (info.Path.Kind is not (EntityKind.Topic or EntityKind.Queue) && !(info.IsTail && info.Path.Kind == EntityKind.Subscription))
        {
            throw new ArgumentException("Only topics and queues can be captured.", nameof(info));
        }

        Info = info;
        _entities = entities;
        _messages = messages;
        _store = store;
        _profile = profile;
        _options = options ?? new CaptureOptions();
        _time = time ?? TimeProvider.System;
    }

    public CaptureInfo Info { get; }

    public CaptureState State { get; private set; } = CaptureState.Starting;

    public int Count { get; private set; }

    /// <summary>Queue messages that came and went between two peeks, from jumps in the sequence numbers.</summary>
    public long Missed { get; private set; }

    /// <summary>
    /// A queue with nothing in it when this started: the first message seen has no number to be compared with, so ones
    /// that went by before it aren't in <see cref="Missed"/>.
    /// </summary>
    public bool StartedEmpty { get; private set; }

    public string? Error { get; private set; }

    public DateTimeOffset? StoppedAt { get; private set; }

    public IReadOnlyList<CaptureNote> Notes => _notes;

    public bool IsRunning => State is not (CaptureState.Stopped or CaptureState.Failed);

    /// <summary>New messages, oldest first, already saved. Raised on the context <see cref="Start"/> was called on.</summary>
    public event EventHandler<IReadOnlyList<ServiceBusMessageView>>? Captured;

    /// <summary>The state, counts or notes changed.</summary>
    public event EventHandler? Changed;

    public void Start() => _run ??= RunAsync();

    /// <summary>Stops, reads what already arrived, and removes the temporary subscription.</summary>
    public async Task StopAsync()
    {
        if (IsRunning)
        {
            SetState(CaptureState.Stopping);
            await _stop.CancelAsync().ConfigureAwait(true);
        }

        await (_run ?? Task.CompletedTask).ConfigureAwait(true);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(true);
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        try
        {
            try
            {
                // A tail that only peeks has nothing to write down.
                _writer = Info.IsTail && !Info.IsTopic ? null : await _store.CreateAsync(Info).ConfigureAwait(true);
            }
            catch (Exception ex) when (Info.IsTail && ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Failure("Couldn't note a live tail's temporary subscription", ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                await NoteAsync($"Couldn't save to disk, so this capture is only kept while the app is open. {ex.Message}").ConfigureAwait(true);
            }

            await (Info.IsTopic ? CaptureTopicAsync() : CaptureQueueAsync()).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // Any failure ends the capture with its reason; what was captured stays.
        catch (Exception ex)
        {
            Error = ErrorMessages.Describe(ex, _profile);
        }
#pragma warning restore CA1031

        StoppedAt = _time.GetUtcNow();
        if (_writer is { } writer)
        {
            if (Error is not null)
            {
                await NoteAsync(Error).ConfigureAwait(true);
            }

            await SaveAsync(w => w.StopAsync(StoppedAt.Value, Missed)).ConfigureAwait(true);
            await writer.DisposeAsync().ConfigureAwait(true);
            _writer = null;
        }

        if (Info.IsTail && _subscriptionRemoved)
        {
            await ForgetTailAsync().ConfigureAwait(true);
        }

        SetState(Error is null ? CaptureState.Stopped : CaptureState.Failed);
    }

    /// <summary>The file only named the temporary subscription, which is gone.</summary>
    private async Task ForgetTailAsync()
    {
        try
        {
            await _store.DeleteAsync(Info).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Failure("Couldn't delete a live tail's file", ex);
        }
    }

    // ---- Topics ----

    private async Task CaptureTopicAsync()
    {
        var subscription = EntityPath.SubscriptionPath(Info.Path.Name, CaptureSubscription.NewName());
        var seen = new RecentNumbers();
        var created = false;
        await SaveAsync(w => w.SubscriptionAsync(subscription.Name)).ConfigureAwait(true);
        try
        {
            await CreateSubscriptionAsync(subscription, _stop.Token).ConfigureAwait(true);
            created = true;
            _lastRead = _time.GetUtcNow();
            var retry = _options.FirstRetry;
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    var reader = _messages.OpenReader(subscription);
                    await using (reader.ConfigureAwait(true))
                    {
                        SetState(CaptureState.Recording);
                        while (!_stop.IsCancellationRequested && !IsFull)
                        {
                            await ReadSubscriptionAsync(reader, seen).ConfigureAwait(true);
                            retry = _options.FirstRetry;
                        }

                        if (!IsFull)
                        {
                            await ReadRestAsync(reader, seen).ConfigureAwait(true);
                        }
                    }

                    if (IsFull)
                    {
                        await NoteFullAsync().ConfigureAwait(true);
                        return;
                    }
                }
#pragma warning disable CA1031 // Retried: a long capture has to survive a dropped connection.
                catch (Exception ex) when (!IsStop(ex))
                {
                    if (_stop.IsCancellationRequested)
                    {
                        await NoteAsync($"The last read failed, so messages sent just before the stop may be missing. {ErrorMessages.Describe(ex, _profile)}").ConfigureAwait(true);
                        return;
                    }

                    SetReconnecting(ex);
                    await Task.Delay(retry, _time, _stop.Token).ConfigureAwait(true);
                    retry = Longer(retry);
                    await RestoreSubscriptionAsync(subscription, seen).ConfigureAwait(true);
                }
#pragma warning restore CA1031
            }
        }
        finally
        {
            await DeleteSubscriptionAsync(subscription, created).ConfigureAwait(true);
        }
    }

    /// <summary>Reads one batch. It's saved before it's completed, so a crash repeats messages rather than losing them.</summary>
    private async Task<bool> ReadSubscriptionAsync(IMessageReader reader, RecentNumbers seen)
    {
        // Not cancelled by Stop: messages locked by a cancelled receive would be lost with the subscription.
        var batch = await reader.ReceiveAsync(ReceiveBatch, _options.ReceiveWait).ConfigureAwait(true);
        _lastRead = _time.GetUtcNow();
        if (batch.Count == 0)
        {
            return false;
        }

        await RecordAsync([.. batch.Where(m => seen.Add(m.SequenceNumber)).OrderBy(m => m.SequenceNumber).Select(m => m with { LockToken = null })]).ConfigureAwait(true);
        await reader.CompleteAsync(batch).ConfigureAwait(true);
        return true;
    }

    /// <summary>
    /// Records messages sent just before Stop. Peeked, not received: a receive can come back empty while messages
    /// are still on their way, and the subscription is about to be deleted anyway.
    /// </summary>
    private async Task ReadRestAsync(IMessageReader reader, RecentNumbers seen)
    {
        long? from = null;
        while (!IsFull)
        {
            var page = await reader.PeekAsync(from, PeekPage).ConfigureAwait(true);
            if (page.Count == 0)
            {
                return;
            }

            from = page.Max(m => m.SequenceNumber) + 1;
            await RecordAsync([.. page.Where(m => seen.Add(m.SequenceNumber))]).ConfigureAwait(true);
        }
    }

    private Task<EntityDescriptor> CreateSubscriptionAsync(EntityPath subscription, CancellationToken cancellationToken) =>
        _entities.CreateAsync(EntityDescriptor.From(subscription, new SubscriptionSettings
        {
            AutoDeleteOnIdle = IdleDelete,
            DefaultMessageTimeToLive = Info.IsTail ? TailTimeToLive : TimeSpan.FromHours(1),
            LockDuration = TimeSpan.FromMinutes(1),
            UserMetadata = Info.IsTail
                ? "Temporary: an AZBStudio live tail. Removed when it stops."
                : "Temporary: an AZBStudio message capture. Removed when the capture stops.",
            Rules = Info.Rules switch
            {
                null => [new RuleSettings("capture", string.IsNullOrWhiteSpace(Info.Filter) ? FilterSettings.True : FilterSettings.Sql(Info.Filter))],
                [] => [new RuleSettings("none", FilterSettings.False)],
                var copied => copied,
            },
        }), cancellationToken);

    /// <summary>
    /// After a failed read: carries on if the subscription is still there (it kept everything sent meanwhile), or
    /// adds it again and notes the gap. Failing here too just means another retry, unless the topic is gone.
    /// </summary>
    private async Task RestoreSubscriptionAsync(EntityPath subscription, RecentNumbers seen)
    {
        EntityDescriptor? topic;
        try
        {
            if (await _entities.GetAsync(subscription, _stop.Token).ConfigureAwait(true) is not null)
            {
                return;
            }

            topic = await _entities.GetAsync(Info.Path, _stop.Token).ConfigureAwait(true);
            if (topic is not null)
            {
                await CreateSubscriptionAsync(subscription, _stop.Token).ConfigureAwait(true);
                seen.Clear();
                await NoteAsync($"The temporary subscription was gone, so nothing sent between {Clock(_lastRead)} and {Clock(_time.GetUtcNow())} was captured.").ConfigureAwait(true);
                _lastRead = _time.GetUtcNow();
            }
        }
#pragma warning disable CA1031 // Still unreachable; the caller tries again.
        catch (Exception ex) when (!IsStop(ex))
        {
            return;
        }
#pragma warning restore CA1031

        if (topic is null)
        {
            throw new InvalidOperationException($"Topic {Info.Path.Name} no longer exists.");
        }
    }

    private async Task DeleteSubscriptionAsync(EntityPath subscription, bool created)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (await _entities.GetAsync(subscription, timeout.Token).ConfigureAwait(true) is not null)
            {
                await _entities.DeleteAsync(subscription, timeout.Token).ConfigureAwait(true);
            }

            _subscriptionRemoved = true;
            await SaveAsync(w => w.SubscriptionRemovedAsync()).ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Service Bus removes it itself once idle.
        catch (Exception) when (created)
        {
            await NoteAsync($"Couldn't remove the temporary subscription {subscription.Name}. AZBStudio tries again the next time it connects, and Azure deletes it after {IdleDelete.TotalMinutes:0} minutes without use.").ConfigureAwait(true);
        }
        catch (Exception)
        {
            // It was most likely never added; the error that ended the capture says why.
        }
#pragma warning restore CA1031
    }

    // ---- Queues ----

    private async Task CaptureQueueAsync()
    {
        long? next = null;
        var started = false;
        var retry = _options.FirstRetry;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var reader = _messages.OpenReader(Info.Path);
                await using (reader.ConfigureAwait(true))
                {
                    if (!started)
                    {
                        next = await FindEndAsync(reader, _stop.Token).ConfigureAwait(true);
                        started = true;
                        StartedEmpty = next is null;
                    }

                    SetState(CaptureState.Recording);
                    while (!_stop.IsCancellationRequested)
                    {
                        var page = await reader.PeekAsync(next, PeekPage, _stop.Token).ConfigureAwait(true);
                        retry = _options.FirstRetry;
                        List<ServiceBusMessageView> fresh = [.. page.Where(m => next is null || m.SequenceNumber >= next).OrderBy(m => m.SequenceNumber)];
                        if (fresh.Count == 0)
                        {
                            await Task.Delay(_options.PollInterval, _time, _stop.Token).ConfigureAwait(true);
                            continue;
                        }

                        ThrowIfPartitioned(fresh[^1].SequenceNumber);

                        // The first message seen in a queue that was empty has nothing to be compared with.
                        var expected = next ?? fresh[0].SequenceNumber;
                        Missed += fresh[^1].SequenceNumber - expected + 1 - fresh.Count;
                        next = fresh[^1].SequenceNumber + 1;
                        await RecordAsync(fresh).ConfigureAwait(true);
                        if (IsFull)
                        {
                            await NoteFullAsync().ConfigureAwait(true);
                            return;
                        }
                    }
                }
            }
#pragma warning disable CA1031 // Retried: a long capture has to survive a dropped connection.
            catch (Exception ex) when (!IsStop(ex) && ex is not NotSupportedException)
            {
                if (!started)
                {
                    throw;
                }

                SetReconnecting(ex);
                await Task.Delay(retry, _time, _stop.Token).ConfigureAwait(true);
                retry = Longer(retry);
                await ThrowIfQueueGoneAsync().ConfigureAwait(true);
            }
#pragma warning restore CA1031
        }
    }

    /// <summary>
    /// The sequence number after the newest message, or null for an empty queue. Peeking from a number returns the
    /// first message at or after it, so this halves the range instead of reading a long backlog.
    /// </summary>
    internal static async Task<long?> FindEndAsync(IMessageReader reader, CancellationToken cancellationToken)
    {
        async Task<long?> FirstFromAsync(long from) =>
            (await reader.PeekAsync(from, 1, cancellationToken).ConfigureAwait(true)) is [var m, ..] ? m.SequenceNumber : null;

        if (await FirstFromAsync(0).ConfigureAwait(true) is not { } last)
        {
            return null;
        }

        ThrowIfPartitioned(last);
        long step = 1024;
        long empty;
        while (true)
        {
            empty = last + step;
            if (await FirstFromAsync(empty).ConfigureAwait(true) is not { } found)
            {
                break;
            }

            last = found;
            step *= 2;
        }

        // Something is at `last`; nothing was at `empty` or after it.
        while (empty - last > 1)
        {
            var middle = last + ((empty - last) / 2);
            if (await FirstFromAsync(middle).ConfigureAwait(true) is { } found)
            {
                // At or past `empty` means it arrived during the search: everything below is older than that.
                if (found >= empty)
                {
                    return empty;
                }

                last = found;
            }
            else
            {
                empty = middle;
            }
        }

        return last + 1;
    }

    /// <summary>
    /// A partitioned queue numbers each partition separately (the top 16 bits say which), so following one number
    /// upwards would skip most of the queue without any sign of it.
    /// </summary>
    private static void ThrowIfPartitioned(long sequenceNumber)
    {
        if (sequenceNumber >> 48 != 0)
        {
            throw new NotSupportedException(PartitionedText);
        }
    }

    public const string PartitionedText = "Partitioned queues can't be captured: each partition numbers its messages separately, so new ones can't be followed by peeking.";

    private async Task ThrowIfQueueGoneAsync()
    {
        try
        {
            if (await _entities.GetAsync(Info.Path, _stop.Token).ConfigureAwait(true) is not null)
            {
                return;
            }
        }
#pragma warning disable CA1031 // Still unreachable; the caller tries again.
        catch (Exception ex) when (!IsStop(ex))
        {
            return;
        }
#pragma warning restore CA1031

        throw new NotSupportedException($"{(Info.Path.Kind == EntityKind.Queue ? "Queue" : "Subscription")} {Info.Path} no longer exists.");
    }

    // ---- Shared ----

    private bool IsFull => Count >= _options.MaxMessages || _bytes >= _options.MaxBytes;

    private Task NoteFullAsync() =>
        NoteAsync($"Stopped at the limit for one capture ({_options.MaxMessages:N0} messages or {_options.MaxBytes / (1024 * 1024):N0} MB). Start another to carry on.");

    private async Task RecordAsync(List<ServiceBusMessageView> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        if (!Info.IsTail)
        {
            await SaveAsync(w => w.AppendAsync(messages, Missed)).ConfigureAwait(true);
        }

        Count += messages.Count;
        _bytes += messages.Sum(m => (long)m.Body.Length);
        Captured?.Invoke(this, messages);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private async Task NoteAsync(string text)
    {
        var note = new CaptureNote(_time.GetUtcNow(), text);
        _notes.Add(note);
        await SaveAsync(w => w.NoteAsync(note)).ConfigureAwait(true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Writes to disk. A full or missing disk is noted once, and the capture carries on in memory.</summary>
    private async Task SaveAsync(Func<ICaptureWriter, Task> write)
    {
        if (_writer is not { } writer)
        {
            return;
        }

        try
        {
            await write(writer).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _writer = null;
            _notes.Add(new CaptureNote(_time.GetUtcNow(), $"Couldn't save to disk, so later messages are only kept while the app is open. {ex.Message}"));
            try
            {
                await writer.DisposeAsync().ConfigureAwait(true);
            }
            catch (IOException)
            {
            }
        }
    }

    private void SetReconnecting(Exception ex)
    {
        Error = null;
        LastProblem = ErrorMessages.Describe(ex, _profile);
        SetState(CaptureState.Reconnecting);
    }

    /// <summary>Why the capture is reconnecting.</summary>
    public string? LastProblem { get; private set; }

    private void SetState(CaptureState state)
    {
        // A read that finishes after Stop was pressed mustn't show the capture as recording again.
        if (state == State || (State == CaptureState.Stopping && state is CaptureState.Recording or CaptureState.Reconnecting))
        {
            return;
        }

        State = state;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Cancelled by Stop. A cancellation the SDK raises for its own timeouts is a failure to retry.</summary>
    private bool IsStop(Exception ex) => ex is OperationCanceledException && _stop.IsCancellationRequested;

    private TimeSpan Longer(TimeSpan retry) => retry * 2 < _options.MaxRetry ? retry * 2 : _options.MaxRetry;

    private static string Clock(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.CurrentCulture);

    /// <summary>
    /// The sequence numbers read lately, to drop a message delivered twice. That happens within a lock's length, so the
    /// oldest are forgotten and a tail left open for days doesn't grow.
    /// </summary>
    private sealed class RecentNumbers
    {
        private const int Capacity = 100_000;

        private readonly HashSet<long> _set = [];
        private readonly Queue<long> _order = [];

        public bool Add(long number)
        {
            if (!_set.Add(number))
            {
                return false;
            }

            _order.Enqueue(number);
            if (_order.Count > Capacity)
            {
                _set.Remove(_order.Dequeue());
            }

            return true;
        }

        public void Clear()
        {
            _set.Clear();
            _order.Clear();
        }
    }
}
