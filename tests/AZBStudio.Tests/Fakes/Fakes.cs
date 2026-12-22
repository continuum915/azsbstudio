using System.Runtime.CompilerServices;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests.Fakes;

internal sealed class FakeProfileStore(params ConnectionProfile[] profiles) : IProfileStore
{
    public List<ConnectionProfile> Saved { get; private set; } = [.. profiles];

    public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConnectionProfile>>(Saved.ToList());

    public Task SaveAsync(IReadOnlyList<ConnectionProfile> profiles, CancellationToken cancellationToken = default)
    {
        Saved = [.. profiles];
        return Task.CompletedTask;
    }
}

internal sealed class FakeDialogService : IDialogService
{
    public bool ConfirmResult { get; set; } = true;

    public Func<ProfileEditorViewModel, Task>? OnEditProfile { get; set; }

    public Func<EntityEditorViewModel, Task>? OnEditEntity { get; set; }

    public List<string> Errors { get; } = [];

    public List<string> Confirmations { get; } = [];

    /// <summary>What each confirmation asked to be typed (null when nothing).</summary>
    public List<string?> TypedConfirmations { get; } = [];

    public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? typedConfirmation = null)
    {
        Confirmations.Add(message);
        TypedConfirmations.Add(typedConfirmation);
        return Task.FromResult(ConfirmResult);
    }

    public Task ShowErrorAsync(string title, string message)
    {
        Errors.Add(message);
        return Task.CompletedTask;
    }

    public List<string> Copied { get; } = [];

    public Task CopyTextAsync(string text)
    {
        Copied.Add(text);
        return Task.CompletedTask;
    }

    public Task EditProfileAsync(ProfileEditorViewModel editor) => OnEditProfile?.Invoke(editor) ?? Task.CompletedTask;

    public Task EditEntityAsync(EntityEditorViewModel editor) => OnEditEntity?.Invoke(editor) ?? Task.CompletedTask;

    /// <summary>Fills in the add-by-name dialog and presses Add; leave null to cancel.</summary>
    public Func<AddEntityViewModel, Task>? OnAddEntity { get; set; }

    public Task AddEntityAsync(AddEntityViewModel dialog) => OnAddEntity?.Invoke(dialog) ?? Task.CompletedTask;

    public int LogsOpened { get; private set; }

    public Task OpenLogAsync()
    {
        LogsOpened++;
        return Task.CompletedTask;
    }

    public string? PickedFile { get; set; }

    public Task<string?> PickFileAsync(string title, string filterName, string pattern) => Task.FromResult(PickedFile);

    public string? SaveFile { get; set; }

    public Task<string?> PickSaveFileAsync(string title, string suggestedName, string filterName, string pattern) => Task.FromResult(SaveFile);

    /// <summary>What the next prompt answers; null cancels.</summary>
    public string? PromptAnswer { get; set; }

    public List<string> Prompts { get; } = [];

    public Task<string?> PromptAsync(string title, string message, string confirmLabel, string initialText)
    {
        Prompts.Add(initialText);
        return Task.FromResult(PromptAnswer);
    }

    /// <summary>Edits the message editor as a user would; leave null to cancel.</summary>
    /// <summary>Plays the move dialog: pick a target, set options, and confirm (or not).</summary>
    public Action<MoveMessagesViewModel>? OnMoveMessages { get; set; }

    public Task MoveMessagesAsync(MoveMessagesViewModel dialog)
    {
        OnMoveMessages?.Invoke(dialog);
        return Task.CompletedTask;
    }

    public Action<MessageEditorViewModel>? OnEditMessage { get; set; }

    public Task EditMessageAsync(MessageEditorViewModel editor)
    {
        if (OnEditMessage is not null)
        {
            OnEditMessage(editor);
            editor.SaveCommand.Execute(null);
        }

        return Task.CompletedTask;
    }
}

internal sealed class FakeConnectionService(params EntityDescriptor[] entities) : IConnectionService
{
    public List<(ConnectionProfile Profile, string? Secret)> Tests { get; } = [];

