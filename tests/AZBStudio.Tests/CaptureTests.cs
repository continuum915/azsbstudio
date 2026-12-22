using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class CaptureTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly CaptureOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        ReceiveWait = TimeSpan.FromMilliseconds(5),
        FirstRetry = TimeSpan.FromMilliseconds(5),
        MaxRetry = TimeSpan.FromMilliseconds(10),
    };

    private readonly TempDir _dir = new();
    private readonly EntityPath _topic = EntityPath.TopicPath("orders");
    private readonly EntityPath _queue = EntityPath.Queue("work");
    private readonly FakeEntityManager _entities;
    private readonly Broker _broker = new();
    private readonly JsonCaptureStore _store;
    private readonly AzureProfile _profile = new() { Name = "Prod", FullyQualifiedNamespace = "x.servicebus.windows.net" };

    public CaptureTests()
    {
        _entities = new([
            EntityDescriptor.From(_topic, new TopicSettings()),
            EntityDescriptor.From(_queue, new QueueSettings()),
        ]);
        _store = new JsonCaptureStore(_dir.Path);
    }

    public void Dispose() => _dir.Dispose();

    private CaptureSession Session(EntityPath path, string? filter = null, CaptureOptions? options = null) => new(
        new CaptureInfo { Id = Guid.NewGuid(), ProfileId = _profile.Id, Path = path, Filter = filter, StartedAt = DateTimeOffset.UtcNow },
        _entities, _broker, _store, _profile, options ?? Fast);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(5, Ct);
        }
    }

    private EntityDescriptor? TemporarySubscription => _entities.All.ToList().FirstOrDefault(e => CaptureSubscription.Is(e.Path));

    [Fact]
    public async Task Topic_capture_uses_its_own_subscription_and_removes_it()
    {
        await using var session = Session(_topic, "region = 'EU'");
        session.Start();
        await Until(() => session.State == CaptureState.Recording);

        var sub = TemporarySubscription!;
        var settings = Assert.IsType<SubscriptionSettings>(sub.Settings);
        Assert.Equal("orders", sub.Path.Topic);
        Assert.Equal(CaptureSession.IdleDelete, settings.AutoDeleteOnIdle);
        Assert.Equal("region = 'EU'", Assert.Single(settings.Rules).Filter.SqlExpression);

        _broker.Add(1, 2, 3);
        await Until(() => session.Count == 3);
        Assert.Equal([1, 2, 3], _broker.Completed);
        await session.StopAsync();

        Assert.Equal(CaptureState.Stopped, session.State);
        Assert.Null(TemporarySubscription);
        Assert.Equal(0, session.Missed);
    }

    [Fact]
    public async Task Messages_are_saved_before_they_are_completed()
    {
        await using var session = Session(_topic);
        var savedAtComplete = -1;
        _broker.OnComplete = async () => savedAtComplete = (await _store.LoadMessagesAsync(session.Info, Ct)).Count;
        session.Start();
        _broker.Add(1, 2);
        await Until(() => session.Count == 2 && savedAtComplete >= 0);
        await session.StopAsync();
        Assert.Equal(2, savedAtComplete);
    }

    [Fact]
    public async Task Stopping_a_topic_reads_what_already_arrived()
    {
        await using var session = Session(_topic);
        session.Start();
        await Until(() => session.State == CaptureState.Recording);
        session.Changed += (_, _) =>
        {
            if (session.State == CaptureState.Stopping)
            {
                _broker.Add([.. Enumerable.Range(1, 250).Select(i => (long)i)]);
            }
        };
        await session.StopAsync();
        Assert.Equal(250, session.Count);
        Assert.Null(TemporarySubscription);
    }

    [Fact]
    public async Task A_dropped_connection_is_retried_without_a_gap_while_the_subscription_exists()
    {
        await using var session = Session(_topic);
        session.Start();
        await Until(() => session.State == CaptureState.Recording);
        _broker.Fail = new TimeoutException("Gone away");
        await Until(() => session.State == CaptureState.Reconnecting);
        Assert.Contains("Gone away", session.LastProblem);
        _broker.Add(1);
        _broker.Fail = null;
        await Until(() => session.Count == 1);
        await session.StopAsync();
        Assert.Empty(session.Notes);
    }

    [Fact]
    public async Task A_subscription_that_was_deleted_is_added_again_with_a_note()
    {
        await using var session = Session(_topic);
        session.Start();
        await Until(() => session.State == CaptureState.Recording);
        _entities.All.Remove(TemporarySubscription!);
        _broker.Fail = new InvalidOperationException("not found");
        await Until(() => TemporarySubscription is not null);
        _broker.Fail = null;
        _broker.Add(1);
        await Until(() => session.Count == 1);
        await session.StopAsync();
        Assert.Contains("nothing sent between", Assert.Single(session.Notes).Text);
    }

    [Fact]
    public async Task A_deleted_topic_ends_the_capture_and_keeps_its_messages()
    {
        await using var session = Session(_topic);
        session.Start();
        _broker.Add(1);
        await Until(() => session.Count == 1);
        _entities.All.RemoveAll(e => e.Path != _queue);
        _broker.Fail = new InvalidOperationException("not found");
        await Until(() => !session.IsRunning);
        Assert.Equal(CaptureState.Failed, session.State);
        Assert.Contains("no longer exists", session.Error);
        Assert.Single(await _store.LoadMessagesAsync(session.Info, Ct));
    }

    [Fact]
    public async Task Queue_capture_skips_the_backlog_and_never_locks_or_completes()
    {
        _broker.Add([.. Enumerable.Range(1, 5000).Select(i => (long)i)]);
        await using var session = Session(_queue);
        session.Start();
        await Until(() => session.State == CaptureState.Recording);
        Assert.True(_broker.Peeks < 60, $"{_broker.Peeks} peeks to find the end");
        _broker.Add(5001, 5002);
        await Until(() => session.Count == 2);
        await session.StopAsync();
        Assert.Equal(0, session.Missed);
        Assert.Equal(0, _broker.Receives);
        Assert.Empty(_broker.Completed);
        Assert.Null(TemporarySubscription);
    }

    [Fact]
    public async Task Queue_capture_counts_messages_consumed_between_checks()
    {
        _broker.Add(10);
        await using var session = Session(_queue);
        session.Start();
        await Until(() => session.State == CaptureState.Recording);
        _broker.Add(14); // 11 to 13 came and went.
        await Until(() => session.Count == 1);
        _broker.Add(15, 17);
        await Until(() => session.Count == 3);
        await session.StopAsync();
        Assert.Equal(4, session.Missed);
        Assert.Equal(4, Assert.Single(await _store.ListAsync(_profile.Id, Ct)).Missed);
    }

    [Theory]
    [InlineData(new long[0], null)]
    [InlineData(new long[] { 1 }, 2L)]
    [InlineData(new long[] { 7, 5000, 9_000_000 }, 9_000_001L)]
    [InlineData(new long[] { 1, 2, 3, 1025 }, 1026L)]
    public async Task The_end_of_a_queue_is_found_from_any_backlog(long[] backlog, long? expected)
    {
        _broker.Add(backlog);
        await using var reader = _broker.OpenReader(_queue);
        Assert.Equal(expected, await CaptureSession.FindEndAsync(reader, Ct));
    }

    [Fact]
    public async Task A_partitioned_queue_is_refused_instead_of_missing_messages_silently()
    {
        _broker.Add((3L << 48) + 1);
        await using var session = Session(_queue);
        session.Start();
        await Until(() => !session.IsRunning);
        Assert.Equal(CaptureState.Failed, session.State);
        Assert.Contains("Partitioned", session.Error);
    }

    [Fact]
    public async Task A_capture_stops_at_its_limit_with_a_note()
    {
        await using var session = Session(_topic, options: Fast with { MaxMessages = 2 });
        session.Start();
        _broker.Add(1, 2, 3);
        await Until(() => !session.IsRunning);
        Assert.Equal(CaptureState.Stopped, session.State);
        Assert.Contains("limit", Assert.Single(session.Notes).Text);
        Assert.Null(TemporarySubscription);
    }

    [Fact]
    public async Task Saved_messages_keep_their_property_types_and_bytes()
    {
        var info = new CaptureInfo { Id = Guid.NewGuid(), ProfileId = _profile.Id, Path = _topic, Filter = "a = 1", StartedAt = DateTimeOffset.UtcNow };
        var props = new Dictionary<string, object?>
        {
            ["int"] = 5,
            ["long"] = 5L,
            ["double"] = 0.1,
            ["bool"] = true,
            ["text"] = "5",
            ["guid"] = Guid.NewGuid(),
            ["when"] = DateTimeOffset.UtcNow,
            ["date"] = DateTime.UtcNow,
            ["span"] = TimeSpan.FromSeconds(1.5),
            ["dec"] = 1.10m,
            ["none"] = null,
            ["char"] = 'x',
            ["uri"] = new Uri("sb://x/y"),
        };
        var message = FakeMessageService.Message(9, "S") with { ApplicationProperties = props, Body = new byte[] { 0, 255, 10 }, SessionId = "s" };
        await using (var writer = await _store.CreateAsync(info, Ct))
        {
            await writer.AppendAsync([message], 0, Ct);
        }

        // A crash part-way through a line.
        var file = Directory.GetFiles(_dir.Path, "*.jsonl", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(file, "{\"message\":{\"seq\":10,\"id\":\"x", Ct);

        var summary = Assert.Single(await _store.ListAsync(_profile.Id, Ct));
        Assert.Equal(info, summary.Info);
        Assert.Equal(1, summary.Count);
        Assert.Null(summary.StoppedAt);
        var loaded = Assert.Single(await _store.LoadMessagesAsync(info, Ct));
        Assert.Equal(props, loaded.ApplicationProperties);
        Assert.Equal(message.Body.ToArray(), loaded.Body.ToArray());
        Assert.Equal((message.MessageId, "s", message.EnqueuedTime), (loaded.MessageId, loaded.SessionId, loaded.EnqueuedTime));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
    }

    // ---- The page ----

    private CapturesViewModel Page(ConnectionProfile? profile = null, FakeDialogService? dialogs = null) =>
        new(profile ?? _profile, _entities, _broker, _store, () => new RoutingGraph(_entities.All.ToList()), dialogs, options: Fast);

    [Fact]
    public async Task Page_records_filters_exports_and_reopens_a_capture()
    {
        var dialogs = new FakeDialogService { SaveFile = Path.Combine(_dir.Path, "out.json") };
        await using (var page = Page(dialogs: dialogs))
        {
            await page.LoadAsync(Ct);
            page.TargetText = "orders";
            Assert.Null(page.TargetProblem);
            page.StartCommand.Execute(null);
            Assert.True(page.IsRecording);
            Assert.False(page.DeleteCommand.CanExecute(null));
            page.TargetText = "orders";
            Assert.Contains("already", page.TargetProblem);
            _broker.Add(1, 2, 3);
            await Until(() => page.Messages.Count == 3);
            Assert.Equal(3, page.Messages[0].SequenceNumber);
            page.FilterText = "seq=2";
            Assert.Single(page.Messages);
            await page.ExportCommand.ExecuteAsync(null);
            Assert.Contains("\"count\": 1", await File.ReadAllTextAsync(dialogs.SaveFile, Ct));
            await page.StopCommand.ExecuteAsync(null);
            Assert.False(page.IsRecording);
        }

        await using var again = Page(dialogs: dialogs);
        await again.LoadAsync(Ct);
        Assert.Equal(3, again.Selected!.Count);
        await Until(() => again.Messages.Count == 3);
        await again.DeleteCommand.ExecuteAsync(null);
        Assert.False(again.HasItems);
        Assert.Empty(await _store.ListAsync(_profile.Id, Ct));
    }

    [Fact]
    public async Task Page_explains_what_cannot_be_captured()
    {
        _entities.All.Add(EntityDescriptor.From(EntityPath.Queue("hop"), new QueueSettings { ForwardTo = "work" }));
        _entities.All.Add(EntityDescriptor.From(EntityPath.Queue("split"), new QueueSettings { EnablePartitioning = true }));
        _entities.All.Add(EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "s"), new SubscriptionSettings { ForwardTo = "work" }));
        await using var page = Page(_profile with { ReadOnly = true });
        page.TargetText = "hop";
        Assert.Contains("forwards everything to work", page.TargetProblem);
        page.TargetText = "split";
        Assert.Contains("Partitioned", page.TargetProblem);
        page.TargetText = "orders";
        Assert.Contains("Read-only", page.TargetProblem);
        page.TargetText = "nope";
        Assert.False(page.StartCommand.CanExecute(null));
        page.TargetText = "work";
        Assert.Null(page.TargetProblem);
        Assert.Contains("capture orders instead", page.FedByText);

        await using var writable = Page();
        writable.TargetText = "orders";
        writable.SqlFilterText = "region = = 1";
        Assert.StartsWith("Filter:", writable.TargetProblem);
    }

    [Fact]
    public async Task Deleting_or_leaving_a_profile_stops_its_captures()
    {
        var connections = new FakeConnectionService([.. _entities.All]);
        var other = new EmulatorProfile { Name = "Local" };
        await using var main = new MainWindowViewModel(new FakeProfileStore(_profile, other), new Core.Secrets.InMemorySecretStore(), connections, new FakeDialogService(),
            new Core.Cache.SqliteEntityCache(id => Path.Combine(_dir.Path, $"{id:N}.db")), captures: _store);
        await main.LoadProfilesCommand.ExecuteAsync(null);
        main.CaptureEntityCommand.Execute(main.Browser.Find(_topic));
        Assert.True(main.IsCaptureOpen);
        Assert.False(main.ShowEmptyState);
        Assert.Equal("orders", main.Captures!.TargetText);
        main.Captures.StartCommand.Execute(null);
        await Until(() => connections.Entities.All.ToList().Any(e => CaptureSubscription.Is(e.Path)));

        main.Navigate(_queue);
        Assert.False(main.IsCaptureOpen);
        Assert.True(main.Captures.IsRecording);

        await main.DeleteProfileCommand.ExecuteAsync(main.Profiles[0]);
        Assert.DoesNotContain(connections.Entities.All, e => CaptureSubscription.Is(e.Path));
        Assert.Empty(await _store.ListAsync(_profile.Id, Ct));
        Assert.False(main.Captures!.IsRecording);
    }

    /// <summary>One entity's messages, read by peek or by receive and complete, safe to use from several threads.</summary>
    private sealed class Broker : IMessageService, IMessageReader
    {
        private readonly Lock _lock = new();
        private readonly List<ServiceBusMessageView> _messages = [];
        private readonly List<long> _completed = [];

        public volatile Exception? Fail;

        public int Peeks;

        public int Receives;

        public Func<Task>? OnComplete { get; set; }

        public IReadOnlyList<long> Completed
        {
            get
            {
                lock (_lock)
                {
                    return [.. _completed];
                }
            }
        }

        public void Add(params long[] sequences)
        {
            lock (_lock)
            {
                _messages.AddRange(sequences.Select(s => FakeMessageService.Message(0) with { SequenceNumber = s, MessageId = $"m{s}" }));
            }
        }

        public IMessageReader OpenReader(EntityPath path) => this;

        public Task<IReadOnlyList<ServiceBusMessageView>> PeekAsync(long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Peeks);
            return Take(m => m.SequenceNumber >= (fromSequenceNumber ?? 0), maxMessages);
        }

        public async Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Receives);
            var batch = await Take(_ => true, maxMessages);
            if (batch.Count == 0)
            {
                await Task.Delay(maxWait, cancellationToken);
            }

            return batch;
        }

        private Task<IReadOnlyList<ServiceBusMessageView>> Take(Func<ServiceBusMessageView, bool> which, int max)
        {
            if (Fail is { } error)
            {
                return Task.FromException<IReadOnlyList<ServiceBusMessageView>>(error);
            }

            lock (_lock)
            {
                return Task.FromResult<IReadOnlyList<ServiceBusMessageView>>([.. _messages.Where(which).Take(max)]);
            }
        }

        public async Task CompleteAsync(IReadOnlyList<ServiceBusMessageView> messages, CancellationToken cancellationToken = default)
        {
            if (OnComplete is not null)
            {
                await OnComplete();
            }

            lock (_lock)
            {
                foreach (var m in messages)
                {
                    _messages.RemoveAll(x => x.SequenceNumber == m.SequenceNumber);
                    _completed.Add(m.SequenceNumber);
                }
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        Task<IReadOnlyList<ServiceBusMessageView>> IMessageService.PeekAsync(EntityPath path, SubQueue subQueue, long? fromSequenceNumber, int maxMessages, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(EntityPath path, SubQueue subQueue, ReceiveMode mode, int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task SendAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<long>> ScheduleAsync(EntityPath path, IReadOnlyList<OutgoingMessage> messages, DateTimeOffset enqueueAt, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> CancelScheduledAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> ResubmitAsync(EntityPath path, IReadOnlyList<long> sequenceNumbers, MessageEdit? edit = null, IProgress<int>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> DeleteAsync(EntityPath path, SubQueue subQueue, IReadOnlyList<long> sequenceNumbers, IProgress<int>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<long> PurgeAsync(EntityPath path, SubQueue subQueue, IProgress<long>? progress = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
