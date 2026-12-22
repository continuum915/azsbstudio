using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>The Move or copy dialog: targets and suggestions, defaults, pre-checks, and running it from the message tabs.</summary>
public sealed class MoveMessagesTests : IAsyncDisposable
{
    private static readonly EntityPath ErrorQueue = EntityPath.Queue("order-service_error");
    private static readonly EntityPath Endpoint = EntityPath.Queue("order-service");
    private static readonly EntityPath Payments = EntityPath.Queue("payments");
    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();

    public ValueTask DisposeAsync() => _service.DisposeAsync();

    private static RoutingGraph Graph(params EntityDescriptor[] extra) =>
        new([.. SampleTopology.Build(), .. SampleTopology.MassTransit(), .. extra]);

    private static MoveContext Context(EntityPath source, SubQueue subQueue, RoutingGraph? graph = null)
    {
        graph ??= Graph();
        return MoveContext.From(graph, new MassTransitTopology(graph), source, subQueue);
    }

    private static MoveMessagesViewModel Dialog(EntityPath source, SubQueue subQueue, IReadOnlyList<ServiceBusMessageView> chosen,
        IReadOnlyList<ServiceBusMessageView>? loaded = null, MoveContext? context = null) =>
        new(source, subQueue, chosen, loaded ?? chosen, context ?? Context(source, subQueue), "Local emulator");

    private static MoveTarget Target(MoveMessagesViewModel dialog, string name) => dialog.Matches.Single(t => t.Name == name);

    [Fact]
    public void An_error_queue_suggests_its_endpoint_and_defaults_to_move_without_fault_headers()
    {
        var dialog = Dialog(ErrorQueue, SubQueue.None, [FakeMessageService.Message(1)]);

        Assert.Equal("order-service", dialog.Target?.Name);
        Assert.Equal("its endpoint", dialog.Target?.Suggestion);
        Assert.Equal("order-service", dialog.Matches[0].Name);
        Assert.True(dialog.IsMove);
        Assert.True(dialog.DropFaultHeaders);
        Assert.True(dialog.CanConfirm);
        Assert.Equal("Move 1", dialog.ConfirmLabel);
        Assert.Contains("Moves 1 message from order-service_error to queue order-service on Local emulator", dialog.Summary, StringComparison.Ordinal);
        Assert.True(dialog.BuildOptions().DropMassTransitFaultHeaders);
    }

    [Fact]
    public void Targets_are_queues_and_topics_only_and_search_narrows_them()
    {
        var dialog = Dialog(Payments, SubQueue.None, [FakeMessageService.Message(1)]);

        Assert.DoesNotContain(dialog.Matches, t => t.Path.Kind == EntityKind.Subscription);
        Assert.Contains(dialog.Matches, t => t.Name == "orders" && t.Path.Kind == EntityKind.Topic);
        Assert.False(dialog.IsMove); // An ordinary queue defaults to copy.
        Assert.Null(dialog.Target);
        Assert.False(dialog.CanConfirm);

        dialog.Search = "ware -us";
        Assert.Equal(["warehouse-us"], dialog.Matches.Select(t => t.Name));
    }

    [Fact]
    public void A_subscriptions_dead_letters_suggest_its_topic_and_the_endpoint_it_delivers_to()
    {
        var source = EntityPath.SubscriptionPath("Sample.Contracts/OrderSubmitted", "order-service");
        var context = Context(source, SubQueue.DeadLetter);

        var suggested = context.Targets.Where(t => t.Suggestion is not null).ToDictionary(t => t.Name, t => t.Suggestion);
        Assert.Equal("its topic", suggested["Sample.Contracts/OrderSubmitted"]);
        Assert.Equal("the endpoint it delivers to", suggested["order-service"]);
    }