    public ConnectionTestResult TestResult { get; set; } = ConnectionTestResult.Ok("Connected", TimeSpan.Zero);

    public Exception? ConnectError { get; set; }

    public FakeEntityManager Entities { get; } = new(entities);

    public FakeMessageService Messages { get; } = new();

    public Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, string? secret = null, CancellationToken cancellationToken = default)
    {
        Tests.Add((profile, secret));
        return Task.FromResult(TestResult);
    }

    /// <summary>Awaited before a connect returns, so a test can hold one in flight or fail one profile only.</summary>
    public Func<ConnectionProfile, Task>? BeforeConnect { get; set; }

    public async Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
    {
        if (BeforeConnect is not null)
        {
            await BeforeConnect(profile).ConfigureAwait(false);
        }

        return ConnectError is not null
            ? throw ConnectError
            : new FakeConnection(profile, Entities, Messages);
    }

    private sealed class FakeConnection(ConnectionProfile profile, IEntityManager entities, IMessageService messages) : IProfileConnection
    {
        public ConnectionProfile Profile { get; } = profile;

        public IEntityManager Entities { get; } = entities;

        public IMessageService Messages { get; } = messages;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeEntityManager(IEnumerable<EntityDescriptor> entities) : IEntityManager
{
    public List<EntityDescriptor> All { get; } = [.. entities];

    public Dictionary<EntityPath, EntityRuntimeCounts> Counts { get; } = [];

    public int ListCalls { get; private set; }

    /// <summary>What listing the queues throws.</summary>
    public Exception? ListError { get; set; }

    /// <summary>What asking for the namespace throws.</summary>
    public Exception? NamespaceError { get; set; }

    public NamespaceInfo? Namespace { get; set; }

    public Task<NamespaceInfo?> GetNamespaceAsync(CancellationToken cancellationToken = default) =>
        NamespaceError is not null ? Task.FromException<NamespaceInfo?>(NamespaceError) : Task.FromResult(Namespace);

    public async IAsyncEnumerable<EntityDescriptor> ListQueuesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ListCalls++;
        if (ListError is not null)
        {
            throw ListError;
        }

        foreach (var e in All.Where(e => e.Path.Kind == EntityKind.Queue).ToList())
        {
            await Task.Yield();
            yield return e;
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListTopicsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var e in All.Where(e => e.Path.Kind == EntityKind.Topic).ToList())
        {
            await Task.Yield();
            yield return e;
        }
    }

    /// <summary>Topics whose subscription listing throws.</summary>
    public HashSet<string> FailingTopics { get; } = [];

    public int RuleCalls;

    public async IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(string topic, bool includeRules, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (FailingTopics.Contains(topic))
        {
            throw new InvalidOperationException($"Listing {topic} failed.");
        }

        foreach (var e in All.Where(e => e.Path.Kind == EntityKind.Subscription && e.Path.Topic == topic).ToList())
        {
            await Task.Yield();
            yield return includeRules || e.Settings is not SubscriptionSettings s ? e : EntityDescriptor.From(e.Path, s with { Rules = [] });
        }
    }

    public async Task<IReadOnlyList<RuleSettings>> GetRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref RuleCalls);
        await Task.Yield();
        return All.FirstOrDefault(e => e.Path == EntityPath.SubscriptionPath(topic, subscription))?.Settings is SubscriptionSettings s ? s.Rules : [];
    }

    public async IAsyncEnumerable<EntityDescriptor> ListRulesAsync(string topic, string subscription, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var e in All.Where(e => e.Path.Kind == EntityKind.Rule && e.Path.Topic == topic && e.Path.Subscription == subscription).ToList())
        {
            await Task.Yield();
            yield return e;
        }
    }

    /// <summary>Paths whose get throws (a timeout or an auth error, not "not found").</summary>
    public HashSet<EntityPath> FailingGets { get; } = [];

    /// <summary>Awaited before a get returns, so a test can hold it in flight.</summary>
    public Func<EntityPath, Task>? BeforeGet { get; set; }

    public async Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        if (BeforeGet is not null)
        {
            await BeforeGet(path);
        }

        if (FailingGets.Contains(path))
        {
            throw new TimeoutException($"Getting {path} timed out.");
        }

        return All.FirstOrDefault(e => e.Path == path);
    }

    /// <summary>Paths whose count fetch says the entity doesn't exist.</summary>
    public HashSet<EntityPath> CountsNotFound { get; } = [];

    public Task<EntityRuntimeCounts> GetRuntimeCountsAsync(EntityPath path, CancellationToken cancellationToken = default) =>
        CountsNotFound.Contains(path)
            ? Task.FromException<EntityRuntimeCounts>(new InvalidOperationException($"The messaging entity {path} could not be found. (404)"))
            : Task.FromResult(Counts.GetValueOrDefault(path) ?? new EntityRuntimeCounts(0, 0, 0, 0, DateTimeOffset.UtcNow));

    public Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default)
    {
        All.Add(entity);
        return Task.FromResult(entity);
    }

    public Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default)
    {
        All.RemoveAll(e => e.Path == entity.Path);
        All.Add(entity);
        return Task.FromResult(entity);
    }

    public Task DeleteAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        All.RemoveAll(e => e.Path == path);
        return Task.CompletedTask;
    }
}

