using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class ScheduledMessagesTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static readonly Guid ProfileId = Guid.NewGuid();

    /// <summary>Monday 30 November 2026, 10:00 local (09:00 UTC; the test zone is UTC+1).</summary>
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 9, 0, 0, TimeSpan.Zero);

    private static readonly EntityPath Payments = EntityPath.Queue("payments");

    private static readonly EntityPath Orders = EntityPath.TopicPath("orders");

    private readonly FixedTime _time = new(Now);
    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly InMemoryScheduledLog _log = new();
    private readonly TempDir _dir = new();

    private TimeZoneInfo Zone => _time.LocalTimeZone;

    public void Dispose() => _dir.Dispose();

    // ---- Reading the "Send later" box ----

    [Theory]
    [InlineData("+10m", 10 * 60)]
    [InlineData("10m", 10 * 60)]
    [InlineData("in 2 hours", 2 * 3600)]
    [InlineData("1h30m", 90 * 60)]
    [InlineData("+1d", 24 * 3600)]
    [InlineData("90s", 90)]
    [InlineData("1 h 15 min", 75 * 60)]
    [InlineData("2w", 14 * 24 * 3600)]
    public void Delays_count_from_now(string text, int seconds)
    {
        Assert.True(ScheduleTime.TryParse(text, Now, Zone, out var at, out var error), error);
        Assert.Equal(Now.AddSeconds(seconds), at);
    }

    [Fact]
    public void A_time_today_is_local_and_moves_to_tomorrow_once_passed()
    {
        Assert.True(ScheduleTime.TryParse("14:30", Now, Zone, out var later, out _));
        Assert.Equal(new DateTimeOffset(2026, 11, 30, 14, 30, 0, TimeSpan.FromHours(1)), later);

        Assert.True(ScheduleTime.TryParse("08:00", Now, Zone, out var passed, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.FromHours(1)), passed);

        Assert.True(ScheduleTime.TryParse("tomorrow 09:00", Now, Zone, out var tomorrow, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(1)), tomorrow);

        // "today" says the user means today, so a passed time is an error rather than tomorrow.
        Assert.False(ScheduleTime.TryParse("today 08:00", Now, Zone, out _, out var error));
        Assert.Equal("That time has already passed.", error);
    }

    [Fact]
    public void Dates_are_local_unless_an_offset_is_given()
    {
        Assert.True(ScheduleTime.TryParse("2026-12-01 09:00", Now, Zone, out var local, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(1)), local);

        Assert.True(ScheduleTime.TryParse("2026-12-01T09:00:30", Now, Zone, out var seconds, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 30, TimeSpan.FromHours(1)), seconds);

        Assert.True(ScheduleTime.TryParse("2026-12-01T09:00:00Z", Now, Zone, out var utc, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), utc);

        Assert.True(ScheduleTime.TryParse("2026-12-01T09:00:00-05:00", Now, Zone, out var offset, out _));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 14, 0, 0, TimeSpan.Zero), offset);
    }

    [Theory]
    [InlineData("", "Enter when to send")]
    [InlineData("soon", "isn't a time")]
    [InlineData("+0m", "more than zero")]
    [InlineData("2026-11-29 09:00", "already passed")]
    [InlineData("tomorrow", "Write a time after")]
    [InlineData("25:00", "isn't a time")]
    public void Unusable_times_say_why(string text, string expected)
    {
        Assert.False(ScheduleTime.TryParse(text, Now, Zone, out _, out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void Clocks_going_forward_leave_a_gap()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday));
        var zone = TimeZoneInfo.CreateCustomTimeZone("Dst", TimeSpan.Zero, "Dst", "Dst", "Dst Summer", [rule]);

        Assert.False(ScheduleTime.TryParse("2027-03-28 02:30", Now, zone, out _, out var error));
        Assert.Contains("doesn't exist", error, StringComparison.Ordinal);
        Assert.True(ScheduleTime.TryParse("2027-03-28 03:30", Now, zone, out var after, out _));
        Assert.Equal(TimeSpan.FromHours(1), after.Offset);
    }

    [Theory]
    [InlineData(30, "in 30 s")]
    [InlineData(600, "in 10 min")]
    [InlineData(3600, "in 1 h")]
    [InlineData(3600 + 300, "in 1 h 5 min")]
    [InlineData(3 * 86400 + 4 * 3600, "in 3 d 4 h")]
    [InlineData(-5, "due now")]
    public void Relative_times_read_naturally(int seconds, string expected) =>
        Assert.Equal(expected, ScheduleTime.Relative(Now.AddSeconds(seconds), Now));

    [Fact]
    public void Sequence_numbers_take_lists_and_ranges()
    {
        Assert.True(ScheduledMessagesViewModel.TryParseSequences("12, 15 40-42;12", out var list, out _));
        Assert.Equal([12L, 15, 40, 41, 42], list);
        Assert.False(ScheduledMessagesViewModel.TryParseSequences("12, abc", out _, out var error));
        Assert.Contains("abc", error, StringComparison.Ordinal);
        Assert.False(ScheduledMessagesViewModel.TryParseSequences("1-999999", out _, out _));
    }

    // ---- Send later ----

    private RoutingViewModel Routing(EntityPath path, ConnectionProfile? profile = null, Action<EntityPath>? showScheduled = null) =>
        new(path, new RoutingGraph(SampleTopology.Build()), _service, profile ?? new EmulatorProfile { Id = ProfileId, Name = "Local" }, time: _time,
            dialogs: _dialogs, scheduledLog: _log, showScheduled: showScheduled);

    [Fact]
    public async Task Send_later_schedules_and_remembers_the_sequence_number()
    {
        EntityPath? shown = null;
        var vm = Routing(Payments, showScheduled: p => shown = p);
        vm.Subject = "Refund";
        vm.IsScheduling = true;
        vm.ScheduleText = "+15m";
        Assert.Equal("Schedule", vm.SendLabel);
        Assert.Equal("Enqueued at 2026-11-30 10:15:00 (in 15 min).", vm.SchedulePreview);

        await vm.SendCommand.ExecuteAsync(null);

        var (path, message, at, seq) = Assert.Single(_service.Scheduled);
        Assert.Equal(Payments, path);
        Assert.Equal(Now.AddMinutes(15), at);
        Assert.Equal("Refund", message.Subject);
        Assert.Empty(_service.Sent);
        Assert.False(vm.SendFailed);
        Assert.Equal($"Scheduled on payments for 2026-11-30 10:15:00 (in 15 min) as sequence {seq}.", vm.SendStatus);
        Assert.True(vm.LastSendScheduled);

        var logged = Assert.Single(await _log.LoadAsync(ProfileId, Payments.ToString(), Now, Ct));
        Assert.Equal(seq, logged.SequenceNumber);
        Assert.Equal("Refund", logged.Subject);

        vm.ShowScheduledCommand.Execute(null);
        Assert.Equal(Payments, shown);
    }

    [Fact]
    public async Task A_subscription_schedules_on_its_topic()
    {
        var vm = Routing(EntityPath.SubscriptionPath("orders", "billing"));
        vm.IsScheduling = true;
        Assert.Equal("Schedule to orders", vm.SendLabel);
        Assert.EndsWith("It waits on orders until then.", vm.SchedulePreview, StringComparison.Ordinal);

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(Orders, Assert.Single(_service.Scheduled).Path);
        Assert.Contains("Keep the sequence number", vm.SendStatus, StringComparison.Ordinal);
        Assert.Single(await _log.LoadAsync(ProfileId, Orders.ToString(), Now, Ct));
    }

    [Fact]
    public async Task A_bad_time_blocks_sending()
    {
        var vm = Routing(Payments);
        vm.IsScheduling = true;
        vm.ScheduleText = "yesterday";
        Assert.True(vm.HasScheduleError);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.IsScheduling = false;
        Assert.False(vm.HasScheduleError);
        Assert.True(vm.SendCommand.CanExecute(null));
        await vm.SendCommand.ExecuteAsync(null);
        Assert.Single(_service.Sent);
        Assert.Empty(_service.Scheduled);
    }

    [Fact]
    public async Task Relative_times_count_from_the_moment_of_sending()
    {
        var vm = Routing(Payments);
        vm.PickScheduleCommand.Execute("+1h");
        Assert.True(vm.IsScheduling);
        _time.Now = Now.AddMinutes(5);

        await vm.SendCommand.ExecuteAsync(null);

        Assert.Equal(Now.AddMinutes(65), Assert.Single(_service.Scheduled).At);
    }

    [Fact]
    public void Loading_a_scheduled_message_keeps_its_time()
    {
        var vm = Routing(Payments);
        vm.LoadMessage(FakeMessageService.ScheduledMessage(7, Now.AddHours(2), "Later"));

        Assert.True(vm.IsScheduling);
        Assert.Equal("2026-11-30 12:00:00", vm.ScheduleText);
        Assert.Contains("original stays scheduled", vm.TemplateStatus, StringComparison.Ordinal);
    }

    // ---- The Scheduled tab ----

    private ScheduledMessagesViewModel Scheduled(EntityPath path, ConnectionProfile? profile = null, Func<EntityRuntimeCounts?>? counts = null, Action<ServiceBusMessageView>? editAndSend = null) =>
        new(path, _service, profile ?? new EmulatorProfile { Id = ProfileId, Name = "Local" }, _dialogs, _log, counts: counts, editAndSend: editAndSend, time: _time);

    [Fact]
    public async Task A_queue_lists_only_messages_still_waiting_soonest_first()
    {
        var q = _service.Queue(Payments);
        q.Add(FakeMessageService.Message(1, "Active"));
        q.Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(3), "Later"));
        q.Add(FakeMessageService.ScheduledMessage(3, Now.AddMinutes(5), "Soon"));
        q.Add(FakeMessageService.ScheduledMessage(4, Now.AddMinutes(-1), "Already enqueued")); // as the emulator leaves them
        var vm = Scheduled(Payments);

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(["Soon", "Later"], vm.Rows.Select(r => r.Title));
        Assert.Equal("in 5 min", vm.Rows[0].RelativeText);
        Assert.Equal("2026-11-30 10:05:00", vm.Rows[0].WhenText);
        Assert.Same(vm.Rows[0], vm.SelectedRow);
        Assert.Contains(vm.SelectedProperties, p => p.Name == "Scheduled for");
        Assert.Equal("2 scheduled", vm.CountText);
        Assert.Null(vm.TopicNote);
    }

    [Fact]
    public async Task Cancelling_checked_messages_removes_them()
    {
        var q = _service.Queue(Payments);
        q.Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1)));
        q.Add(FakeMessageService.ScheduledMessage(3, Now.AddHours(2)));
        q.Add(FakeMessageService.ScheduledMessage(4, Now.AddHours(3)));
        var vm = Scheduled(Payments);
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Rows[0].IsChecked = true;
        vm.Rows[2].IsChecked = true;
        Assert.Equal("Cancel 2…", vm.CancelLabel);
        await vm.CancelCommand.ExecuteAsync(null);

        Assert.Equal([2L, 4], Assert.Single(_service.Cancelled).Sequences);
        Assert.Equal([3L], vm.Rows.Select(r => r.SequenceNumber));
        Assert.Equal("Cancelled 2 scheduled messages.", vm.Status);
        Assert.Contains("never enqueued", Assert.Single(_dialogs.Confirmations), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_all_on_Azure_needs_the_name_typed()
    {
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1)));
        var vm = Scheduled(Payments, new AzureProfile { Id = ProfileId, Name = "prod" });
        await vm.RefreshCommand.ExecuteAsync(null);

        _dialogs.ConfirmResult = false;
        await vm.CancelAllCommand.ExecuteAsync(null);
        Assert.Equal("payments", Assert.Single(_dialogs.TypedConfirmations));
        Assert.Empty(_service.Cancelled);

        _dialogs.ConfirmResult = true;
        await vm.CancelAllCommand.ExecuteAsync(null);
        Assert.Empty(vm.Rows);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task Read_only_profiles_can_look_but_not_cancel()
    {
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1)));
        var vm = Scheduled(Payments, new AzureProfile { Id = ProfileId, Name = "prod", ReadOnly = true });
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Single(vm.Rows);
        Assert.False(vm.CancelCommand.CanExecute(null));
        Assert.False(vm.CancelAllCommand.CanExecute(null));
        Assert.False(vm.CancelBySequenceCommand.CanExecute(null));
        Assert.False(vm.RescheduleCommand.CanExecute(null));
        Assert.NotNull(vm.ModifyDisabledReason);
    }

    [Fact]
    public async Task Rescheduling_schedules_a_copy_then_cancels_the_original()
    {
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1), "Refund", """{"id":1}"""));
        var vm = Scheduled(Payments);
        await vm.RefreshCommand.ExecuteAsync(null);

        _dialogs.PromptAnswer = "tomorrow 09:00";
        await vm.RescheduleCommand.ExecuteAsync(null);

        Assert.Equal("2026-11-30 11:00:00", Assert.Single(_dialogs.Prompts)); // starts at its current time
        var (_, copy, at, seq) = Assert.Single(_service.Scheduled);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(1)), at);
        Assert.Equal("Refund", copy.Subject);
        Assert.Equal([2L], Assert.Single(_service.Cancelled).Sequences);
        var row = Assert.Single(vm.Rows);
        Assert.Equal(seq, row.SequenceNumber);
        Assert.StartsWith("Moved message 2 to 2026-12-01 09:00:00", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_bad_reschedule_time_changes_nothing()
    {
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1)));
        var vm = Scheduled(Payments);
        await vm.RefreshCommand.ExecuteAsync(null);

        _dialogs.PromptAnswer = "last week";
        await vm.RescheduleCommand.ExecuteAsync(null);

        Assert.Empty(_service.Scheduled);
        Assert.Empty(_service.Cancelled);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public async Task Edit_and_send_hands_over_the_message()
    {
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, Now.AddHours(1)));
        ServiceBusMessageView? handed = null;
        var vm = Scheduled(Payments, editAndSend: m => handed = m);
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.EditAndSendCommand.Execute(null);

        Assert.Equal(2, handed?.SequenceNumber);
    }

    [Fact]
    public async Task A_topic_lists_what_AZBStudio_scheduled_there()
    {
        await _log.AddAsync(ProfileId, Orders.ToString(), new ScheduledEntry { SequenceNumber = 9, EnqueueAt = Now.AddHours(1), Subject = "OrderPlaced", BodyPreview = "{}" }, Ct);
        await _log.AddAsync(ProfileId, Orders.ToString(), new ScheduledEntry { SequenceNumber = 8, EnqueueAt = Now.AddMinutes(-1) }, Ct);
        await _log.AddAsync(ProfileId, EntityPath.TopicPath("other").ToString(), new ScheduledEntry { SequenceNumber = 7, EnqueueAt = Now.AddHours(1) }, Ct);
        var vm = Scheduled(Orders, new AzureProfile { Id = ProfileId, Name = "prod" }, counts: () => new EntityRuntimeCounts(0, 0, 5, 0, Now));

        await vm.RefreshCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.Rows);
        Assert.Equal("OrderPlaced", row.Title);
        Assert.Null(row.Message);
        Assert.False(vm.RescheduleCommand.CanExecute(null)); // no body to copy
        Assert.Contains("Service Bus counts 5 scheduled", vm.TopicNote, StringComparison.Ordinal);

        await vm.CancelCommand.ExecuteAsync(null);

        var (path, sequences) = Assert.Single(_service.Cancelled);
        Assert.Equal(Orders, path);
        Assert.Equal([9L], sequences);
        Assert.Empty(vm.Rows);
        Assert.Empty(await _log.LoadAsync(ProfileId, Orders.ToString(), Now, Ct));
    }

    [Fact]
    public async Task Cancel_by_sequence_number_reaches_messages_scheduled_elsewhere()
    {
        var vm = Scheduled(Orders);
        _dialogs.PromptAnswer = "41, 43-44";

        await vm.CancelBySequenceCommand.ExecuteAsync(null);

        Assert.Equal([41L, 43, 44], Assert.Single(_service.Cancelled).Sequences);
        Assert.Equal("Cancelled 3 scheduled messages.", vm.Status);

        _dialogs.PromptAnswer = "forty";
        await vm.CancelBySequenceCommand.ExecuteAsync(null);
        Assert.Single(_service.Cancelled);
        Assert.True(vm.StatusIsError);
    }

    [Fact]
    public void Only_queues_and_topics_have_a_Scheduled_tab()
    {
        Assert.Contains("Scheduled", EntityDetailViewModel.BuildTabs(EntityKind.Queue).Select(t => t.Label));
        Assert.Contains("Scheduled", EntityDetailViewModel.BuildTabs(EntityKind.Topic).Select(t => t.Label));
        Assert.DoesNotContain("Scheduled", EntityDetailViewModel.BuildTabs(EntityKind.Subscription).Select(t => t.Label));
        Assert.Throws<ArgumentException>(() => Scheduled(EntityPath.SubscriptionPath("orders", "billing")));
    }

    [Fact]
    public async Task Peeked_scheduled_messages_are_tagged_on_the_Messages_tab()
    {
        var later = DateTimeOffset.UtcNow.AddHours(1);
        _service.Queue(Payments).Add(FakeMessageService.ScheduledMessage(2, later));
        _service.Queue(Payments).Add(FakeMessageService.Message(3));
        var vm = new MessagesViewModel(Payments, SubQueue.None, _service, new EmulatorProfile { Name = "Local" }, _dialogs);

        await vm.PeekCommand.ExecuteAsync(null);

        Assert.True(vm.Messages[0].IsScheduled);
        Assert.StartsWith("scheduled ", vm.Messages[0].ScheduledTag, StringComparison.Ordinal);
        Assert.False(vm.Messages[1].IsScheduled);
    }

    // ---- The local log ----

    [Fact]
    public async Task The_log_file_keeps_entries_until_their_time_passes()
    {
        var file = Path.Combine(_dir.Path, "scheduled.json");
        using (var log = new JsonScheduledLog(file, _time))
        {
            await log.AddAsync(ProfileId, "orders", new ScheduledEntry { SequenceNumber = 1, EnqueueAt = Now.AddMinutes(10) }, Ct);
            await log.AddAsync(ProfileId, "orders", new ScheduledEntry { SequenceNumber = 2, EnqueueAt = Now.AddHours(1) }, Ct);
            await log.AddAsync(Guid.NewGuid(), "orders", new ScheduledEntry { SequenceNumber = 3, EnqueueAt = Now.AddHours(1) }, Ct);
        }

        using var reopened = new JsonScheduledLog(file, _time);
        Assert.Equal([1L, 2], (await reopened.LoadAsync(ProfileId, "orders", Now, Ct)).Select(e => e.SequenceNumber));
        Assert.Equal([2L], (await reopened.LoadAsync(ProfileId, "orders", Now.AddMinutes(30), Ct)).Select(e => e.SequenceNumber));

        await reopened.RemoveAsync(ProfileId, "orders", [2], Ct);
        Assert.Equal([1L], (await reopened.LoadAsync(ProfileId, "orders", Now, Ct)).Select(e => e.SequenceNumber));

        await reopened.DeleteProfileAsync(ProfileId, Ct);
        Assert.Empty(await reopened.LoadAsync(ProfileId, "orders", Now, Ct));
    }

    [Fact]
    public async Task A_damaged_log_file_is_set_aside()
    {
        var file = Path.Combine(_dir.Path, "scheduled.json");
        Directory.CreateDirectory(_dir.Path);
        await File.WriteAllTextAsync(file, "{ not json", TestContext.Current.CancellationToken);
        using var log = new JsonScheduledLog(file, _time);

        Assert.Empty(await log.LoadAsync(ProfileId, "orders", Now, Ct));
        Assert.True(File.Exists(file + ".bad"));
        await log.AddAsync(ProfileId, "orders", new ScheduledEntry { SequenceNumber = 1, EnqueueAt = Now.AddHours(1) }, Ct);
        Assert.Single(await log.LoadAsync(ProfileId, "orders", Now, Ct));
    }

    // ---- Dashboard ----

    private static EntityRowViewModel Row(EntityDescriptor d) => new(new CachedEntity(d, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null));

    [Fact]
    public async Task The_dashboard_lists_topics_for_their_scheduled_count_and_links_it()
    {
        var counts = new Dictionary<EntityPath, EntityRuntimeCounts>
        {
            [Payments] = new(1, 0, 2, 0, Now),
            [Orders] = new(0, 0, 4, 0, Now),
            [EntityPath.SubscriptionPath("orders", "audit")] = new(3, 0, 0, 0, Now),
        };
        EntityPath? opened = null;
        using var vm = new DashboardViewModel(
            [Row(E.Queue("payments")), Row(E.Topic("orders")), Row(E.Sub("orders", "audit"))],
            RuntimeCountsBatch.FromSingle((p, _) => Task.FromResult(counts[p])),
            openScheduled: p => opened = p);
        await vm.RefreshCommand.ExecuteAsync(null);

        var topic = vm.AllRows.Single(r => r.IsTopic);
        Assert.Equal("4", topic.ScheduledText);
        Assert.Equal("–", topic.ActiveText);
        Assert.True(topic.HasScheduled);
        var sub = vm.AllRows.Single(r => r.IsSubscription);
        Assert.Equal("–", sub.ScheduledText);
        Assert.False(sub.HasScheduled);
        Assert.Equal(6, vm.TotalScheduled);

        vm.SelectedSort = DashboardViewModel.Sorts.Single(s => s.Sort == DashboardSort.Scheduled);
        Assert.Equal("orders", vm.Rows[0].Name);

        vm.OpenScheduledCommand.Execute(topic);
        Assert.Equal(Orders, opened);
        opened = null;
        vm.OpenScheduledCommand.Execute(sub);
        Assert.Null(opened);
    }

    [Fact]
    public void The_emulator_dashboard_leaves_topics_out()
    {
        using var vm = new DashboardViewModel(
            [Row(E.Queue("payments")), Row(E.Topic("orders"))],
            RuntimeCountsBatch.FromSingle((_, _) => Task.FromResult(new EntityRuntimeCounts(0, 0, 0, 0, Now))),
            profile: new EmulatorProfile { Name = "Local" });

        Assert.Equal(Payments, Assert.Single(vm.AllRows).Path);
        Assert.Contains("topics aren't listed", vm.EmulatorNote, StringComparison.Ordinal);
    }
}