    [Fact]
    public void New_ids_are_the_default_only_when_going_back_to_a_source_with_duplicate_detection()
    {
        var graph = Graph(
            EntityDescriptor.From(EntityPath.Queue("dedup"), new QueueSettings { RequiresDuplicateDetection = true }),
            EntityDescriptor.From(EntityPath.Queue("dedup-target"), new QueueSettings { RequiresDuplicateDetection = true }));
        var source = EntityPath.Queue("dedup");
        var dialog = Dialog(source, SubQueue.DeadLetter, [FakeMessageService.Message(1)], context: Context(source, SubQueue.DeadLetter, graph));

        Assert.Equal("dedup", dialog.Target?.Name);
        Assert.True(dialog.NewMessageIds);

        dialog.Target = Target(dialog, "dedup-target");
        Assert.False(dialog.NewMessageIds);
        Assert.Contains(dialog.Notes, n => n.Contains("running this again won't deliver twice", StringComparison.Ordinal));

        // Once the box is changed by hand, picking another target leaves it alone.
        dialog.NewMessageIds = true;
        dialog.Target = Target(dialog, "payments");
        Assert.True(dialog.NewMessageIds);
        Assert.True(dialog.BuildOptions().Edit!.NewMessageId);
    }

    [Fact]
    public void A_session_target_needs_a_session_id_on_every_message()
    {
        var graph = Graph(EntityDescriptor.From(EntityPath.Queue("sessions"), new QueueSettings { RequiresSession = true }));
        var withSession = FakeMessageService.Message(1) with { SessionId = "s1" };
        var dialog = Dialog(ErrorQueue, SubQueue.None, [withSession, FakeMessageService.Message(2)], context: Context(ErrorQueue, SubQueue.None, graph));

        dialog.Target = Target(dialog, "sessions");

        Assert.False(dialog.CanConfirm);
        Assert.Contains(dialog.Problems, p => p.Contains("1 of these message has no session ID", StringComparison.Ordinal));
    }

    [Fact]
    public void Moving_within_the_same_active_queue_or_to_a_disabled_one_is_refused()
    {
        var graph = Graph(EntityDescriptor.From(EntityPath.Queue("closed"), new QueueSettings { Status = "SendDisabled" }));
        var dialog = Dialog(Payments, SubQueue.None, [FakeMessageService.Message(1)], context: Context(Payments, SubQueue.None, graph));
        dialog.IsMove = true;

        dialog.Target = Target(dialog, "payments");
        Assert.Contains("These messages are already in payments.", dialog.Problems);

        dialog.IsCopy = true;
        Assert.True(dialog.CanConfirm);

        dialog.Target = Target(dialog, "closed");
        Assert.Contains("closed is SendDisabled and won't accept messages.", dialog.Problems);
    }

    [Fact]
    public void Passed_over_messages_that_would_be_dead_lettered_block_an_active_move()
    {
        var context = Context(ErrorQueue, SubQueue.None) with { SourceMaxDeliveryCount = 3 };
        var tired = FakeMessageService.Message(1) with { DeliveryCount = 2 };
        var fresh = FakeMessageService.Message(2) with { DeliveryCount = 0 };
        var chosen = FakeMessageService.Message(3);
        var dialog = Dialog(ErrorQueue, SubQueue.None, [chosen], [tired, fresh, chosen], context);

        Assert.False(dialog.CanConfirm);
        Assert.Contains(dialog.Problems, p => p.Contains("1 other message ahead of these would reach", StringComparison.Ordinal));
        Assert.Contains(dialog.Notes, n => n.Contains("2 other messages ahead of these will get one more delivery", StringComparison.Ordinal));

        // A copy doesn't lock anything, so it's fine.
        dialog.IsCopy = true;
        Assert.True(dialog.CanConfirm);
    }

