using System.Text;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class LiveTailTests : IDisposable
{
    private const string Type = "Contracts/OrderSubmitted";

    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly CaptureOptions Fast = new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        ReceiveWait = TimeSpan.FromMilliseconds(5),
        FirstRetry = TimeSpan.FromMilliseconds(5),
        MaxRetry = TimeSpan.FromMilliseconds(10),
    };

    private static readonly EntityPath Endpoint = EntityPath.Queue("order-service");
    private static readonly EntityPath Topic = EntityPath.TopicPath(Type);
    private static readonly EntityPath Feed = EntityPath.SubscriptionPath(Type, "order-service");

    private readonly TempDir _dir = new();
    private readonly JsonCaptureStore _store;
    private readonly AzureProfile _profile = new() { Name = "Dev", FullyQualifiedNamespace = "x.servicebus.windows.net" };
    private readonly FakeEntityManager _entities;
    private readonly Dictionary<string, FakeBroker> _brokers = [];

    public LiveTailTests()
    {
        _store = new JsonCaptureStore(_dir.Path);
        _entities = new([
            EntityDescriptor.From(Topic, new TopicSettings()),
            EntityDescriptor.From(Feed, new SubscriptionSettings
            {
                ForwardTo = "sb://x.servicebus.windows.net/order-service",
                Rules = [new RuleSettings("eu", FilterSettings.Sql("region = 'EU'"), "SET seen = 1")],
            }),
            EntityDescriptor.From(Endpoint, new QueueSettings()),
            EntityDescriptor.From(EntityPath.Queue("order-service_error"), new QueueSettings()),
            EntityDescriptor.From(EntityPath.Queue("order-service_skipped"), new QueueSettings()),
        ]);
    }

    public void Dispose() => _dir.Dispose();

    /// <summary>A temporary subscription reads its topic's broker.</summary>
    private FakeBroker Broker(string name) => _brokers.TryGetValue(name, out var b) ? b : _brokers[name] = new FakeBroker();

    private RoutingGraph Graph => new(_entities.All);

    private LiveTailsViewModel Tails(ConnectionProfile? profile = null, FakeDialogService? dialogs = null) => new(new LiveTailContext(
        profile ?? _profile, _entities, new FakeMessageService { Reader = p => Broker(p.Topic ?? p.Name) }, _store, () => Graph,
        new MessageTypeCatalog { Topology = new MassTransitTopology(Graph) }, dialogs, Options: Fast));

    private List<EntityDescriptor> Temporary => [.. _entities.All.Where(e => CaptureSubscription.Is(e.Path))];

    private string[] Files => Directory.GetFiles(_dir.Path, "*.jsonl", SearchOption.AllDirectories);

    private static async Task Until(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting.");
            await Task.Delay(5, Ct);
        }
    }

    private static ServiceBusMessageView Message(long seq, string id, double at = 0) =>
        FakeMessageService.Message(seq, "Order") with { MessageId = id, EnqueuedTime = DateTimeOffset.UnixEpoch.AddSeconds(at) };

    private TailPlan Plan(EntityPath path, ConnectionProfile? profile = null, bool copyFeeds = true) =>
        TailPlan.For(path, Graph, new MassTransitTopology(Graph), profile ?? _profile, copyFeeds);

    [Fact]
    public void An_endpoint_is_watched_at_its_queue_its_topics_and_its_side_queues()
    {
        Assert.Equal(
            [
                new TailSource(TailSourceKind.Peek, Endpoint),
                new TailSource(TailSourceKind.Copy, Topic, Feed),
                new TailSource(TailSourceKind.Error, EntityPath.Queue("order-service_error")),
                new TailSource(TailSourceKind.Skipped, EntityPath.Queue("order-service_skipped")),
            ],
            Plan(Endpoint).Sources);
        Assert.DoesNotContain(Plan(Endpoint, copyFeeds: false).Sources, s => s.Kind == TailSourceKind.Copy);
        Assert.DoesNotContain(Plan(Endpoint, _profile with { ReadOnly = true }).Sources, s => s.Kind == TailSourceKind.Copy);
        Assert.Equal([new TailSource(TailSourceKind.Copy, Topic, Feed)], Plan(Feed).Sources);
        Assert.Equal([new TailSource(TailSourceKind.Copy, Topic)], Plan(Topic).Sources);
    }

    [Fact]
    public void What_cannot_be_watched_says_why()
    {
        var readOnly = _profile with { ReadOnly = true };
        _entities.All.Add(EntityDescriptor.From(EntityPath.Queue("hop"), new QueueSettings { ForwardTo = "order-service" }));
        _entities.All.Add(EntityDescriptor.From(EntityPath.Queue("split"), new QueueSettings { EnablePartitioning = true }));
        _entities.All.Add(EntityDescriptor.From(EntityPath.SubscriptionPath(Type, "audit"), new SubscriptionSettings()));
        Assert.Contains("Read-only", Plan(Topic, readOnly).Problem);
        Assert.Contains("Watch order-service instead", Plan(Feed, readOnly).Problem);
        Assert.Contains("Watch order-service instead", Plan(EntityPath.Queue("hop")).Problem);
        Assert.Contains("Partitioned", Plan(EntityPath.Queue("split")).Problem);
        Assert.Equal(TailSourceKind.Peek, Assert.Single(Plan(EntityPath.SubscriptionPath(Type, "audit"), readOnly).Sources).Kind);

        // Topics that feed a partitioned queue can still be watched.
        _entities.All.Add(EntityDescriptor.From(EntityPath.SubscriptionPath(Type, "split"), new SubscriptionSettings { ForwardTo = "split" }));
        Assert.Equal(TailSourceKind.Copy, Assert.Single(Plan(EntityPath.Queue("split")).Sources).Kind);
    }

    [Fact]
    public Task An_endpoint_shows_each_message_once_and_its_failures() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Endpoint);
        Broker("order-service").Add(1, 2, 3); // A backlog isn't new.
        await tail.StartCommand.ExecuteAsync(null);
        await Until(() => tail.IsLive);
        Assert.True(tails.IsAnyRunning);

        // The copy has the feed's rules, but must not forward: that would deliver everything twice.
        var copy = Assert.IsType<SubscriptionSettings>(Assert.Single(Temporary).Settings);
        Assert.Null(copy.ForwardTo);
        Assert.Equal("region = 'EU'", Assert.Single(copy.Rules).Filter.SqlExpression);
        Assert.Equal("SET seen = 1", copy.Rules[0].Action);

        // Seen at the topic and in the queue.
        Broker(Type).Add(Message(10, "a", 1));
        await Until(() => tail.Rows.Count == 1);
        Broker("order-service").Add(Message(4, "a", 1));
        await Until(() => tail.Sources[0].Session.Count == 1);
        Assert.Equal($"via {Type}", Assert.Single(tail.Rows).SourceText);

        // Consumed before a peek: 5 was "b", shown by the topic, and 6 went straight to the queue.
        Broker(Type).Add(Message(11, "b", 2));
        await Until(() => tail.Rows.Count == 2);
        Broker("order-service").Add(Message(7, "c", 3));
        await Until(() => tail.Rows.Count == 3);
        Assert.Equal(1, tail.Unseen);
        Assert.Contains("straight to the queue", tail.UnseenText);
        Assert.Equal("in order-service", tail.Rows[0].SourceText);

        // Delivered again: a row of its own.
        Broker("order-service").Add(Message(8, "a", 4));
        await Until(() => tail.Rows.Count == 4);

        // Failed. It arrived before the row above, so it goes below it.
        Broker("order-service_error").Add(Message(1, "c", 3.5) with { ApplicationProperties = new Dictionary<string, object?> { ["MT-Fault-Message"] = "No\nstock" } });
        await Until(() => tail.Rows.Count == 5);
        Assert.True(tail.Rows[1].IsError);
        Assert.Equal("No stock", tail.Rows[1].Fault);

        Assert.All(["order-service", "order-service_error"], q => Assert.Equal(0, Broker(q).Receives));
        Assert.Empty(Broker("order-service").Completed);
        await tail.StopCommand.ExecuteAsync(null);
        Assert.False(tail.IsRunning);
        Assert.False(tails.IsAnyRunning);
        Assert.Empty(Temporary);
        Assert.Equal(5, tail.Rows.Count);
    });

    [Fact]
    public Task Messages_missed_in_a_queue_that_started_empty_are_counted_from_the_first_one_seen() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Endpoint);
        await tail.StartCommand.ExecuteAsync(null);
        await Until(() => tail.IsLive);

        // "a" to "c" were consumed before a check. Only "c" is caught in the queue, as number 3.
        Broker(Type).Add(Message(1, "a", 1), Message(2, "b", 2), Message(3, "c", 3));
        await Until(() => tail.Rows.Count == 3);
        Broker("order-service").Add(Message(3, "c", 3));
        await Until(() => tail.Sources[0].Session.Count == 1);
        Assert.Equal(0, tail.Unseen);

        // 4 and 5 went straight to the queue and were consumed.
        Broker("order-service").Add(Message(6, "f", 4));
        await Until(() => tail.Rows.Count == 4);
        Assert.Equal(2, tail.Unseen);
    });

    [Fact]
    public Task Nothing_but_the_temporary_subscription_is_written_down() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Topic);
        await tail.StartCommand.ExecuteAsync(null);
        await Until(() => tail.IsLive);
        Broker(Type).Add(Message(1, "secret-id"));
        await Until(() => tail.Rows.Count == 1);
        await Until(() => Broker(Type).Completed.Count == 1);

        await using (var file = new FileStream(Assert.Single(Files), FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            using var reader = new StreamReader(file, Encoding.UTF8);
            var text = await reader.ReadToEndAsync(Ct);
            Assert.Contains(Temporary[0].Path.Name, text);
            Assert.DoesNotContain("secret-id", text);
        }

        await tail.StopCommand.ExecuteAsync(null);
        Assert.Empty(Files);
    });

    [Fact]
    public Task A_subscription_left_by_a_crash_is_removed_and_never_listed_as_a_capture() => UiThread.RunAsync(async () =>
    {
        var left = EntityPath.SubscriptionPath(Type, CaptureSubscription.NewName());
        _entities.All.Add(EntityDescriptor.From(left, new SubscriptionSettings()));
        await using (var writer = await _store.CreateAsync(new CaptureInfo { Id = Guid.NewGuid(), ProfileId = _profile.Id, Path = Topic, IsTail = true }, Ct))
        {
            await writer.SubscriptionAsync(left.Name, Ct);
        }

        await using var page = new CapturesViewModel(_profile, _entities, new FakeMessageService(), _store, () => Graph);
        await page.LoadAsync(Ct);
        Assert.False(page.HasItems);
        await Until(() => Files.Length == 0);
        Assert.Empty(Temporary);
    });

    [Fact]
    public Task One_source_failing_leaves_the_others_running() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Endpoint);
        Broker(Type).Fail = new TimeoutException("Gone away");
        await tail.StartCommand.ExecuteAsync(null);
        await Until(() => tail.ProblemText is not null);
        Assert.Contains($"{Type}: Reconnecting", tail.ProblemText);
        Broker("order-service").Add(1);
        await Until(() => tail.Rows.Count == 1);
        Broker(Type).Fail = null;
        await Until(() => tail.IsLive);
        Assert.Null(tail.ProblemText);
    });

    [Fact]
    public Task Pausing_holds_the_list_and_filtering_and_export_use_what_is_shown() => UiThread.RunAsync(async () =>
    {
        var dialogs = new FakeDialogService { SaveFile = Path.Combine(_dir.Path, "out.json") };
        await using var tails = Tails(dialogs: dialogs);
        var tail = tails.For(Topic);
        await tail.StartCommand.ExecuteAsync(null);
        Broker(Type).Add(1, 2);
        await Until(() => tail.Rows.Count == 2);
        tail.SelectedRow = tail.Rows[1];
        tail.TogglePauseCommand.Execute(null);
        Broker(Type).Add(3);
        await Until(() => tail.NewWhilePaused == 1);
        Assert.Equal(2, tail.Rows.Count);
        Assert.Equal("Resume (1 new)", tail.PauseText);
        tail.TogglePauseCommand.Execute(null);
        Assert.Equal([3, 2, 1], tail.Rows.Select(r => r.Row.SequenceNumber));
        Assert.Equal(1, tail.Inspector.Message?.SequenceNumber);

        tail.FilterText = "seq=2";
        Assert.Equal("1 of 3 match", tail.CountText);
        await tail.ExportCommand.ExecuteAsync(null);
        Assert.Contains("\"count\": 1", await File.ReadAllTextAsync(dialogs.SaveFile, Ct));

        tail.ClearCommand.Execute(null);
        Assert.False(tail.HasRows);
        tail.FilterText = string.Empty;
        Broker(Type).Add(4);
        await Until(() => tail.Rows.Count == 1);
    });

    [Fact]
    public Task Only_the_newest_messages_are_kept() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Topic);
        await tail.StartCommand.ExecuteAsync(null);
        const int Sent = LiveTailViewModel.MaxRows + 150;
        Broker(Type).Add([.. Enumerable.Range(1, Sent).Select(i => (long)i)]);
        await Until(() => tail.Sources[0].Session.Count == Sent);
        Assert.Equal(LiveTailViewModel.MaxRows, tail.Rows.Count);
        Assert.Equal(Sent, tail.Rows[0].Row.SequenceNumber);
        Assert.Equal(151, tail.Rows[^1].Row.SequenceNumber);
        Assert.Contains("dropped off", tail.CountText);
    });

    [Fact]
    public Task Stopping_while_it_starts_adds_nothing() => UiThread.RunAsync(async () =>
    {
        await using var tails = Tails();
        var tail = tails.For(Endpoint);
        var start = tail.StartCommand.ExecuteAsync(null);
        await tail.StopCommand.ExecuteAsync(null);
        await start;
        Assert.False(tail.IsRunning);
        Assert.Empty(Temporary);
        Assert.True(tail.StartCommand.CanExecute(null));
    });

    [Fact]
    public Task A_tail_keeps_running_on_another_entity_and_stops_with_the_connection() => UiThread.RunAsync(async () =>
    {
        var connections = new FakeConnectionService([.. _entities.All]);
        connections.Messages.Reader = p => Broker(p.Topic ?? p.Name);
        await using var main = new MainWindowViewModel(new FakeProfileStore(_profile), new Core.Secrets.InMemorySecretStore(), connections, new FakeDialogService(),
            new Core.Cache.SqliteEntityCache(id => Path.Combine(_dir.Path, $"{id:N}.db")), captures: _store);
        await main.LoadProfilesCommand.ExecuteAsync(null);
        main.WatchLiveCommand.Execute(main.Browser.Find(Topic));
        Assert.True(main.Detail!.IsLiveTab);
        Assert.False(main.IsWatching); // Opening the tab adds nothing.
        var tail = main.Detail.Live!;
        await tail.StartCommand.ExecuteAsync(null);
        await Until(() => connections.Entities.All.Any(e => CaptureSubscription.Is(e.Path)));

        main.Navigate(Endpoint);
        Assert.NotSame(tail, main.Detail!.Live);
        Assert.True(main.IsWatching);
        main.OpenLiveTailCommand.Execute(Assert.Single(main.LiveTails!.Running));
        Assert.Same(tail, main.Detail!.Live);

        await main.CloseCapturesAsync();
        Assert.False(main.IsWatching);
        Assert.DoesNotContain(connections.Entities.All, e => CaptureSubscription.Is(e.Path));
    });
}
