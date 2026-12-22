using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class SessionTests : IAsyncDisposable
{
    private static readonly EntityPath Orders = EntityPath.Queue("orders");

    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();

    private MessagesViewModel Create(bool readOnly = false, SubQueue subQueue = SubQueue.None) =>
        new(Orders, subQueue, _service, readOnly ? new AzureProfile { Name = "Prod", ReadOnly = true } : new EmulatorProfile { Name = "Local" }, _dialogs, requiresSession: true);

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private void Seed(params string[] sessions)
    {
        for (var i = 0; i < sessions.Length; i++)
        {
            _service.Queue(Orders).Add(FakeMessageService.Message(i + 1) with { SessionId = sessions[i] });
        }
    }

    private static Task Pick(MessagesViewModel vm, string? id)
    {
        vm.Sessions!.Selected = new SessionOption(id);
        return vm.PeekCommand.ExecutionTask ?? Task.CompletedTask;
    }

    private static long[] Shown(MessagesViewModel vm) => [.. vm.Messages.Select(m => m.SequenceNumber)];

    [Fact]
    public async Task Peek_lists_sessions_without_locking_and_a_picked_one_shows_only_its_messages()
    {
        Seed("a", "b", "a", "c");
        _service.SessionFake.State["idle"] = [1];
        var vm = Create();

        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal([null, "a", "b", "c", "idle"], vm.Sessions!.Options.Select(o => o.Id));
        Assert.Equal("4 sessions", vm.Sessions.ListText);
        Assert.Equal([1, 2, 3, 4], Shown(vm));

        await Pick(vm, "a");
        Assert.Equal([1, 3], Shown(vm));
        Assert.Equal("a", vm.Sessions.SelectedId);

        await Pick(vm, "idle");
        Assert.Equal("No messages in session idle.", vm.EmptyText);
        Assert.Equal(0, _service.SessionFake.Accepts);
    }

    [Fact]
    public async Task Load_more_in_a_session_carries_on_past_other_sessions()
    {
        Seed([.. Enumerable.Range(0, 700).Select(i => i % 7 == 0 ? "a" : "b")]);
        var vm = Create();
        vm.BatchSize = 60;
        await Pick(vm, "a");
        Assert.Equal(60, vm.LoadedCount);
        Assert.True(vm.HasMore);

        await vm.LoadMoreCommand.ExecuteAsync(null);
        Assert.Equal(100, vm.LoadedCount);
        Assert.False(vm.HasMore);
        Assert.Equal(100, Shown(vm).Distinct().Count());
        Assert.All(vm.Messages, m => Assert.Equal("a", m.SessionId));
    }

    [Fact]
    public async Task A_failed_listing_still_shows_messages_and_offers_the_sessions_seen()
    {
        Seed("a", "b");
        _service.SessionFake.ListError = new NotSupportedException("Not here.");
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.LoadedCount);
        Assert.Equal([null, "a", "b"], vm.Sessions!.Options.Select(o => o.Id));
        Assert.Contains("Not here.", vm.Sessions.ListText, StringComparison.Ordinal);
        Assert.False(vm.StatusIsError);
    }

    [Fact]
    public async Task Receiving_holds_one_session_and_settles_through_its_lock()
    {
        Seed("a", "b", "a");
        var vm = Create();
        await vm.ReceiveCommand.ExecuteAsync(null);

        Assert.Equal([1, 3], Shown(vm));
        Assert.Equal("a", vm.Sessions!.Held!.SessionId);
        await vm.CompleteCommand.ExecuteAsync(vm.Messages[0]);
        Assert.Equal((1, SettleAction.Complete), _service.Settled.Single());

        // Receiving again lets go first, so what wasn't settled comes round again.
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.Equal([3], Shown(vm));

        // Once it's drained, the next session is taken.
        await vm.CompleteCommand.ExecuteAsync(vm.Messages[0]);
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.Equal([2], Shown(vm));
        Assert.Equal(["b"], _service.SessionFake.Locked);

        await vm.Sessions.ReleaseCommand.ExecuteAsync(null);
        Assert.Empty(_service.SessionFake.Locked);
        Assert.False(vm.Sessions.IsHolding);
        Assert.False(vm.Messages.Single().IsLocked);
    }

    [Fact]
    public async Task A_session_in_use_or_empty_is_explained()
    {
        Seed("order-401");
        _service.SessionFake.InUse.Add("order-401");
        var vm = Create();
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.StartsWith("No session has messages", vm.Status, StringComparison.Ordinal);

        await Pick(vm, "order-401");
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.True(vm.StatusIsError);
        Assert.StartsWith("Session order-401 is locked by another consumer", vm.Status, StringComparison.Ordinal);

        await Pick(vm, "none");
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.Equal("Session none has nothing to receive.", vm.Status);
        Assert.Empty(_service.SessionFake.Locked);
    }

    [Fact]
    public async Task When_the_lock_runs_out_the_session_is_let_go()
    {
        Seed("a");
        _service.SessionFake.LockedUntil = DateTimeOffset.UtcNow.AddMilliseconds(300);
        var vm = Create();
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.True(vm.Sessions!.IsHolding);

        for (var i = 0; i < 100 && vm.Status?.Contains("ran out", StringComparison.Ordinal) != true; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        Assert.False(vm.Sessions.IsHolding);
        Assert.Contains("ran out", vm.Status, StringComparison.Ordinal);
        Assert.False(vm.Messages.Single().IsLocked);
        Assert.Empty(_service.SessionFake.Locked);
    }

    [Fact]
    public async Task State_is_read_saved_and_cleared_with_a_brief_lock()
    {
        var fake = _service.SessionFake;
        fake.State["a"] = Encoding.UTF8.GetBytes("{\"step\":1}");
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        var sessions = vm.Sessions!;
        Assert.False(sessions.ReadStateCommand.CanExecute(null));

        await Pick(vm, "a");
        await sessions.ReadStateCommand.ExecuteAsync(null);
        Assert.Equal("{\"step\":1}", sessions.StateText);
        Assert.False(sessions.SaveStateCommand.CanExecute(null)); // Unchanged.

        sessions.StateText = "{\"step\":2}";
        await sessions.SaveStateCommand.ExecuteAsync(null);
        Assert.Equal("{\"step\":2}", Encoding.UTF8.GetString(fake.State["a"]));
        Assert.Contains("session a in orders on Local", _dialogs.Confirmations.Single(), StringComparison.Ordinal);

        await sessions.ClearStateCommand.ExecuteAsync(null);
        Assert.False(fake.State.ContainsKey("a"));
        Assert.Equal("No state set.", sessions.StateSummary);
        Assert.Empty(fake.Locked);
    }

    [Fact]
    public async Task State_changed_by_someone_else_is_not_overwritten()
    {
        var fake = _service.SessionFake;
        fake.State["a"] = [(byte)'1'];
        var vm = Create();
        await Pick(vm, "a");
        await vm.Sessions!.ReadStateCommand.ExecuteAsync(null);
        fake.State["a"] = [(byte)'2'];

        vm.Sessions.StateText = "3";
        await vm.Sessions.SaveStateCommand.ExecuteAsync(null);
        Assert.Equal("2", Encoding.UTF8.GetString(fake.State["a"]));
        Assert.Contains("changed since you read it", vm.Status, StringComparison.Ordinal);
        Assert.Equal("3", vm.Sessions.StateText);
    }

    [Fact]
    public async Task Binary_state_can_be_cleared_but_not_edited()
    {
        _service.SessionFake.State["a"] = [0xff, 0xfe, 0x00];
        var vm = Create();
        await Pick(vm, "a");
        await vm.Sessions!.ReadStateCommand.ExecuteAsync(null);

        Assert.True(vm.Sessions.IsStateBinary);
        vm.Sessions.StateText = "x";
        Assert.False(vm.Sessions.SaveStateCommand.CanExecute(null));
        Assert.True(vm.Sessions.ClearStateCommand.CanExecute(null));
    }

    [Fact]
    public async Task Picking_another_session_forgets_the_state_shown()
    {
        _service.SessionFake.State["a"] = [(byte)'1'];
        var vm = Create();
        await Pick(vm, "a");
        await vm.Sessions!.ReadStateCommand.ExecuteAsync(null);
        await Pick(vm, "b");

        Assert.False(vm.Sessions.IsStateLoaded);
        Assert.False(vm.Sessions.ClearStateCommand.CanExecute(null));
    }

    [Fact]
    public async Task Purge_takes_the_picked_session_or_all_free_ones()
    {
        Seed("a", "b", "a", "c");
        _service.SessionFake.InUse.Add("c");
        var vm = Create();
        await Pick(vm, "a");
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Equal([2, 4], _service.Queue(Orders).Select(m => m.SequenceNumber));
        Assert.Contains("session a of orders", _dialogs.Confirmations.Single(), StringComparison.Ordinal);

        await Pick(vm, null);
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Equal([4], Shown(vm));
        Assert.Contains("Purged 1 message", vm.Status, StringComparison.Ordinal);
        Assert.Contains("1 session held by other consumers was skipped", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Entering_an_id_opens_a_session_that_is_not_listed()
    {
        Seed("a");
        _dialogs.PromptAnswer = "Later";
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.Sessions!.EnterIdCommand.ExecuteAsync(null);

        Assert.Equal("Later", vm.Sessions.SelectedId);
        Assert.Contains(new SessionOption("Later"), vm.Sessions.Options);
        Assert.Equal(0, vm.LoadedCount);
    }

    [Fact]
    public async Task A_read_only_profile_can_look_but_not_lock()
    {
        Seed("a", "b");
        var vm = Create(readOnly: true);
        await Pick(vm, "b");

        Assert.Equal([2], Shown(vm));
        Assert.False(vm.ReceiveCommand.CanExecute(null));
        Assert.False(vm.Sessions!.ReadStateCommand.CanExecute(null));
        Assert.Contains("read-only", vm.Sessions.StateHint, StringComparison.Ordinal);
        Assert.Equal(0, _service.SessionFake.Accepts);
    }

    [Fact]
    public void Dead_letter_queues_have_no_session_bar()
    {
        Assert.False(Create(subQueue: SubQueue.DeadLetter).HasSessions);
        Assert.Equal(
            "This entity requires sessions, so every message sent to it needs a Session ID.",
            ErrorMessages.Describe(new InvalidOperationException("The SessionId was not set on a message, and it cannot be sent to the entity."), null));
    }
}