    [Fact]
    public void Scheduled_messages_are_left_out_of_a_move_but_copied()
    {
        var waiting = FakeMessageService.ScheduledMessage(1, DateTimeOffset.UtcNow.AddHours(1));
        var dialog = Dialog(ErrorQueue, SubQueue.None, [waiting, FakeMessageService.Message(2)]);

        Assert.Equal([2L], dialog.ToSend.Select(m => m.SequenceNumber));
        Assert.Equal("Move 1", dialog.ConfirmLabel);
        Assert.Contains(dialog.Notes, n => n.StartsWith("1 scheduled message can't be moved", StringComparison.Ordinal));

        dialog.IsCopy = true;
        Assert.Equal(2, dialog.ToSend.Count);
    }

    [Fact]
    public void Deferred_messages_move_without_passing_over_others()
    {
        var active = FakeMessageService.Message(1);
        var deferred = FakeMessageService.Message(2) with { State = MessageState.Deferred };
        var dialog = Dialog(ErrorQueue, SubQueue.None, [deferred], loaded: [active, deferred]);

        Assert.Equal([2L], dialog.ToSend.Select(m => m.SequenceNumber));
        Assert.Contains(dialog.Notes, n => n.StartsWith("1 of these is deferred.", StringComparison.Ordinal));
        Assert.DoesNotContain(dialog.Notes, n => n.Contains("one more delivery", StringComparison.Ordinal));
    }

    [Fact]
    public void Moving_out_of_a_session_queue_is_copy_only()
    {
        var graph = Graph(EntityDescriptor.From(EntityPath.Queue("in-sessions"), new QueueSettings { RequiresSession = true }));
        var source = EntityPath.Queue("in-sessions");
        var dialog = Dialog(source, SubQueue.None, [FakeMessageService.Message(1) with { SessionId = "a" }], context: Context(source, SubQueue.None, graph));
        dialog.IsMove = true;
        dialog.Target = Target(dialog, "payments");

        Assert.Contains(dialog.Problems, p => p.Contains("isn't supported yet. Copy works.", StringComparison.Ordinal));

        // Its dead letters need no session receiver.
        var dead = Dialog(source, SubQueue.DeadLetter, [FakeMessageService.Message(1)], context: Context(source, SubQueue.DeadLetter, graph));
        dead.Target = Target(dead, "payments");
        Assert.True(dead.CanConfirm);
    }

    private MessagesViewModel Messages(EntityPath path, SubQueue subQueue, ConnectionProfile? profile = null) =>
        new(path, subQueue, _service, profile ?? new EmulatorProfile { Name = "Local emulator" }, _dialogs,
            moveContext: () => Context(path, subQueue));

    [Fact]
    public async Task Moving_from_an_error_queue_sends_to_the_endpoint_and_removes_the_originals()
    {
        _service.Queue(ErrorQueue).AddRange([FakeMessageService.Message(1), FakeMessageService.Message(2), FakeMessageService.Message(3)]);
        var vm = Messages(ErrorQueue, SubQueue.None);
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;
        vm.Messages[2].IsChecked = true;
        Assert.Equal("Move or copy 2…", vm.MoveLabel);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);

        await vm.MoveOrCopyCommand.ExecuteAsync(null);

