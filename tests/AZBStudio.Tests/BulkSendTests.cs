using System.Text;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using Azure.Messaging.ServiceBus;

namespace AZBStudio.Tests;

public sealed class BulkSendTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly EntityPath Payments = EntityPath.Queue("payments");
    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    // ---- The sender ----

    private static OutgoingMessage Numbered(int n) => new(Encoding.UTF8.GetBytes($"{n}"));

    private static ServiceBusException Busy() => new("busy", ServiceBusFailureReason.ServiceBusy);

    [Fact]
    public async Task Without_a_rate_full_batches_go_one_after_another()
    {
        var clock = new JumpClock();
        var sender = new ScriptedSender(clock);

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(1, 250, null, null, Ct);

        Assert.Equal((250, null, false), (result.Sent, result.Error, result.Cancelled));
        Assert.Equal([100, 100, 50], sender.Batches.Select(b => b.Count));
        Assert.Equal(Enumerable.Range(1, 250), sender.Numbers);
        Assert.Equal(TimeSpan.Zero, clock.Elapsed);
    }

    [Theory]
    [InlineData(0.5, 5, 8)] // one every two seconds: four gaps
    [InlineData(10, 21, 2)]
    [InlineData(500, 5001, 10)]
    public async Task A_rate_spreads_the_messages_out(double rate, int count, double seconds)
    {
        var clock = new JumpClock();
        var sender = new ScriptedSender(clock);

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(1, count, rate, null, Ct);

        Assert.Equal(count, result.Sent);
        Assert.Equal(Enumerable.Range(1, count), sender.Numbers);
        Assert.InRange(clock.Elapsed.TotalSeconds, seconds * 0.98, (seconds * 1.02) + 0.01);
        Assert.Single(sender.Batches[0]); // no burst at the start
    }

    [Fact]
    public async Task A_slow_link_keeps_the_rate_but_a_long_pause_does_not_end_in_a_burst()
    {
        var clock = new JumpClock();
        var sender = new ScriptedSender(clock) { Takes = i => TimeSpan.FromSeconds(i == 3 ? 30 : 0.2) };

        await new BulkSender(sender, Numbered, clock).RunAsync(1, 200, 50, null, Ct);

        Assert.Single(sender.Batches[0]);
        Assert.Equal([10, 10], sender.Batches.Skip(1).Take(2).Select(b => b.Count)); // 0.2 s at 50 a second
        Assert.Equal(50, sender.Batches[4].Count); // after 30 s: one second's worth, not 1,500 (nor a full batch)
    }

    [Fact]
    public async Task A_busy_namespace_is_given_time_and_nothing_is_sent_twice()
    {
        var clock = new JumpClock();
        var sender = new ScriptedSender(clock) { Fails = i => i switch { 1 => new PartialSendException(40, Busy()), 2 => Busy(), _ => null } };
        var waits = new List<TimeSpan>();
        var progress = new Reports(p => waits.AddRange(p.BusyWait is { } w ? [w] : []));

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(1, 150, null, progress, Ct);

        Assert.Equal((150, null), (result.Sent, result.Error));
        Assert.Equal(Enumerable.Range(1, 150), sender.Numbers);
        Assert.Equal([2d, 5], waits.Select(w => w.TotalSeconds));
    }

    [Fact]
    public async Task It_gives_up_on_a_namespace_that_stays_busy()
    {
        var clock = new JumpClock();
        var sender = new ScriptedSender(clock) { Fails = i => i >= 1 ? Busy() : null };

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(1, 300, null, null, Ct);

        Assert.Equal(100, result.Sent);
        Assert.IsType<ServiceBusException>(result.Error);
        Assert.False(result.LastBatchUncertain);
        Assert.Equal(67, clock.Elapsed.TotalSeconds);
    }

    [Fact]
    public async Task Other_failures_stop_it_at_once_and_count_what_went()
    {
        var clock = new JumpClock();
        var timeout = new ServiceBusException("slow", ServiceBusFailureReason.ServiceTimeout);
        var sender = new ScriptedSender(clock) { Fails = i => i == 1 ? new PartialSendException(7, timeout) : null };

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(11, 500, null, null, Ct);

        Assert.Equal(107, result.Sent);
        Assert.Same(timeout, result.Error);
        Assert.True(result.LastBatchUncertain);
        Assert.Equal(2, sender.Calls);
    }

    [Fact]
    public async Task Stopping_ends_a_wait_and_never_cuts_a_send_short()
    {
        var clock = new JumpClock();
        using var stop = new CancellationTokenSource();
        var sender = new ScriptedSender(clock) { Takes = i => { if (i == 1) { stop.Cancel(); } return TimeSpan.Zero; } };

        var result = await new BulkSender(sender, Numbered, clock).RunAsync(1, 1000, null, null, stop.Token);

        Assert.True(result.Cancelled);
        Assert.Equal(200, result.Sent); // the batch being sent still counts

        using var waiting = new CancellationTokenSource();
        var run = new BulkSender(new ScriptedSender(clock), Numbered, TimeProvider.System).RunAsync(1, 5, 0.01, new Reports(_ => waiting.CancelAfter(50)), waiting.Token);
        Assert.Equal(1, (await run.WaitAsync(TimeSpan.FromSeconds(20), Ct)).Sent);
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData(" 100000 ", 100000)]
    [InlineData("0", null)]
    [InlineData("100001", null)]
    [InlineData("-5", null)]
    [InlineData("many", null)]
    [InlineData("", null)]
    public void Counts_are_read(string text, int? expected)
    {
        Assert.Equal(expected, BulkSender.ParseCount(text, out var error));
        Assert.Equal(expected is null, error is not null);
    }

    [Theory]
    [InlineData("", null, false)]
    [InlineData("50", 50d, false)]
    [InlineData("0.5", 0.5, false)]
    [InlineData("0,5", 0.5, false)]
    [InlineData("0", null, true)]
    [InlineData("-1", null, true)]
    [InlineData("1e9", null, true)]
    [InlineData("fast", null, true)]
    public void Rates_are_read(string text, double? expected, bool fails)
    {
        Assert.Equal(expected, BulkSender.ParseRate(text, out var error));
        Assert.Equal(fails, error is not null);
    }

    [Theory]
    [InlineData(0.2, "under 1 s")]
    [InlineData(20, "20 s")]
    [InlineData(200, "3 min 20 s")]
    [InlineData(7500, "2 h 5 min")]
    public void Durations_read_naturally(double seconds, string expected) => Assert.Equal(expected, BulkSender.Describe(TimeSpan.FromSeconds(seconds)));

    // ---- The panel ----

    private RoutingViewModel Panel(ConnectionProfile? profile = null, EntityPath? path = null, RoutingGraph? graph = null) =>
        new(path ?? Payments, graph ?? new RoutingGraph(SampleTopology.Build()), _service, profile ?? new EmulatorProfile { Name = "Local" }, dialogs: _dialogs);

    private List<string> Bodies => [.. _service.Sent.Select(s => Encoding.UTF8.GetString(s.Message.Body.Span))];

    [Fact]
    public Task Each_message_gets_its_number_and_new_ids_and_edits_do_not_reach_a_started_run() => UiThread.RunAsync(async () =>
    {
        var vm = Panel();
        vm.SetFields("Pay {{$number}}", ("n", "{{$number}}"));
        vm.Body = """{"n":{{$number}},"id":"{{$guid}}","who":"{{who}}"}""";
        vm.PlaceholderFields[0].Value = "Ann";
        vm.IsBulk = true;
        vm.BulkCountText = "250";
        Assert.Equal("Send 250", vm.SendLabel);
        Assert.Equal("250 messages, as fast as the namespace takes them.", vm.BulkPreview);

        await vm.SendCommand.ExecuteAsync(null);
        vm.Body = "changed";
        await vm.Bulk.Run;

        Assert.Equal(250, _service.Sent.Count);
        Assert.StartsWith("""{"n":1,"id":""", Bodies[0], StringComparison.Ordinal);
        Assert.All(Bodies, b => Assert.EndsWith("""
            "who":"Ann"}
            """, b, StringComparison.Ordinal));
        Assert.Equal(250, Bodies.Distinct().Count());
        Assert.Equal("Pay 250", _service.Sent[^1].Message.Subject);
        Assert.Equal(250L, _service.Sent[^1].Message.ApplicationProperties["n"]);
        Assert.Equal(250, _service.Sent.Select(s => s.Message.MessageId).Distinct().Count());
        Assert.StartsWith("Sent 250 messages to payments in ", vm.Bulk.Status, StringComparison.Ordinal);
        Assert.False(vm.Bulk.Failed);
        Assert.False(vm.Bulk.HasRest);
    });

    [Fact]
    public Task A_masstransit_message_gets_a_new_envelope_each_time() => UiThread.RunAsync(async () =>
    {
        var vm = Panel();
        vm.ApplyTemplate("urn:message:Sample.Contracts:PaymentCaptured", """{"n":{{$number}}}""");
        vm.IsBulk = true;
        vm.BulkCountText = "3";

        await vm.SendCommand.ExecuteAsync(null);
        await vm.Bulk.Run;

        var envelopes = _service.Sent.Select(s => System.Text.Json.Nodes.JsonNode.Parse(s.Message.Body.Span)!).ToList();
        Assert.Equal([1, 2, 3], envelopes.Select(e => e["message"]!["n"]!.GetValue<int>()));
        Assert.Equal(3, envelopes.Select(e => e["conversationId"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(_service.Sent.Select(s => s.Message.MessageId), envelopes.Select(e => e["messageId"]!.GetValue<string>()));
    });

    [Fact]
    public void Bad_numbers_block_send_and_the_preview_says_how_long_it_takes()
    {
        var vm = Panel();
        vm.IsBulk = true;
        vm.BulkCountText = "lots";
        Assert.NotNull(vm.BulkError);
        Assert.Null(vm.BulkPreview);
        Assert.Equal("Send", vm.SendLabel);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.BulkCountText = "1001";
        vm.BulkRateText = "50";
        Assert.Null(vm.BulkError);
        Assert.StartsWith($"{1001:N0} messages, in about 20 s. They differ only in their IDs", vm.BulkPreview, StringComparison.Ordinal);
        Assert.True(vm.SendCommand.CanExecute(null));

        vm.Body = """{"n":{{$number}}}""";
        Assert.EndsWith("in about 20 s.", vm.BulkPreview, StringComparison.Ordinal);

        vm.IsBulk = false;
        vm.BulkCountText = "lots";
        Assert.Null(vm.BulkError);
        Assert.True(vm.SendCommand.CanExecute(null));
    }

    [Fact]
    public void Send_many_and_send_later_exclude_each_other()
    {
        var vm = Panel();
        vm.IsScheduling = true;
        vm.IsBulk = true;
        Assert.False(vm.IsScheduling);
        vm.IsScheduling = true;
        Assert.False(vm.IsBulk);
        Assert.Equal("Schedule", vm.SendLabel);
    }

    [Fact]
    public Task A_single_send_is_number_one_and_keeps_its_id_unset() => UiThread.RunAsync(async () =>
    {
        var vm = Panel();
        vm.Body = "{{$number}}";
        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal("1", Assert.Single(Bodies));
        Assert.Null(_service.Sent[0].Message.MessageId);
        Assert.False(vm.Bulk.HasStatus);
    });

    [Fact]
    public Task Azure_starts_with_a_gentle_rate_and_a_large_run_needs_the_name_typed() => UiThread.RunAsync(async () =>
    {
        var vm = Panel(new AzureProfile { Name = "prod" });
        vm.IsBulk = true;
        Assert.Equal("50", vm.BulkRateText);
        Assert.Null(vm.BulkWarning);
        vm.BulkRateText = "";
        vm.BulkCountText = "101";
        Assert.Contains("other apps", vm.BulkWarning, StringComparison.Ordinal);

        _dialogs.ConfirmResult = false;
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Equal("payments", Assert.Single(_dialogs.TypedConfirmations));
        Assert.Contains("prod", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.False(vm.Bulk.HasStatus);
        Assert.Empty(_service.Sent);

        vm.BulkCountText = "100";
        await vm.SendCommand.ExecuteAsync(null);
        await vm.Bulk.Run;
        Assert.Single(_dialogs.Confirmations);
        Assert.Equal(100, _service.Sent.Count);
    });

    [Fact]
    public void A_fixed_message_id_is_pointed_out_where_duplicates_are_dropped()
    {
        var once = EntityPath.Queue("once");
        var graph = new RoutingGraph([EntityDescriptor.From(once, new QueueSettings { RequiresDuplicateDetection = true })]);
        var vm = Panel(path: once, graph: graph);
        vm.IsBulk = true;
        Assert.Null(vm.BulkWarning);

        vm.UseJsonCommand.Execute(null);
        vm.Json = """{ "MessageId": "same" }""";
        Assert.Contains("only the first is kept", vm.BulkWarning, StringComparison.Ordinal);
        vm.Json = """{ "MessageId": "m-{{$number}}" }""";
        Assert.Null(vm.BulkWarning);
    }

    // ---- The window's bar ----

    [Fact]
    public Task What_a_failed_run_did_not_send_goes_on_from_there() => UiThread.RunAsync(async () =>
    {
        var bulk = new BulkSendViewModel(_dialogs);
        var sender = new ScriptedSender(new JumpClock()) { Fails = i => i == 1 ? new PartialSendException(20, new InvalidOperationException("too odd")) : null };
        _service.Sender = sender;
        var composer = new MessageComposer { Target = Payments, Body = "{{$number}}" };

        Assert.True(await bulk.StartAsync(new BulkSendRequest(_service, composer, 1, 300, null)));
        Assert.True(bulk.IsRunning);
        Assert.False(await bulk.StartAsync(new BulkSendRequest(_service, composer, 1, 5, null))); // one at a time
        await bulk.Run;

        Assert.True(bulk.Failed);
        Assert.StartsWith("120 of 300 messages sent to payments, then sending failed.", bulk.Status, StringComparison.Ordinal);
        Assert.Equal("Send the other 180", bulk.RestLabel);

        await bulk.SendRestCommand.ExecuteAsync(null);
        await bulk.Run;
        Assert.False(bulk.Failed);
        Assert.False(bulk.HasRest);
        Assert.Equal(Enumerable.Range(1, 300), sender.Numbers);

        bulk.DismissCommand.Execute(null);
        Assert.False(bulk.HasStatus);
    });

    [Fact]
    public Task A_run_outlives_the_open_entity_holds_off_an_update_and_stops_on_disconnect() => UiThread.RunAsync(async () =>
    {
        var connections = new FakeConnectionService([.. SampleTopology.Build()]);
        using var updates = new UpdateViewModel(new UpdateTests.FakeUpdater(), checkAutomatically: false, _ => { });
        var vm = new MainWindowViewModel(
            new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections, _dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), updates: updates);
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.Browser.SelectedRow = vm.Browser.Find(Payments);
        var panel = vm.Detail!.Routing!;
        panel.IsBulk = true;
        panel.BulkCountText = "1000";
        panel.BulkRateText = "1";
        await panel.SendCommand.ExecuteAsync(null);

        Assert.True(vm.BulkSend.IsRunning);
        Assert.True(updates.IsAppBusy!());
        Assert.False(panel.SendCommand.CanExecute(null)); // a second bulk send waits its turn
        panel.IsBulk = false;
        Assert.True(panel.SendCommand.CanExecute(null)); // a single one doesn't

        vm.Browser.SelectedRow = vm.Browser.Find(EntityPath.TopicPath("notifications"));
        Assert.NotSame(panel, vm.Detail?.Routing);
        Assert.True(vm.BulkSend.IsRunning);

        // Closing this soon could otherwise stop the run before its first message.
        for (var i = 0; i < 500 && vm.BulkSend.Status?.Contains("… 0 of", StringComparison.Ordinal) == true; i++)
        {
            await Task.Delay(10, Ct);
        }

        var run = vm.BulkSend.Run;
        await vm.DisposeAsync();
        Assert.True((await run)!.Cancelled);
        Assert.False(updates.IsAppBusy());
        Assert.InRange(connections.Messages.Sent.Count, 1, 60);
    });

    [Fact]
    public Task Exiting_does_not_need_the_window_thread() => UiThread.RunAsync(async () =>
    {
        var bulk = new BulkSendViewModel(_dialogs);
        await bulk.StartAsync(new BulkSendRequest(_service, new MessageComposer { Target = Payments }, 1, 1000, 1));

        Assert.True(bulk.StopSendingAsync().Wait(TimeSpan.FromSeconds(10), Ct)); // blocks this thread, as the app's exit does
        Assert.True((await bulk.Run)!.Cancelled);
    });

    /// <summary>Waits end at once, moving the time on by as much.</summary>
    private sealed class JumpClock : TimeProvider
    {
        private long _ticks;

        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch + Elapsed;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero)
            {
                Advance(dueTime);
            }

            return System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
        }
    }

    private sealed class Reports(Action<BulkSendProgress> show) : IProgress<BulkSendProgress>
    {
        public void Report(BulkSendProgress value) => show(value);
    }

    /// <summary>Records what arrives; each call (from 0) can take time or fail.</summary>
    private sealed class ScriptedSender(JumpClock clock) : IMessageSender
    {
        public List<IReadOnlyList<OutgoingMessage>> Batches { get; } = [];

        public IEnumerable<int> Numbers => Batches.SelectMany(b => b).Select(m => int.Parse(Encoding.UTF8.GetString(m.Body.Span), System.Globalization.CultureInfo.InvariantCulture));

        public int Calls { get; private set; }

        public Func<int, TimeSpan>? Takes { get; init; }

        public Func<int, Exception?>? Fails { get; init; }

        public Task SendAsync(IReadOnlyList<OutgoingMessage> messages, CancellationToken cancellationToken = default)
        {
            var call = Calls++;
            clock.Advance(Takes?.Invoke(call) ?? TimeSpan.Zero);
            var error = Fails?.Invoke(call);
            Batches.Add(error is null ? messages : [.. messages.Take((error as PartialSendException)?.SentCount ?? 0)]);
            return error is null ? Task.CompletedTask : Task.FromException(error);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
