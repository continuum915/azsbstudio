using System.Text;
using System.Text.Json.Nodes;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;
using ServiceBusModelFactory = Azure.Messaging.ServiceBus.ServiceBusModelFactory;

namespace AZBStudio.Tests;

/// <summary>Importing messages from a file: what an export and a capture keep, reading them back, the dialog and the run.</summary>
public sealed class ImportTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly EntityPath Orders = EntityPath.Queue("orders");
    private static readonly DateTimeOffset At = new(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
    private readonly TempDir _dir = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeConnectionService _connections = new(
        E.Queue("orders"), E.Queue("billing"), E.Topic("events"), E.Sub("events", "audit"),
        EntityDescriptor.From(EntityPath.Queue("once"), new QueueSettings { RequiresDuplicateDetection = true }),
        EntityDescriptor.From(EntityPath.Queue("grouped"), new QueueSettings { RequiresSession = true }));

    public ImportTests() => Directory.CreateDirectory(_dir.Path);

    public void Dispose() => _dir.Dispose();

    private static ServiceBusMessageView Message(long seq, string body = "{}", params (string Name, object? Value)[] properties) =>
        FakeMessageService.Message(seq, body: body) with { ApplicationProperties = properties.ToDictionary(p => p.Name, p => p.Value) };

    private async Task<string> WriteAsync(string text, string name = "in.json")
    {
        var file = _dir.File(name);
        await File.WriteAllTextAsync(file, text, Ct);
        return file;
    }

    private async Task<MessageFile> RoundTripAsync(params ServiceBusMessageView[] messages) =>
        await MessageImport.ReadAsync(await WriteAsync(MessageExport.ToJson(Orders, SubQueue.DeadLetter, messages, null, At)), Ct);

    // ---- The file ----

    [Fact]
    public async Task An_exported_message_is_sent_again_as_its_producer_sent_it()
    {
        var properties = new Dictionary<string, object>
        {
            ["text"] = "EU",
            ["digits"] = "007",
            ["int"] = 5,
            ["long"] = 5L,
            ["short"] = (short)5,
            ["byte"] = (byte)5,
            ["uint"] = 5u,
            ["ulong"] = ulong.MaxValue,
            ["double"] = 5.0,
            ["float"] = 0.1f,
            ["nan"] = double.NaN,
            ["decimal"] = 12.50m,
            ["bool"] = true,
            ["char"] = 'x',
            ["guid"] = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff"),
            ["date"] = new DateTime(2026, 12, 20, 1, 2, 3, DateTimeKind.Utc),
            ["offset"] = At,
            ["span"] = TimeSpan.FromMinutes(90),
            ["uri"] = new Uri("sb://ns/a%20b"),
        };
        var received = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: new BinaryData("""{ "total": 1.50, "name": "Ærø <b>" }"""),
            messageId: "m1", sessionId: "s1", replyToSessionId: "rs", correlationId: "c1", subject: "OrderPlaced", to: "there", contentType: "application/json",
            replyTo: "answers", timeToLive: TimeSpan.FromDays(3), properties: properties, sequenceNumber: 42, deliveryCount: 10, enqueuedTime: At);

        var file = await RoundTripAsync(ServiceBusMessageService.ToView(received));
        var sent = ServiceBusMessageService.ToSdkMessage(MessageEdit.ToOutgoing(Assert.Single(file.Messages)));

        Assert.Equal(received.Body.ToArray(), sent.Body.ToArray());
        Assert.Equal(("m1", "s1", "rs", "c1"), (sent.MessageId, sent.SessionId, sent.ReplyToSessionId, sent.CorrelationId));
        Assert.Equal(("OrderPlaced", "there", "application/json", "answers"), (sent.Subject, sent.To, sent.ContentType, sent.ReplyTo));
        Assert.Equal(TimeSpan.FromDays(3), sent.TimeToLive);
        Assert.Equal(properties.Count, sent.ApplicationProperties.Count);
        foreach (var (name, value) in properties)
        {
            Assert.IsType(value.GetType(), sent.ApplicationProperties[name]);
            Assert.Equal(value, sent.ApplicationProperties[name]);
        }

        Assert.Equal(Orders, file.Source);
        Assert.Equal(SubQueue.DeadLetter, file.SubQueue);
        Assert.Equal(At, file.SavedAt);
        Assert.False(file.IsOlderFormat);
        Assert.Empty(file.Problems);
    }

    [Theory]
    [InlineData("")]
    [InlineData("plain text")]
    [InlineData("\"quoted\"")]
    [InlineData("{not json")]
    [InlineData("{\"a\":1}")]
    [InlineData("{\n  \"a\": 1.0,\r\n  \"a\": 1e5\n}\n")]
    [InlineData("[1, 2]")]
    [InlineData("{\"a\":\"\\u003cb\\u003e \\ud800\"}")]
    [InlineData("\ufeff{\"a\":1}")]
    public async Task Bodies_come_back_byte_for_byte(string body)
    {
        var file = await RoundTripAsync(Message(1, body));
        Assert.Equal(Encoding.UTF8.GetBytes(body), Assert.Single(file.Messages).Body.ToArray());
    }

    [Fact]
    public async Task Binary_and_deeply_nested_bodies_come_back()
    {
        byte[] binary = [0xff, 0x00, 0x7b];
        var deep = new string('[', 64) + new string(']', 64);
        var file = await RoundTripAsync(Message(1) with { Body = binary }, Message(2, deep));
        Assert.Equal(binary, file.Messages[0].Body.ToArray());
        Assert.Equal(deep, Encoding.UTF8.GetString(file.Messages[1].Body.Span));
    }

    [Fact]
    public async Task A_body_edited_in_the_file_wins_over_the_exact_bytes_beside_it()
    {
        var json = JsonNode.Parse(MessageExport.ToJson(Orders, SubQueue.None, [Message(1, "{ \"total\": 1 }")], null, At))!;
        Assert.NotNull(json["messages"]![0]!["bodyBase64"]);
        json["messages"]![0]!["body"]!["total"] = 2;

        var file = await MessageImport.ReadAsync(await WriteAsync(json.ToJsonString()), Ct);

        Assert.Equal("{\"total\":2}", Encoding.UTF8.GetString(file.Messages[0].Body.Span));
    }

    [Fact]
    public async Task An_older_or_hand_written_file_reads_with_json_types()
    {
        var file = await MessageImport.ReadAsync(await WriteAsync("""
            {
              // from before files had a version
              "entity": "orders/subscriptions/billing", "subQueue": "deadLetter",
              "messages": [
                { "messageId": "a", "applicationProperties": { "n": 5, "big": 5000000000, "x": 1.5, "t": "5", "none": null }, "body": { "a": 1 }, },
                { "body": "hello" },
              ]
            }
            """), Ct);

        Assert.True(file.IsOlderFormat);
        Assert.Equal(EntityPath.SubscriptionPath("orders", "billing"), file.Source);
        Assert.Equal([1L, 2L], file.Messages.Select(m => m.SequenceNumber));
        var properties = file.Messages[0].ApplicationProperties;
        Assert.Equal(5, properties["n"]);
        Assert.Equal(5000000000L, properties["big"]);
        Assert.Equal(1.5, properties["x"]);
        Assert.Equal("5", properties["t"]);
        Assert.Null(properties["none"]);
        Assert.Equal("hello", Encoding.UTF8.GetString(file.Messages[1].Body.Span));
    }

    [Fact]
    public async Task A_message_that_cannot_be_read_is_reported_and_the_rest_are_kept()
    {
        var file = await MessageImport.ReadAsync(await WriteAsync("""
            { "messages": [
              { "messageId": 5 },
              { "messageId": "ok" },
              { "applicationProperties": { "n": "five" }, "applicationPropertyTypes": { "n": "Int64" } },
              { "bodyBase64": "%%" },
              { "timeToLive": "soon" },
              7
            ] }
            """), Ct);

        Assert.Equal("ok", Assert.Single(file.Messages).MessageId);
        Assert.Equal(2, file.Messages[0].SequenceNumber);
        Assert.Equal(5, file.Problems.Count);
        Assert.Equal("Message 1: messageId should be text in quotes.", file.Problems[0]);
        Assert.Contains("\"five\" isn't a valid Int64", file.Problems[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"count\":1}")]
    [InlineData("")]
    [InlineData("{\"capture\":")]
    public async Task Other_files_are_refused(string text)
    {
        var path = await WriteAsync(text);
        await Assert.ThrowsAsync<InvalidDataException>(() => MessageImport.ReadAsync(path, Ct));
    }

    [Fact]
    public async Task A_capture_file_can_be_imported_even_when_its_last_line_was_cut_short()
    {
        var store = new JsonCaptureStore(_dir.Path);
        var info = new CaptureInfo { Id = Guid.NewGuid(), ProfileId = Guid.NewGuid(), Path = EntityPath.TopicPath("events"), StartedAt = At };
        await using (var writer = await store.CreateAsync(info, Ct))
        {
            await writer.AppendAsync(
                [Message(900, "{ \"a\": 1 }", ("n", 5L)) with { To = "t", ReplyTo = "r", ReplyToSessionId = "rs", TimeToLive = TimeSpan.FromHours(1) }], 0, Ct);
        }

        var path = Directory.EnumerateFiles(_dir.Path, "*.jsonl", SearchOption.AllDirectories).Single();
        await File.AppendAllTextAsync(path, "{\"message\":{\"seq\":901,\"id\":\"m9", Ct);

        var file = await MessageImport.ReadAsync(path, Ct);

        var message = Assert.Single(file.Messages);
        Assert.Equal(1, message.SequenceNumber);
        Assert.Equal(("t", "r", "rs"), (message.To, message.ReplyTo, message.ReplyToSessionId));
        Assert.Equal(TimeSpan.FromHours(1), message.TimeToLive);
        Assert.Equal(5L, message.ApplicationProperties["n"]);
        Assert.Equal("{ \"a\": 1 }", Encoding.UTF8.GetString(message.Body.Span));
        Assert.True(file.IsCapture);
        Assert.False(file.IsOlderFormat);
        Assert.Equal(EntityPath.TopicPath("events"), file.Source);
        Assert.Single(file.Problems);

        // One from before captures had a version.
        var old = await WriteAsync((await File.ReadAllTextAsync(path, Ct)).Replace(",\"version\":2", string.Empty, StringComparison.Ordinal), "old.jsonl");
        Assert.True((await MessageImport.ReadAsync(old, Ct)).IsOlderFormat);
    }

    // ---- The dialog ----

    private static MoveMessagesViewModel Dialog(MessageFile file, string opened)
    {
        var graph = new RoutingGraph([
            .. SampleTopology.Build(), .. SampleTopology.MassTransit(),
            EntityDescriptor.From(EntityPath.Queue("once"), new QueueSettings { RequiresDuplicateDetection = true }),
            EntityDescriptor.From(EntityPath.Queue("grouped"), new QueueSettings { RequiresSession = true }),
        ]);
        var path = EntityPath.Queue(opened);
        return MoveMessagesViewModel.ForImport(file, path, MoveContext.ForImport(graph, new MassTransitTopology(graph), path, file), "Local emulator");
    }

    [Fact]
    public void The_dialog_targets_the_open_entity_and_suggests_where_the_messages_came_from()
    {
        var file = new MessageFile("dlq.json", [Message(1), Message(2)]) { Source = EntityPath.Queue("order-service_error"), SavedAt = At };

        var dialog = Dialog(file, "payments");

        Assert.Equal("Import 2 messages", dialog.Title);
        Assert.Equal("Import 2", dialog.ConfirmLabel);
        Assert.Equal("payments", dialog.Target?.Name);
        Assert.False(dialog.IsMove);
        Assert.False(dialog.ShowsModes);
        Assert.True(dialog.CanConfirm);
        Assert.Equal(["order-service", "order-service_error", "payments"], dialog.Matches.Where(t => t.Suggestion is not null).Select(t => t.Name));
        Assert.True(dialog.BuildOptions().DropMassTransitFaultHeaders);
        Assert.Contains("from dlq.json (exported from order-service_error on ", dialog.Summary, StringComparison.Ordinal);
        Assert.Contains("to queue payments on Local emulator", dialog.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void The_dialog_says_what_the_file_lacks_and_blocks_a_session_queue_without_session_ids()
    {
        var file = new MessageFile("old.json", [Message(1) with { ScheduledEnqueueTime = DateTimeOffset.UtcNow.AddDays(1) }]) { IsOlderFormat = true, Problems = ["Message 2: bad."] };

        var dialog = Dialog(file, "grouped");

        Assert.Contains("no session ID", Assert.Single(dialog.Problems), StringComparison.Ordinal);
        Assert.Contains(dialog.Notes, n => n.Contains("can't be read and will be left out. Message 2: bad.", StringComparison.Ordinal));
        Assert.Contains(dialog.Notes, n => n.Contains("older versions", StringComparison.Ordinal));
        Assert.Contains(dialog.Notes, n => n.Contains("sent now", StringComparison.Ordinal));
        Assert.Equal(1, dialog.Count);
        Assert.Single(dialog.ToSend);
    }

    [Fact]
    public void Duplicate_detection_defaults_to_new_ids_so_a_second_replay_is_not_dropped()
    {
        var file = new MessageFile("a.json", [Message(1)]);
        Assert.True(Dialog(file, "once").NewMessageIds);

        var dialog = Dialog(file, "payments");
        Assert.False(dialog.NewMessageIds);
        dialog.Target = dialog.Matches.Single(t => t.Name == "once");
        Assert.True(dialog.NewMessageIds);
    }

    // ---- The run ----

    private async Task<MainWindowViewModel> ConnectedAsync(ConnectionProfile? profile = null, UpdateViewModel? updates = null)
    {
        var vm = new MainWindowViewModel(
            new FakeProfileStore(profile ?? new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), _connections, _dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), updates: updates);
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        return vm;
    }

    private async Task PickAsync(int count) =>
        _dialogs.PickedFile = await WriteAsync(MessageExport.ToJson(Orders, SubQueue.DeadLetter, Enumerable.Range(1, count).Select(i => Message(i)), null, At));

    [Fact]
    public async Task Import_sends_every_message_to_the_row_given()
    {
        var vm = await ConnectedAsync();
        await PickAsync(3);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);

        await vm.ImportMessagesCommand.ExecuteAsync(vm.Browser.Find(EntityPath.SubscriptionPath("events", "audit")));

        var copy = Assert.Single(_connections.Messages.Copies);
        Assert.Equal(EntityPath.TopicPath("events"), copy.Target);
        Assert.Equal(["m1", "m2", "m3"], copy.Messages.Select(m => m.MessageId));
        Assert.Equal("Imported to events: 3 messages.", vm.ImportStatus);
        Assert.False(vm.ImportFailed);
        Assert.False(vm.HasImportRest);
        Assert.False(vm.IsImporting);

        vm.DismissImportCommand.Execute(null);
        Assert.False(vm.HasImportStatus);
    }

    [Fact]
    public async Task A_running_import_shows_progress_and_holds_off_an_update_restart()
    {
        using var updates = new UpdateViewModel(new UpdateTests.FakeUpdater(), checkAutomatically: false, _ => { });
        var vm = await ConnectedAsync(updates: updates);
        await PickAsync(2);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);
        var gate = new TaskCompletionSource();
        _connections.Messages.CopyGate = gate.Task;
        Assert.False(updates.IsAppBusy!());

        var run = vm.ImportMessagesCommand.ExecuteAsync(vm.Browser.Find(Orders));
        for (var i = 0; i < 500 && !vm.IsImporting; i++)
        {
            await Task.Delay(10, Ct);
        }

        Assert.True(vm.IsImporting);
        Assert.True(updates.IsAppBusy());
        Assert.Equal("Importing to orders… 0 of 2", vm.ImportStatus);
        Assert.False(vm.ImportMessagesCommand.CanExecute(vm.Browser.Find(Orders)));

        gate.SetResult();
        await run;
        Assert.False(updates.IsAppBusy());
        Assert.Equal("Imported to orders: 2 messages.", vm.ImportStatus);
    }

    [Fact]
    public async Task Cancelling_the_picker_or_the_dialog_sends_nothing()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(Orders);
        await vm.ImportMessagesCommand.ExecuteAsync(row);
        await PickAsync(1);
        await vm.ImportMessagesCommand.ExecuteAsync(row);

        Assert.Empty(_connections.Messages.Copies);
        Assert.Null(vm.ImportStatus);
    }

    [Fact]
    public async Task What_a_failed_import_did_not_send_can_be_tried_again()
    {
        var vm = await ConnectedAsync();
        await PickAsync(3);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);
        _connections.Messages.TransferError = "The queue is full";

        await vm.ImportMessagesCommand.ExecuteAsync(vm.Browser.Find(Orders));

        Assert.True(vm.ImportFailed);
        Assert.Contains("The queue is full", vm.ImportStatus, StringComparison.Ordinal);
        Assert.Equal("Import the other 3…", vm.ImportRestLabel);

        _connections.Messages.TransferError = null;
        await vm.ImportRestCommand.ExecuteAsync(null);
        Assert.Equal(3, _connections.Messages.Copies[^1].Messages.Count);
        Assert.False(vm.HasImportRest);
    }

    [Fact]
    public void The_rest_is_what_failed_and_what_was_never_reached()
    {
        var messages = Enumerable.Range(1, 6).Select(i => Message(i)).ToList();
        var result = new TransferResult(2, [new TransferFailure(2, TransferProblem.SendFailed, "too big"), new TransferFailure(4, TransferProblem.SendFailed, "full")], "full");

        var rest = new MessageFile("a.json", messages).Without(messages, result);

        Assert.Equal([2L, 4, 5, 6], rest.Messages.Select(m => m.SequenceNumber));
    }

    [Fact]
    public async Task A_large_import_on_azure_needs_the_target_name_typed_and_read_only_profiles_cannot_import()
    {
        var vm = await ConnectedAsync(new AzureProfile { Name = "prod" });
        await PickAsync(101);
        _dialogs.OnMoveMessages = d => d.SaveCommand.Execute(null);
        _dialogs.ConfirmResult = false;
        await vm.ImportMessagesCommand.ExecuteAsync(vm.Browser.Find(Orders));
        Assert.Equal("orders", Assert.Single(_dialogs.TypedConfirmations));
        Assert.Empty(_connections.Messages.Copies);

        var readOnly = await ConnectedAsync(new AzureProfile { Name = "prod", ReadOnly = true });
        Assert.False(readOnly.ImportMessagesCommand.CanExecute(readOnly.Browser.Find(Orders)));
    }

    [Fact]
    public async Task A_file_that_is_not_an_export_is_explained()
    {
        var vm = await ConnectedAsync();
        _dialogs.PickedFile = await WriteAsync("{}");
        await vm.ImportMessagesCommand.ExecuteAsync(vm.Browser.Find(Orders));
        Assert.Contains("no list of messages", Assert.Single(_dialogs.Errors), StringComparison.Ordinal);
        Assert.Empty(_connections.Messages.Copies);
        Assert.False(vm.HasImportStatus);
    }
}
