using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>Search, export, resubmit (edited, bulk, all), delete, resend and purge on the message tabs.</summary>
public sealed class DeadLetterToolsTests : IDisposable
{
    private static readonly EntityPath Orders = EntityPath.Queue("orders");
    private static readonly EntityPath Billing = EntityPath.SubscriptionPath("order-events", "billing");
    private readonly FakeMessageService _service = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private MessagesViewModel Create(
        SubQueue subQueue = SubQueue.None,
        EntityPath? path = null,
        ConnectionProfile? profile = null,
        Func<EntityPath, bool>? duplicateDetection = null,
        Action<ServiceBusMessageView>? editAndSend = null,
        Func<EntityRuntimeCounts?>? counts = null) =>
        new(path ?? Orders, subQueue, _service, profile ?? _profile, _dialogs, editAndSend: editAndSend, duplicateDetection: duplicateDetection, counts: counts);

    private static ServiceBusMessageView Msg(long seq, string? subject = null, string body = "{}", string? reason = null, params (string, object?)[] props) =>
        FakeMessageService.Message(seq, subject, body, reason) with { ApplicationProperties = props.ToDictionary(p => p.Item1, p => p.Item2) };

    [Fact]
    public async Task Filter_shows_matching_rows_and_unchecks_hidden_ones()
    {
        _service.Queue(Orders).AddRange([Msg(1, "OrderPlaced", props: ("region", "EU")), Msg(2, "OrderPlaced", props: ("region", "US")), Msg(3, "Shipped")]);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[1].IsChecked = true;

        vm.FilterText = "subject=OrderPlaced region:EU";

        Assert.Equal([1L], vm.Messages.Select(m => m.SequenceNumber));
        Assert.True(vm.IsFiltered);
        Assert.Equal("1 of 3 loaded messages matches.", vm.MatchText);
        Assert.Equal(0, vm.CheckedCount);
        Assert.Equal(1, vm.SelectedMessage?.SequenceNumber);

        vm.FilterText = "nothing-like-this";
        Assert.True(vm.NoMatches);
        Assert.False(vm.IsEmpty);

        vm.ClearFilterCommand.Execute(null);
        Assert.Equal(3, vm.Messages.Count);
        Assert.False(vm.IsFiltered);
    }

    [Fact]
    public async Task Masstransit_type_picker_lists_types_found()
    {
        var envelope = """{"messageType":["urn:message:Sample.Contracts:OrderSubmitted"],"message":{}}""";
        _service.Queue(Orders).AddRange([Msg(1, body: envelope), Msg(2)]);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);