internal static class Entities
{
    public static EntityDescriptor Queue(string name, string settings = "{}") => new(EntityPath.Queue(name), settings);

    public static EntityDescriptor Topic(string name, string settings = "{}") => new(EntityPath.TopicPath(name), settings);

    public static EntityDescriptor Sub(string topic, string name, string settings = "{}") => new(EntityPath.SubscriptionPath(topic, name), settings);
}

internal sealed class FakeMessageService : IMessageService
{
    public FakeMessageService() => SessionFake = new FakeSessionService(this);

    public FakeSessionService SessionFake { get; }

    public ISessionService Sessions => SessionFake;

    public List<(EntityPath Path, OutgoingMessage Message)> Sent { get; } = [];

    public Dictionary<(EntityPath, SubQueue), List<ServiceBusMessageView>> Store { get; } = [];

    public List<(long Sequence, SettleAction Action)> Settled { get; } = [];

    public Exception? SendError { get; set; }

    /// <summary>Replaces the reader a capture opens; by default it reads <see cref="Store"/>.</summary>
    public Func<EntityPath, IMessageReader>? Reader { get; set; }

    public IMessageReader OpenReader(EntityPath path) => Reader?.Invoke(path) ?? new PerCallMessageReader(this, path);

    /// <summary>Replaces the sender a bulk send opens; by default it goes through <see cref="SendAsync"/>.</summary>
    public IMessageSender? Sender { get; set; }

    public IMessageSender OpenSender(EntityPath path) => Sender ?? new PerCallMessageSender(this, path);

    public List<ServiceBusMessageView> Queue(EntityPath path, SubQueue subQueue = SubQueue.None)
    {
        if (!Store.TryGetValue((path, subQueue), out var list))
        {
            Store[(path, subQueue)] = list = [];
        }

        return list;
    }

    public static ServiceBusMessageView Message(long seq, string? subject = null, string body = "{}", string? reason = null) =>
        new(seq, $"m{seq}", null, null, subject, "application/json", DateTimeOffset.UnixEpoch.AddMinutes(seq), null, 1, reason, null,
            new Dictionary<string, object?>(), System.Text.Encoding.UTF8.GetBytes(body));