        var move = Assert.Single(_service.Moves);
        Assert.Equal(ErrorQueue, move.Source);
        Assert.Equal(SubQueue.None, move.SubQueue);
        Assert.Equal([1L, 3L], move.Sequences);
        Assert.Equal(Endpoint, move.Target);
        Assert.True(move.Options.DropMassTransitFaultHeaders);
        Assert.Equal("Moved to order-service: 2 messages.", vm.Status);
        Assert.Equal([2L], vm.Messages.Select(m => m.SequenceNumber));
    }

    [Fact]
    public async Task Copying_keeps_the_originals_and_cancelling_does_nothing()
    {
        _service.Queue(Payments).Add(FakeMessageService.Message(1));
        var vm = Messages(Payments, SubQueue.None);
        await vm.PeekCommand.ExecuteAsync(null);

        _dialogs.OnMoveMessages = _ => { };
        await vm.MoveOrCopyCommand.ExecuteAsync(null);
        Assert.Empty(_service.Copies);

        _dialogs.OnMoveMessages = d =>
        {
            d.Target = d.Matches.Single(t => t.Name == "orders");
            d.SaveCommand.Execute(null);
        };
        await vm.MoveOrCopyCommand.ExecuteAsync(null);

        var copy = Assert.Single(_service.Copies);
        Assert.Equal(EntityPath.TopicPath("orders"), copy.Target);
        Assert.Single(_service.Queue(Payments));
        Assert.Equal("Copied to orders: 1 message.", vm.Status);
    }

    [Fact]
    public async Task Messages_left_behind_stay_checked_with_a_note()
    {
        _service.Queue(ErrorQueue).Add(FakeMessageService.Message(1));
        _service.TransferError = "Unauthorized";
        var vm = Messages(ErrorQueue, SubQueue.None);
        await vm.PeekCommand.ExecuteAsync(null);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);

        await vm.MoveOrCopyCommand.ExecuteAsync(null);

        Assert.True(vm.StatusIsError);
        var row = Assert.Single(vm.Messages);
        Assert.True(row.IsChecked);
        Assert.Equal("Not sent: Unauthorized", row.TransferNote);
    }

    [Fact]
    public async Task A_large_move_on_azure_needs_the_source_name_typed()
    {
        _service.Queue(ErrorQueue).AddRange(Enumerable.Range(1, 120).Select(i => FakeMessageService.Message(i)));
        var vm = Messages(ErrorQueue, SubQueue.None, new AzureProfile { Name = "Prod" });
        vm.BatchSize = 200;
        await vm.PeekCommand.ExecuteAsync(null);
        vm.CheckAllCommand.Execute(null);
        Assert.Equal(120, vm.CheckedCount);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);
        _dialogs.ConfirmResult = false;

        await vm.MoveOrCopyCommand.ExecuteAsync(null);

        Assert.Equal("order-service_error", Assert.Single(_dialogs.TypedConfirmations));
        Assert.Empty(_service.Moves);
    }

    [Fact]
    public void Move_and_copy_need_the_namespace_and_a_writable_profile()
    {
        var without = new MessagesViewModel(Payments, SubQueue.None, _service, new EmulatorProfile { Name = "Local emulator" }, _dialogs);
        Assert.False(without.CanMoveAnywhere);

        var readOnly = Messages(Payments, SubQueue.None, new AzureProfile { Name = "prod", ReadOnly = true });
        readOnly.SelectedMessage = new MessageRowViewModel(FakeMessageService.Message(1));
        Assert.False(readOnly.MoveOrCopyCommand.CanExecute(null));
    }

    [Fact]
    public async Task Move_all_reads_past_the_loaded_page_and_moves_everything()
    {
        _service.Queue(ErrorQueue).AddRange(Enumerable.Range(1, 80).Select(i => FakeMessageService.Message(i)));
        var vm = Messages(ErrorQueue, SubQueue.None);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal(50, vm.Messages.Count);
        Assert.True(vm.ShowsMoveAll);
        _dialogs.OnMoveMessages = d =>
        {
            Assert.Equal(80, d.Count);
            Assert.Empty(d.Problems);
            d.SaveCommand.Execute(null);
        };

        await vm.MoveAllCommand.ExecuteAsync(null);

        Assert.Equal(80, Assert.Single(_service.Moves).Sequences.Count);
        Assert.Equal("Moved to order-service: 80 messages.", vm.Status);
        Assert.Empty(vm.Messages);
    }

    [Fact]
    public void Move_all_is_offered_on_dead_letters_and_side_queues_only()
    {
        Assert.True(Messages(Payments, SubQueue.DeadLetter).ShowsMoveAll);
        Assert.True(Messages(EntityPath.Queue("order-service_skipped"), SubQueue.None).ShowsMoveAll);
        Assert.False(Messages(Payments, SubQueue.None).ShowsMoveAll);
    }
}