        Assert.True(vm.HasTypeFilters);
        Assert.Equal([MessagesViewModel.AnyType, "OrderSubmitted"], vm.TypeFilters);
        vm.SelectedTypeFilter = "OrderSubmitted";
        Assert.Equal([1L], vm.Messages.Select(m => m.SequenceNumber));
    }

    [Fact]
    public async Task Search_all_reads_past_the_first_page()
    {
        _service.Queue(Orders).AddRange(Enumerable.Range(1, 120).Select(i => Msg(i, i == 110 ? "Needle" : "Hay")));
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.FilterText = "needle";
        Assert.Empty(vm.Messages);
        Assert.Contains("Search all", vm.MatchText, StringComparison.Ordinal);

        await vm.SearchAllCommand.ExecuteAsync(null);

        Assert.Equal(120, vm.LoadedCount);
        Assert.Equal([110L], vm.Messages.Select(m => m.SequenceNumber));
        Assert.Equal("Read all 120 messages. 1 matches.", vm.Status);
        Assert.False(vm.HasMore);
    }

    [Fact]
    public async Task Export_writes_checked_rows_or_what_the_filter_shows()
    {
        _service.Queue(Orders).AddRange([Msg(1, "A"), Msg(2, "B"), Msg(3, "A")]);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        _dialogs.SaveFile = _dir.File("out.json");
        Directory.CreateDirectory(_dir.Path);

        vm.FilterText = "subject=A";
        Assert.Equal("Export 2…", vm.ExportLabel);
        await vm.ExportCommand.ExecuteAsync(null);
        var text = await File.ReadAllTextAsync(_dialogs.SaveFile, TestContext.Current.CancellationToken);
        Assert.Contains("\"count\": 2", text, StringComparison.Ordinal);
        Assert.Contains("\"filter\": \"subject=A\"", text, StringComparison.Ordinal);
        Assert.Equal("Exported 2 messages to out.json.", vm.Status);

        vm.ClearFilterCommand.Execute(null);
        vm.Messages[1].IsChecked = true;
        await vm.ExportCommand.ExecuteAsync(null);
        text = await File.ReadAllTextAsync(_dialogs.SaveFile, TestContext.Current.CancellationToken);
        Assert.Contains("\"count\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"sequenceNumber\": 2", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancelled_export_writes_nothing()
    {
        _service.Queue(Orders).Add(Msg(1));
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        _dialogs.SaveFile = null;
        await vm.ExportCommand.ExecuteAsync(null);
        Assert.Null(vm.Status);
    }

    [Fact]
    public async Task Edit_and_resubmit_one_message_sends_the_edited_copy()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).AddRange([Msg(5, "Bad", """{"qty":-1}""", "Validation", ("qty-check", "failed")), Msg(6)]);
        var vm = Create(SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        MessageEditorViewModel? shown = null;
        _dialogs.OnEditMessage = editor =>
        {
            shown = editor;
            editor.Body = """{"qty":1}""";
            editor.Properties.Clear();
        };

        await vm.EditAndResubmitCommand.ExecuteAsync(null);

        Assert.True(shown!.IsSingle);
        Assert.Contains("orders on Local emulator", shown.Description, StringComparison.Ordinal);
        var (path, message) = Assert.Single(_service.Sent);
        Assert.Equal(Orders, path);
        Assert.Equal("""{"qty":1}""", Encoding.UTF8.GetString(message.Body.Span));
        Assert.Empty(message.ApplicationProperties);
        Assert.Equal([6L], vm.Messages.Select(m => m.SequenceNumber));
        Assert.Equal("Resubmitted 1 message.", vm.Status);
    }

    [Fact]
    public async Task Edit_and_resubmit_several_uses_the_bulk_editor()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).AddRange([Msg(1, "A"), Msg(2, "B"), Msg(3, "C")]);
        var vm = Create(SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;
        vm.Messages[2].IsChecked = true;
        Assert.Equal("Edit and resubmit 2…", vm.EditResubmitLabel);
        _dialogs.OnEditMessage = editor =>
        {
            Assert.True(editor.IsBulk);
            editor.Properties[0].Name = "retried";
            editor.Properties[0].Value = "true";
        };

        await vm.EditAndResubmitCommand.ExecuteAsync(null);

        var call = Assert.Single(_service.Moves);
        Assert.Equal([1L, 3L], call.Sequences);
        Assert.Equal(true, call.Options.Edit!.SetProperties["retried"]);
        Assert.All(_service.Sent, s => Assert.Equal(true, s.Message.ApplicationProperties["retried"]));
    }

    [Fact]
    public async Task Cancelling_the_editor_resubmits_nothing()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).Add(Msg(1));
        var vm = Create(SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.EditAndResubmitCommand.ExecuteAsync(null);
        Assert.Empty(_service.Moves);
        Assert.Single(vm.Messages);
    }

    [Fact]
    public async Task Resubmit_all_moves_every_dead_letter_not_just_the_page()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).AddRange(Enumerable.Range(1, 130).Select(i => Msg(i)));
        var vm = Create(SubQueue.DeadLetter, counts: () => new EntityRuntimeCounts(0, 130, 0, 0, DateTimeOffset.UtcNow));
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal(MessagesViewModel.PageSize, vm.Messages.Count);

        await vm.ResubmitAllCommand.ExecuteAsync(null);

        Assert.Contains("all 130 messages", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Equal(130, Assert.Single(_service.Moves).Sequences.Count);
        Assert.Empty(_service.Queue(Orders, SubQueue.DeadLetter));
        Assert.Equal("Resubmitted 130 messages.", vm.Status);
        Assert.True(vm.IsEmpty);
    }

    [Fact]
    public async Task Resubmit_all_on_azure_needs_the_name_typed()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).Add(Msg(1));
        string? typed = null;
        var dialogs = new TypedDialogs(t => typed = t);
        var vm = new MessagesViewModel(Orders, SubQueue.DeadLetter, _service, new AzureProfile { Name = "prod" }, dialogs);
        await vm.PeekCommand.ExecuteAsync(null);
        await vm.ResubmitAllCommand.ExecuteAsync(null);
        Assert.Equal("orders", typed);
    }

    [Fact]
    public async Task Duplicate_detection_on_the_target_gives_copies_new_ids()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).Add(Msg(1));
        var vm = Create(SubQueue.DeadLetter, duplicateDetection: p => p == Orders);
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;

        await vm.ResubmitCommand.ExecuteAsync(null);

        Assert.Contains("duplicate detection on", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.True(_service.Moves[0].Options.Edit!.NewMessageId);
        Assert.NotEqual("m1", _service.Sent[0].Message.MessageId);
    }

    [Fact]
    public async Task Delete_checked_removes_only_those_dead_letters()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).AddRange([Msg(1), Msg(2), Msg(3)]);
        var vm = Create(SubQueue.DeadLetter);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.False(vm.DeleteCheckedCommand.CanExecute(null));
        vm.Messages[0].IsChecked = true;
        vm.Messages[1].IsChecked = true;
        Assert.Equal("Delete 2…", vm.DeleteLabel);

        await vm.DeleteCheckedCommand.ExecuteAsync(null);

        Assert.Contains("Deletes 2 messages from the dead-letter queue of orders on Local emulator", _dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Equal([3L], _service.Queue(Orders, SubQueue.DeadLetter).Select(m => m.SequenceNumber));
        Assert.Equal([3L], vm.Messages.Select(m => m.SequenceNumber));
        Assert.Equal("Deleted 2 messages.", vm.Status);
    }

    [Fact]
    public async Task Delete_is_only_offered_on_the_dead_letter_tab()
    {
        _service.Queue(Orders).Add(Msg(1));
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;
        Assert.False(vm.DeleteCheckedCommand.CanExecute(null));
        Assert.False(vm.ResubmitAllCommand.CanExecute(null));
    }

    [Fact]
    public async Task Resend_from_a_subscription_goes_to_its_topic_and_keeps_the_original()
    {
        _service.Queue(Billing).Add(Msg(4, "OrderPlaced", props: ("region", "EU")));
        var vm = Create(path: Billing);
        await vm.PeekCommand.ExecuteAsync(null);

        await vm.ResendCommand.ExecuteAsync(null);

        Assert.Contains("topic order-events", _dialogs.Confirmations[0], StringComparison.Ordinal);
        var (path, message) = Assert.Single(_service.Sent);
        Assert.Equal(EntityPath.TopicPath("order-events"), path);
        Assert.Equal("OrderPlaced", message.Subject);
        Assert.Equal("m4", message.MessageId);
        Assert.Equal("EU", message.ApplicationProperties["region"]);
        Assert.Single(_service.Queue(Billing));
    }

    [Fact]
    public async Task Resend_sends_every_checked_message()
    {
        _service.Queue(Orders).AddRange([Msg(1), Msg(2), Msg(3)]);
        var vm = Create();
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;
        vm.Messages[2].IsChecked = true;
        Assert.Equal("Resend 2…", vm.ResendLabel);
        await vm.ResendCommand.ExecuteAsync(null);
        Assert.Equal(["m1", "m3"], _service.Sent.Select(s => s.Message.MessageId));
    }

    [Fact]
    public async Task Read_only_profiles_cannot_resend_resubmit_or_delete()
    {
        _service.Queue(Orders, SubQueue.DeadLetter).Add(Msg(1));
        var vm = Create(SubQueue.DeadLetter, profile: new AzureProfile { Name = "prod", ReadOnly = true });
        await vm.PeekCommand.ExecuteAsync(null);
        vm.Messages[0].IsChecked = true;
        Assert.False(vm.ResendCommand.CanExecute(null));
        Assert.False(vm.ResubmitAllCommand.CanExecute(null));
        Assert.False(vm.EditAndResubmitCommand.CanExecute(null));
        Assert.False(vm.DeleteCheckedCommand.CanExecute(null));
        Assert.True(vm.ExportCommand.CanExecute(null));
        Assert.True(vm.SearchAllCommand.CanExecute(null));
    }

    [Fact]
    public async Task Purge_confirmation_says_how_many_messages()
    {
        _service.Queue(Orders).Add(Msg(1));
        var vm = Create(counts: () => new EntityRuntimeCounts(1234, 0, 0, 0, DateTimeOffset.UtcNow));
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Contains("about 1,234", _dialogs.Confirmations[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Edit_and_send_loads_plain_messages_into_routing_and_send()
    {
        _service.Queue(Orders).Add(Msg(1, "OrderPlaced"));
        ServiceBusMessageView? loaded = null;
        var vm = Create(editAndSend: m => loaded = m);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.True(vm.CanEditAndSendAny);

        vm.EditAndSendCommand.Execute(null);

        Assert.Equal(1, loaded?.SequenceNumber);
    }

    [Fact]
    public void Edit_and_send_opens_the_routing_tab_with_the_message()
    {
        var graph = new RoutingGraph(SampleTopology.Build());
        var row = new EntityRowViewModel(new CachedEntity(graph.Find(EntityPath.Queue("payments"))!, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null));
        var routing = new RoutingViewModel(row.Path, graph);
        var detail = new EntityDetailViewModel(row, null, _profile, routing, _service, _dialogs);
        detail.SelectedTab = detail.Tabs.Single(t => t.Tab == EntityTab.DeadLetter);
        var message = Msg(8, "PaymentFailed", """{"amount":10}""", "x", ("attempt", 3L), ("DeadLetterReason", "x"));
        detail.DeadLetters!.Messages.Add(new MessageRowViewModel(message));
        detail.DeadLetters.SelectedMessage = detail.DeadLetters.Messages[0];

        detail.DeadLetters.EditAndSendCommand.Execute(null);

        Assert.True(detail.IsRoutingTab);
        Assert.False(routing.IsMassTransitMode);
        Assert.Equal("PaymentFailed", routing.Subject);
        Assert.Contains("\"amount\": 10", routing.Body, StringComparison.Ordinal);
        var prop = Assert.Single(routing.Properties);
        Assert.Equal(("attempt", "3"), (prop.Name, prop.Value));
    }

    [Fact]
    public void Duplicate_detection_is_read_from_the_target_settings()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.Queue("dedupe"), new QueueSettings { RequiresDuplicateDetection = true }),
            EntityDescriptor.From(EntityPath.Queue("plain"), new QueueSettings()),
            EntityDescriptor.From(EntityPath.TopicPath("t"), new TopicSettings { RequiresDuplicateDetection = true }),
        ]);
        Assert.True(EntityDetailViewModel.HasDuplicateDetection(graph, EntityPath.Queue("dedupe")));
        Assert.False(EntityDetailViewModel.HasDuplicateDetection(graph, EntityPath.Queue("plain")));
        Assert.True(EntityDetailViewModel.HasDuplicateDetection(graph, EntityPath.TopicPath("t")));
        Assert.False(EntityDetailViewModel.HasDuplicateDetection(graph, EntityPath.Queue("missing")));
    }

    private sealed class TypedDialogs(Action<string?> onTyped) : Core.Services.IDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmLabel, string? typedConfirmation = null)
        {
            onTyped(typedConfirmation);
            return Task.FromResult(false);
        }

        public Task ShowErrorAsync(string title, string message) => Task.CompletedTask;

        public Task EditProfileAsync(ProfileEditorViewModel editor) => Task.CompletedTask;

        public Task EditEntityAsync(EntityEditorViewModel editor) => Task.CompletedTask;

        public Task<string?> PickFileAsync(string title, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<string?> PickSaveFileAsync(string title, string suggestedName, string filterName, string pattern) => Task.FromResult<string?>(null);

        public Task<string?> PromptAsync(string title, string message, string confirmLabel, string initialText) => Task.FromResult<string?>(null);

        public Task EditMessageAsync(MessageEditorViewModel editor) => Task.CompletedTask;

        public Task MoveMessagesAsync(MoveMessagesViewModel dialog) => Task.CompletedTask;
    }
}