    public Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(EntityPath path, SubQueue subQueue, long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ServiceBusMessageView>>([.. Queue(path, subQueue).Where(m => m.SequenceNumber >= (fromSequenceNumber ?? 0)).Take(maxMessages)]);

    public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(EntityPath path, SubQueue subQueue, ReceiveMode mode, int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ServiceBusMessageView>>([.. Queue(path, subQueue).Take(maxMessages).Select(m => m with { LockToken = $"lock-{m.SequenceNumber}" })]);

    public Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default)
    {
        Settled.Add((message.SequenceNumber, action));
        if (action is SettleAction.Complete or SettleAction.DeadLetter)
        {
            foreach (var list in Store.Values)
            {
                list.RemoveAll(m => m.SequenceNumber == message.SequenceNumber);
            }
        }

        return Task.CompletedTask;
    }

    public Task SendAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
    {
        if (SendError is not null)
        {
            return Task.FromException(SendError);
        }

        Sent.AddRange(messages.Select(m => (path, m)));
        return Task.CompletedTask;
    }

    /// <summary>Every schedule call: where, when, and the sequence numbers handed back.</summary>
    public List<(EntityPath Path, OutgoingMessage Message, DateTimeOffset At, long Sequence)> Scheduled { get; } = [];

    public List<(EntityPath Path, IReadOnlyList<long> Sequences)> Cancelled { get; } = [];

    public long NextSequence { get; set; } = 1000;

    /// <summary>Scheduling on a queue also puts a peekable scheduled message there, as Service Bus does.</summary>
    public Task<IReadOnlyList<long>> ScheduleAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, DateTimeOffset enqueueAt, CancellationToken cancellationToken = default)
    {
        if (SendError is not null)
        {
            return Task.FromException<IReadOnlyList<long>>(SendError);
        }

        var sequences = new List<long>();
        foreach (var m in messages)
        {
            var seq = NextSequence++;
            sequences.Add(seq);
            Scheduled.Add((path, m, enqueueAt, seq));
            if (path.Kind == EntityKind.Queue)
            {
                Queue(path).Add(new ServiceBusMessageView(seq, m.MessageId, m.CorrelationId, m.SessionId, m.Subject, m.ContentType, enqueueAt, enqueueAt, 0, null, null,
                    m.ApplicationProperties, m.Body)
                { State = MessageState.Scheduled });
            }
        }

        return Task.FromResult<IReadOnlyList<long>>(sequences);
    }

