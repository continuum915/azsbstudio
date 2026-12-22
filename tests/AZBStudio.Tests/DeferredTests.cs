using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class DeferredTests : IAsyncDisposable
{
    private static readonly EntityPath Orders = EntityPath.Queue("orders");

    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private MessagesViewModel Create(ConnectionProfile? profile = null, SubQueue subQueue = SubQueue.None, bool sessions = false, bool duplicateDetection = false) =>
        new(Orders, subQueue, _service, profile ?? new EmulatorProfile { Name = "Local" }, _dialogs, duplicateDetection: _ => duplicateDetection, requiresSession: sessions);

    private void Seed(int active, params long[] deferred)
    {
        var list = _service.Queue(Orders);
        list.AddRange(Enumerable.Range(1, active).Select(i => FakeMessageService.Message(i)));
        list.AddRange(deferred.Select(Deferred));
        list.Sort((a, b) => a.SequenceNumber.CompareTo(b.SequenceNumber));
    }

    private static ServiceBusMessageView Deferred(long seq) => FakeMessageService.Message(seq) with { State = MessageState.Deferred };

    private static long[] Shown(MessagesViewModel vm) => [.. vm.Messages.Select(m => m.SequenceNumber)];

    [Fact]
    public async Task Find_deferred_reads_past_the_scan_limit_and_lists_only_deferred_ones()
    {
        Seed(MessagesViewModel.MaxScan + 10, 9001, 9002);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.False(vm.HasDeferred);

        await vm.FindDeferredCommand.ExecuteAsync(null);
        Assert.Equal([9001, 9002], Shown(vm));
        Assert.True(vm.HasDeferred);
        Assert.All(vm.Messages, m => Assert.True(m.IsDeferred));
        Assert.StartsWith("Found 2 deferred messages", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Finding_none_keeps_the_list()
    {
        Seed(3);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.FindDeferredCommand.ExecuteAsync(null);
        Assert.Equal([1, 2, 3], Shown(vm));
        Assert.Equal("No deferred messages: 3 messages read.", vm.Status);
    }

    [Fact]
    public async Task Only_the_deferred_ones_among_the_checked_are_settled()
    {
        Seed(2, 10, 11, 12);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.False(vm.CompleteDeferredCommand.CanExecute(null)); // An active message is selected.

        foreach (var row in vm.Messages.Where(m => m.SequenceNumber is 1 or 10 or 11))
        {
            row.IsChecked = true;
        }

        Assert.Equal("Complete 2…", vm.CompleteDeferredLabel);
        await vm.CompleteDeferredCommand.ExecuteAsync(null);
        var call = Assert.Single(_service.DeferredSettles);
        Assert.Equal([10, 11], call.Sequences);
        Assert.Equal(DeferredAction.Complete, call.Action);
        Assert.Equal([1, 2, 12], Shown(vm));
        Assert.Equal("Completed 2 messages.", vm.Status);
    }

    [Fact]
    public async Task Complete_needs_the_name_typed_on_azure_and_dead_letter_does_not()
    {
        Seed(0, 10, 11);
        var vm = Create(new AzureProfile { Name = "Prod" });
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.CompleteDeferredCommand.ExecuteAsync(null);
        await vm.DeadLetterDeferredCommand.ExecuteAsync(null);
        Assert.Equal(["orders", null], _dialogs.TypedConfirmations);
        Assert.Contains("deferred message 10 from orders on Prod", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Equal([DeferredAction.Complete, DeferredAction.DeadLetter], _service.DeferredSettles.Select(d => d.Action));
        Assert.False(vm.HasDeferred);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Return_to_queue_gets_new_ids_only_with_duplicate_detection(bool duplicateDetection)
    {
        Seed(0, 10);
        var vm = Create(duplicateDetection: duplicateDetection);
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.ReturnDeferredCommand.ExecuteAsync(null);
        Assert.Equal(duplicateDetection, Assert.Single(_service.DeferredSettles).Options.Edit?.NewMessageId == true);
        Assert.Equal(duplicateDetection, _dialogs.Confirmations[0].Contains("duplicate detection", StringComparison.Ordinal));
        Assert.Equal("Returned to the queue: 1 message.", vm.Status);
    }

    [Fact]
    public async Task Messages_a_consumer_took_meanwhile_leave_the_list_and_are_reported()
    {
        Seed(0, 10, 11);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.CheckAllCommand.Execute(null);
        _service.Queue(Orders).RemoveAll(m => m.SequenceNumber == 10);
        await vm.CompleteDeferredCommand.ExecuteAsync(null);
        Assert.Empty(vm.Messages);
        Assert.True(vm.StatusIsError);
        Assert.Equal("Completed 1 of 2. 1 was gone or no longer deferred.", vm.Status);
    }

    [Fact]
    public async Task A_run_that_stops_shows_what_is_still_in_the_queue()
    {
        Seed(1, 10, 11);
        var vm = Create();
        await vm.FindDeferredCommand.ExecuteAsync(null);
        vm.CheckAllCommand.Execute(null);
        _service.TransferError = "The queue is full.";
        await vm.ReturnDeferredCommand.ExecuteAsync(null);
        Assert.Equal([1, 10, 11], Shown(vm));
        Assert.True(vm.StatusIsError);
        Assert.Contains("The queue is full", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sessions_are_used_and_our_own_lock_is_let_go_first()
    {
        Seed(0, 10, 11);
        var list = _service.Queue(Orders);
        list[0] = list[0] with { SessionId = "a" };
        list[1] = list[1] with { SessionId = "b" };
        list.Add(FakeMessageService.Message(12) with { SessionId = "a" });
        _service.SessionFake.InUse.Add("b");
        var vm = Create(sessions: true);
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Sessions!.Selected = new SessionOption("a");
        await (vm.PeekCommand.ExecutionTask ?? Task.CompletedTask);
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.NotNull(vm.Sessions.Held);

        vm.Sessions.Selected = SessionOption.All;
        await (vm.PeekCommand.ExecutionTask ?? Task.CompletedTask);
        vm.CheckAllCommand.Execute(null);
        await vm.DeadLetterDeferredCommand.ExecuteAsync(null);
        Assert.True(Assert.Single(_service.DeferredSettles).RequiresSession);
        Assert.Null(vm.Sessions.Held);
        Assert.Equal([11, 12], Shown(vm));
        Assert.Contains("Session b is locked by another consumer", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Purge_says_deferred_messages_are_left()
    {
        Seed(2, 10);
        var vm = Create();
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Contains("Deferred messages stay.", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Equal([10], Shown(vm));
        Assert.StartsWith("Purged 2 messages from orders. Deferred messages are still here", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_only_profiles_can_find_but_not_settle()
    {
        Seed(1, 10);
        var vm = Create(new AzureProfile { Name = "Prod", ReadOnly = true });
        await vm.FindDeferredCommand.ExecuteAsync(null);
        Assert.Equal([10], Shown(vm));
        Assert.False(vm.CompleteDeferredCommand.CanExecute(null));
        Assert.False(vm.DeadLetterDeferredCommand.CanExecute(null));
        Assert.False(vm.ReturnDeferredCommand.CanExecute(null));
    }

    [Fact]
    public async Task Deferred_dead_letters_use_the_dead_letter_tools()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).Add(Deferred(10));
        var vm = Create(subQueue: SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.True(vm.HasDeferred);
        Assert.False(vm.CanSettleDeferredHere);
        Assert.False(vm.CompleteDeferredCommand.CanExecute(null));
        vm.CheckAllCommand.Execute(null);
        Assert.True(vm.DeleteCheckedCommand.CanExecute(null));
    }

    [Fact]
    public async Task State_can_be_searched()
    {
        Seed(2, 10);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.FilterText = "state:deferred";
        Assert.Equal([10], Shown(vm));
        vm.FilterText = "state=active";
        Assert.Equal([1, 2], Shown(vm));
    }
}