    public Task<int> CancelScheduledAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default)
    {
        Cancelled.Add((path, sequenceNumbers));
        var target = path.Kind == EntityKind.Subscription ? EntityPath.TopicPath(path.Topic!) : path;
        var n = Queue(target).RemoveAll(m => m.State == MessageState.Scheduled && sequenceNumbers.Contains(m.SequenceNumber));
        return Task.FromResult(target.Kind == EntityKind.Topic ? sequenceNumbers.Count : n);
    }

    public static ServiceBusMessageView ScheduledMessage(long seq, DateTimeOffset at, string? subject = null, string body = "{}") =>
        Message(seq, subject, body) with { ScheduledEnqueueTime = at, State = MessageState.Scheduled };

    /// <summary>Every move: from where, which sequence numbers, to where, and with what options.</summary>
    public List<(EntityPath Source, SubQueue SubQueue, IReadOnlyList<long> Sequences, EntityPath Target, TransferOptions Options)> Moves { get; } = [];

    /// <summary>Every copy: to where, which messages, and with what options.</summary>
    public List<(EntityPath Target, IReadOnlyList<ServiceBusMessageView> Messages, TransferOptions Options)> Copies { get; } = [];

    /// <summary>When set, moves and copies refuse every message with this reason, as a target error does.</summary>
    public string? TransferError { get; set; }

    public Task<TransferResult> MoveAsync(EntityPath source, SubQueue subQueue, IReadOnlyList<long> sequenceNumbers, EntityPath target, TransferOptions options, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        Moves.Add((source, subQueue, sequenceNumbers, target, options));
        if (TransferError is { } error)
        {
            return Task.FromResult(new TransferResult(0, [.. sequenceNumbers.Select(s => new TransferFailure(s, TransferProblem.SendFailed, error))], error));
        }

        var from = Queue(source, subQueue);
        var moved = from.Where(m => sequenceNumbers.Contains(m.SequenceNumber)).ToList();
        from.RemoveAll(moved.Contains);

        // A subscription's copies go to its topic; the fake delivers them straight back to the subscription.
        var landing = source.Kind == EntityKind.Subscription && target == EntityPath.TopicPath(source.Topic!) ? source : target;
        foreach (var m in moved)
        {
            var copy = MessageEdit.ToOutgoing(m, options);
            Sent.Add((target, copy));
            if (landing.Kind != EntityKind.Topic)
            {
                Queue(landing).Add(m with
                {
                    Body = copy.Body,
                    Subject = copy.Subject,
                    MessageId = copy.MessageId,
                    CorrelationId = copy.CorrelationId,
                    ContentType = copy.ContentType,
                    DeadLetterReason = null,
                    ApplicationProperties = copy.ApplicationProperties,
                });
            }
        }

        progress?.Report(moved.Count);
        var missing = sequenceNumbers.Except(moved.Select(m => m.SequenceNumber))
            .Select(s => new TransferFailure(s, TransferProblem.NotFound, "No longer there"));
        return Task.FromResult(new TransferResult(moved.Count, [.. missing]));
    }

    /// <summary>Holds every copy until it completes, to look at one while it runs.</summary>
    public Task? CopyGate { get; set; }

    public async Task<TransferResult> CopyAsync(EntityPath target, IReadOnlyList<ServiceBusMessageView> messages, TransferOptions options, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (CopyGate is { } gate)
        {
            await gate;
        }

        Copies.Add((target, messages, options));
        if (TransferError is { } error)
        {
            return new TransferResult(0, [.. messages.Select(m => new TransferFailure(m.SequenceNumber, TransferProblem.SendFailed, error))], error);
        }

        Sent.AddRange(messages.Select(m => (target, MessageEdit.ToOutgoing(m, options))));
        progress?.Report(messages.Count);
        return new TransferResult(messages.Count, []);
    }

    /// <summary>Every deferred settle: what, how, whether through sessions, and with what options.</summary>
    public List<(EntityPath Path, IReadOnlyList<long> Sequences, DeferredAction Action, bool RequiresSession, TransferOptions Options)> DeferredSettles { get; } = [];

    public Task<TransferResult> SettleDeferredAsync(EntityPath path, IReadOnlyList<ServiceBusMessageView> messages, DeferredAction action, bool requiresSession, TransferOptions options, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        DeferredSettles.Add((path, [.. messages.Select(m => m.SequenceNumber)], action, requiresSession, options));
        if (TransferError is { } error)
        {
            return Task.FromResult(new TransferResult(0, [new TransferFailure(messages[0].SequenceNumber, TransferProblem.SendFailed, error)], error));
        }

        var done = 0;
        var failures = new List<TransferFailure>();
        foreach (var m in messages)
        {
            if (requiresSession && (SessionFake.InUse.Contains(m.SessionId!) || SessionFake.Locked.Contains(m.SessionId!)))
            {
                failures.Add(new TransferFailure(m.SequenceNumber, TransferProblem.SendFailed, SessionException.InUse(m.SessionId!).Message));
            }
            else if (Queue(path).RemoveAll(q => q.SequenceNumber == m.SequenceNumber && q.State == MessageState.Deferred) == 0)
            {
                failures.Add(new TransferFailure(m.SequenceNumber, TransferProblem.NotFound, "Gone"));
            }
            else
            {
                done++;
            }
        }

        return Task.FromResult(new TransferResult(done, failures));
    }

    public Task<int> DeleteAsync(EntityPath path, SubQueue subQueue, IReadOnlyList<long> sequenceNumbers, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        var n = Queue(path, subQueue).RemoveAll(m => sequenceNumbers.Contains(m.SequenceNumber));
        progress?.Report(n);
        return Task.FromResult(n);
    }

    public Task<long> PurgeAsync(EntityPath path, SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        long n = Queue(path, subQueue).RemoveAll(m => m.State != MessageState.Deferred);
        return Task.FromResult(n);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Sessions over the fake message store: messages belong to a session by their session ID.</summary>
internal sealed class FakeSessionService(FakeMessageService messages) : ISessionService
{
    /// <summary>Sessions another consumer holds.</summary>
    public HashSet<string> InUse { get; } = [];

    public Dictionary<string, byte[]> State { get; } = [];

    /// <summary>Sessions this app has locked and not released.</summary>
    public HashSet<string> Locked { get; } = [];

    public int Accepts { get; private set; }

    public Exception? ListError { get; set; }

    public DateTimeOffset LockedUntil { get; set; } = DateTimeOffset.UtcNow.AddMinutes(1);

    private IEnumerable<string> WithMessages(EntityPath path) => messages.Queue(path).Select(m => m.SessionId!).Distinct();

    public Task<IReadOnlyList<string>> ListAsync(EntityPath path, int max, CancellationToken cancellationToken = default) =>
        ListError is not null
            ? Task.FromException<IReadOnlyList<string>>(ListError)
            : Task.FromResult<IReadOnlyList<string>>([.. WithMessages(path).Union(State.Keys).Take(max)]);

    public Task<ISessionLock?> AcceptAsync(EntityPath path, string? sessionId, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        var id = sessionId ?? WithMessages(path).FirstOrDefault(s => !InUse.Contains(s) && !Locked.Contains(s));
        if (id is null)
        {
            return Task.FromResult<ISessionLock?>(null);
        }

        if (InUse.Contains(id) || !Locked.Add(id))
        {
            return Task.FromException<ISessionLock?>(SessionException.InUse(id));
        }

        Accepts++;
        return Task.FromResult<ISessionLock?>(new Lock(this, path, id));
    }

    public Task<SessionPurgeResult> PurgeAsync(EntityPath path, string? sessionId, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var ids = sessionId is not null ? [sessionId] : WithMessages(path).ToList();
        var free = ids.Where(i => !InUse.Contains(i) && !Locked.Contains(i)).ToList();
        var n = messages.Queue(path).RemoveAll(m => free.Contains(m.SessionId!));
        return Task.FromResult(new SessionPurgeResult(n, ids.Count - free.Count));
    }

    private sealed class Lock(FakeSessionService owner, EntityPath path, string id) : ISessionLock
    {
        public string SessionId => id;

        public DateTimeOffset LockedUntil => owner.LockedUntil;

        public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ServiceBusMessageView>>([.. owner.Messages.Queue(path).Where(m => m.SessionId == id).Take(maxMessages).Select(m => m with { LockToken = $"lock-{m.SequenceNumber}" })]);

        public Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default) =>
            owner.Messages.SettleAsync(message, action, cancellationToken);

        public Task<ReadOnlyMemory<byte>?> GetStateAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(owner.State.TryGetValue(id, out var s) ? s : (ReadOnlyMemory<byte>?)null);

        public Task SetStateAsync(ReadOnlyMemory<byte>? state, CancellationToken cancellationToken = default)
        {
            if (state is { } bytes)
            {
                owner.State[id] = bytes.ToArray();
            }
            else
            {
                owner.State.Remove(id);
            }

            return Task.CompletedTask;
        }

        public Task RenewAsync(CancellationToken cancellationToken = default)
        {
            owner.LockedUntil = owner.LockedUntil.AddMinutes(1);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            owner.Locked.Remove(id);
            return ValueTask.CompletedTask;
        }
    }

    private FakeMessageService Messages => messages;
}

/// <summary>A clock that stays where it's put, in a fixed time zone.</summary>
internal sealed class FixedTime(DateTimeOffset now, TimeSpan? offset = null) : TimeProvider
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.CreateCustomTimeZone("Test", offset ?? TimeSpan.FromHours(1), "Test", "Test");

    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

    public override TimeZoneInfo LocalTimeZone => _zone;
}
