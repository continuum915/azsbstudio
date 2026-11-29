using System.Text;
using System.Text.Json;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class MassTransitTests
{
    private const string OrderSubmitted = "urn:message:Sample.Contracts:OrderSubmitted";
    private static readonly EntityPath OrderTopic = EntityPath.TopicPath("Sample.Contracts/OrderSubmitted");
    private readonly RoutingGraph _graph = new([.. SampleTopology.Build(), .. SampleTopology.MassTransit()]);

    internal static ServiceBusMessageView Envelope(long seq, string urn, string payload, string? reason = null, Dictionary<string, object?>? props = null)
    {
        var body = MassTransitEnvelope.Wrap(payload, new EnvelopeOptions
        {
            MessageType = urn,
            Host = "localhost",
            Destination = OrderTopic,
            SentTime = DateTimeOffset.UnixEpoch.AddMinutes(seq),
        });
        return new ServiceBusMessageView(seq, $"m{seq}", null, null, null, MassTransitEnvelope.ContentType, DateTimeOffset.UnixEpoch.AddMinutes(seq), null, 1, reason, null,
            props ?? [], Encoding.UTF8.GetBytes(body));
    }

    // ---- URNs ----

    [Theory]
    [InlineData("urn:message:Sample.Contracts:OrderSubmitted", "Sample.Contracts", "OrderSubmitted", "OrderSubmitted")]
    [InlineData("urn:message:Sample.Contracts:Shipping+ShipmentDispatched", "Sample.Contracts", "Shipping+ShipmentDispatched", "ShipmentDispatched")]
    [InlineData("urn:message:Ns:Envelope[[Other.Ns:Thing]]", "Ns", "Envelope[[Other.Ns:Thing]]", "Envelope")]
    [InlineData("urn:message:Bare", "", "Bare", "Bare")]
    public void Parses_urns(string text, string ns, string type, string shortName)
    {
        Assert.True(MessageUrn.TryParse(text, out var urn));
        Assert.Equal(ns, urn.Namespace);
        Assert.Equal(type, urn.TypeName);
        Assert.Equal(shortName, urn.ShortName);
        Assert.Equal(text, urn.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("OrderSubmitted")]
    [InlineData("urn:message:")]
    [InlineData("urn:message:Ns:Bad Name")]
    public void Rejects_non_urns(string? text) => Assert.False(MessageUrn.TryParse(text, out _));

    [Theory]
    [InlineData("Sample.Contracts/OrderSubmitted", "urn:message:Sample.Contracts:OrderSubmitted")]
    [InlineData("Sample.Contracts/Shipping-ShipmentDispatched", "urn:message:Sample.Contracts:Shipping+ShipmentDispatched")]
    [InlineData("orders", null)]
    [InlineData("sample.contracts/order-submitted", null)]
    [InlineData("sample.contracts/ordersubmitted", "urn:message:sample.contracts:ordersubmitted")]
    [InlineData("a/b/C", null)]
    public void Maps_default_topic_names_to_urns(string topic, string? expected)
    {
        Assert.Equal(expected, MessageUrn.FromTopicName(topic)?.Value);
        if (expected is not null)
        {
            Assert.Equal(topic, MessageUrn.FromTopicName(topic)!.DefaultTopicName);
            Assert.Equal(topic.Any(char.IsUpper), MessageUrn.FromTopicName(topic)!.IsCaseKnown);
        }
    }

    // ---- Envelope ----

    [Fact]
    public void Wraps_the_payload_in_a_masstransit_envelope()
    {
        var id = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var json = MassTransitEnvelope.Wrap("""{ "orderId": "42", "total": 10.5, }""", new EnvelopeOptions
        {
            MessageType = OrderSubmitted,
            Host = "localhost",
            Destination = OrderTopic,
            MessageId = id,
            ConversationId = conversation,
            CorrelationId = "corr-1",
            SentTime = new DateTimeOffset(2026, 11, 29, 17, 0, 0, TimeSpan.Zero),
        });

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(
            ["messageId", "correlationId", "conversationId", "sourceAddress", "destinationAddress", "messageType", "message", "sentTime", "headers", "host"],
            root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(id.ToString(), root.GetProperty("messageId").GetString());
        Assert.Equal(conversation.ToString(), root.GetProperty("conversationId").GetString());
        Assert.Equal("corr-1", root.GetProperty("correlationId").GetString());
        Assert.Equal("sb://localhost/azbstudio", root.GetProperty("sourceAddress").GetString());
        Assert.Equal("sb://localhost/Sample.Contracts/OrderSubmitted", root.GetProperty("destinationAddress").GetString());
        Assert.Equal([OrderSubmitted], root.GetProperty("messageType").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(10.5m, root.GetProperty("message").GetProperty("total").GetDecimal());
        Assert.Equal("2026-11-29T17:00:00.0000000Z", root.GetProperty("sentTime").GetString());
        Assert.Equal(JsonValueKind.Object, root.GetProperty("headers").ValueKind);
        Assert.Equal("AZBStudio", root.GetProperty("host").GetProperty("processName").GetString());
    }

    [Fact]
    public void Outgoing_message_carries_the_envelope_content_type_and_ids()
    {
        var options = new EnvelopeOptions { MessageType = OrderSubmitted, Host = "localhost", Destination = OrderTopic, CorrelationId = "c" };
        var template = new OutgoingMessage(Array.Empty<byte>()) { Subject = "s", ApplicationProperties = new Dictionary<string, object?> { ["region"] = "EU" } };

        var outgoing = MassTransitEnvelope.ToOutgoing("{}", options, template);

        Assert.Equal(MassTransitEnvelope.ContentType, outgoing.ContentType);
        Assert.Equal(options.MessageId.ToString(), outgoing.MessageId);
        Assert.Equal("c", outgoing.CorrelationId);
        Assert.Equal("s", outgoing.Subject);
        Assert.Equal("EU", outgoing.ApplicationProperties["region"]);
        var read = MassTransitEnvelope.TryRead(outgoing.Body, outgoing.ContentType);
        Assert.Equal(OrderSubmitted, read?.MessageType);
    }

    [Fact]
    public void Reads_envelopes_including_older_pascal_case_ones()
    {
        var info = MassTransitEnvelope.TryRead(Encoding.UTF8.GetBytes("""
            {
              "MessageId": "a", "ConversationId": "b", "SourceAddress": "sb://x/y",
              "MessageType": ["urn:message:Sample.Contracts:OrderCancelled", "urn:message:Sample.Contracts:OrderEvent"],
              "Message": { "orderId": "1" },
              "Headers": { "MT-Activity-Id": "00-1" },
              "Host": { "MachineName": "build-agent", "ProcessName": "Orders.Api", "MassTransitVersion": "8.3.0.0" }
            }
            """), "application/json");

        Assert.NotNull(info);
        Assert.Equal("urn:message:Sample.Contracts:OrderCancelled", info.MessageType);
        Assert.Equal("OrderCancelled", info.TypeShortName);
        Assert.Equal(2, info.MessageTypes.Count);
        Assert.Equal("b", info.ConversationId);
        Assert.Contains("\"orderId\": \"1\"", info.Payload, StringComparison.Ordinal);
        Assert.Equal("00-1", Assert.Single(info.Headers).Value);
    }

    [Theory]
    [InlineData("{ \"orderId\": 1 }", "application/json")]
    [InlineData("not json", MassTransitEnvelope.ContentType)]
    [InlineData("[1,2]", "application/json")]
    [InlineData("", MassTransitEnvelope.ContentType)]
    public void Plain_bodies_are_not_envelopes(string body, string contentType) =>
        Assert.Null(MassTransitEnvelope.TryRead(Encoding.UTF8.GetBytes(body), contentType));

    [Theory]
    [InlineData("{ }", null)]
    [InlineData("", "Type the message")]
    [InlineData("[]", "must be a JSON object")]
    [InlineData("{ broken", "Not valid JSON")]
    public void Validates_payloads(string payload, string? error)
    {
        var result = MassTransitEnvelope.ValidatePayload(payload);
        if (error is null)
        {
            Assert.Null(result);
        }
        else
        {
            Assert.Contains(error, result, StringComparison.Ordinal);
        }
    }

    // ---- Topology ----

    [Fact]
    public void Recognises_topics_consumer_subscriptions_and_error_queues()
    {
        var mt = new MassTransitTopology(_graph);

        Assert.True(mt.IsDetected);
        Assert.Equal(OrderSubmitted, mt.TypeOfTopic("Sample.Contracts/OrderSubmitted")?.Value);
        Assert.Null(mt.TypeOfTopic("orders"));
        Assert.Equal("order-service", mt.Consumer(EntityPath.SubscriptionPath("Sample.Contracts/OrderSubmitted", "order-service"))?.Queue);
        Assert.Null(mt.Consumer(EntityPath.SubscriptionPath("orders", "eu-warehouse"))); // forwards to a queue with another name, on a plain topic
        Assert.Equal(["OrderSubmitted", "PaymentCaptured"], mt.TypesConsumedBy("order-service").Select(u => u.ShortName));
        Assert.Equal(EndpointQueueKind.Error, mt.SideQueue("order-service_error")?.Kind);
        Assert.Equal("order-service", mt.SideQueue("order-service_skipped")?.Endpoint);
        Assert.Null(mt.SideQueue("ops-deadletters"));
        Assert.Equal(["OrderSubmitted", "PaymentCaptured"], mt.TypesFor(EntityPath.Queue("order-service_error")).Select(u => u.ShortName));
        Assert.Contains("receive endpoint. Consumes OrderSubmitted, PaymentCaptured", mt.Describe(EntityPath.Queue("order-service")), StringComparison.Ordinal);
        Assert.Null(mt.Describe(EntityPath.Queue("payments")));
    }

    [Fact]
    public void Subscription_named_after_its_queue_counts_as_a_consumer_on_any_topic()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("order-submitted"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("order-submitted", "billing"), new SubscriptionSettings { ForwardTo = "billing", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
            EntityDescriptor.From(EntityPath.Queue("billing"), new QueueSettings()),
        ]);
        var mt = new MassTransitTopology(graph);
        var consumer = mt.Consumer(EntityPath.SubscriptionPath("order-submitted", "billing"));
        Assert.NotNull(consumer);
        Assert.Null(consumer.Urn); // kebab-case topic names can't be mapped back to a type
    }

    [Fact]
    public void Topic_to_topic_forwards_are_polymorphic_publish()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("Sample.Contracts/OrderCancelled"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.TopicPath("Sample.Contracts/OrderEvent"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("Sample.Contracts/OrderCancelled", "to-order-event"), new SubscriptionSettings { ForwardTo = "Sample.Contracts/OrderEvent", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
        ]);
        var mt = new MassTransitTopology(graph);
        var sub = EntityPath.SubscriptionPath("Sample.Contracts/OrderCancelled", "to-order-event");
        Assert.Equal("Sample.Contracts/OrderEvent", mt.TopicForwardOf(sub)?.TargetTopic);
        Assert.Contains("polymorphic publish", mt.Describe(sub), StringComparison.Ordinal);
    }

    [Fact]
    public void Error_queues_with_messages_are_routing_problems()
    {
        var mt = new MassTransitTopology(_graph);
        var problems = mt.Problems(_graph, p => p.Name == "order-service_error" ? new EntityRuntimeCounts(3, 0, 0, 0, DateTimeOffset.UnixEpoch) : null);
        var problem = Assert.Single(problems, p => p.Entity == EntityPath.Queue("order-service_error"));
        Assert.Equal("3 faulted MassTransit messages from order-service", problem.Message);
    }

    [Fact]
    public void Routing_map_tags_masstransit_entities()
    {
        var map = new RoutingMapViewModel(_graph, [.. SampleTopology.Build(), .. SampleTopology.MassTransit()]);
        Assert.True(map.IsMassTransit);
        var topic = map.Topics.Single(t => t.Head.Path == OrderTopic);
        Assert.Equal("MassTransit · OrderSubmitted", topic.Head.Note);
        Assert.All(topic.Lines, l => Assert.Equal("MassTransit consumer", l.Entity.Note));
        Assert.Equal("MassTransit receive endpoint", map.Queues.Single(q => q.Head.Label == "order-service").Head.Note);
    }

    // ---- Catalog ----

    [Fact]
    public void Catalog_ranks_peeked_then_topic_then_contracts_and_prefers_peeked_templates()
    {
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(_graph) };
        catalog.SetContracts(new ContractsScanResult("/x/Sample.Contracts.dll",
        [
            new ContractType(MessageUrn.FromTopicName("Sample.Contracts/OrderSubmitted")!, "Sample.Contracts.OrderSubmitted", "{ \"skeleton\": true }"),
            new ContractType(new MessageUrn("Sample.Contracts", "OrderCancelled"), "Sample.Contracts.OrderCancelled", "{}"),
        ], []));
        Assert.Equal("{ \"skeleton\": true }", catalog.TemplateFor(OrderSubmitted));

        var read = catalog.Record(EntityPath.Queue("order-service_error"), [Envelope(1, OrderSubmitted, """{ "orderId": "peeked" }""", reason: null), FakeMessageService.Message(2)]);

        Assert.Equal(1, read);
        Assert.Contains("peeked", catalog.TemplateFor(OrderSubmitted), StringComparison.Ordinal);
        var suggestions = catalog.Suggestions();
        Assert.Equal([MessageTypeSource.Peeked, MessageTypeSource.TopicName, MessageTypeSource.Contracts], suggestions.Select(s => s.Source));
        Assert.Equal("seen in order-service_error", suggestions[0].SourceText);
        Assert.Equal("from topic Sample.Contracts/PaymentCaptured", suggestions[1].SourceText);

        var preferred = catalog.Suggestions([new MessageUrn("Sample.Contracts", "PaymentCaptured")]);
        Assert.Equal("Sample.Contracts.PaymentCaptured", preferred[0].DisplayName);
    }

    // ---- Send panel ----

    [Fact]
    public void Masstransit_topics_open_in_masstransit_mode_with_their_type()
    {
        var vm = new RoutingViewModel(OrderTopic, _graph, new FakeMessageService(), new EmulatorProfile { Name = "Local" });

        Assert.True(vm.IsMassTransitMode);
        Assert.Equal(OrderSubmitted, vm.MessageType);
        Assert.Equal(MassTransitEnvelope.ContentType, vm.ContentType);
        Assert.Contains("MassTransit message topic for Sample.Contracts.OrderSubmitted", vm.MassTransitNote, StringComparison.Ordinal);
        Assert.All(vm.Cards, c => Assert.Contains("receive endpoint", c.MassTransitNote, StringComparison.Ordinal));
        Assert.Contains("\"messageType\"", vm.EnvelopePreview, StringComparison.Ordinal);
        Assert.Equal("Lands in 2 places", vm.ResultSummary);

        var plain = new RoutingViewModel(EntityPath.TopicPath("orders"), _graph);
        Assert.False(plain.IsMassTransitMode);
        Assert.Null(plain.MassTransitNote);
    }

    [Fact]
    public void Endpoint_queue_lists_what_delivers_to_it()
    {
        var vm = new RoutingViewModel(EntityPath.Queue("order-service"), _graph);
        Assert.Equal(["delivers OrderSubmitted (MassTransit subscription)", "delivers PaymentCaptured (MassTransit subscription)"], vm.Inbound.Select(i => i.Note));
        Assert.Equal(OrderSubmitted, vm.MessageType);
        Assert.Equal(["Sample.Contracts.OrderSubmitted", "Sample.Contracts.PaymentCaptured"], vm.TypeSuggestions.Select(s => s.DisplayName));
    }

    [Fact]
    public async Task Send_wraps_the_payload_and_keeps_routing_properties()
    {
        var messages = new FakeMessageService();
        var vm = new RoutingViewModel(OrderTopic, _graph, messages, new EmulatorProfile { Name = "Local" });
        vm.Body = """{ "orderId": "8d2f", "total": 12 }""";
        vm.CorrelationId = "order-8d2f";
        vm.Properties[0].Name = "region";
        vm.Properties[0].Value = "EU";

        await vm.SendCommand.ExecuteAsync(null);

        var (path, sent) = Assert.Single(messages.Sent);
        Assert.Equal(OrderTopic, path);
        Assert.Equal(MassTransitEnvelope.ContentType, sent.ContentType);
        Assert.Equal("order-8d2f", sent.CorrelationId);
        Assert.Equal("EU", sent.ApplicationProperties["region"]);
        var envelope = MassTransitEnvelope.TryRead(sent.Body, sent.ContentType)!;
        Assert.Equal(sent.MessageId, envelope.MessageId);
        Assert.Equal("order-8d2f", envelope.CorrelationId);
        Assert.Contains("\"orderId\": \"8d2f\"", envelope.Payload, StringComparison.Ordinal);
        Assert.Contains("as MassTransit message", vm.SendStatus, StringComparison.Ordinal);
        Assert.Equal("sent from here to Sample.Contracts/OrderSubmitted", vm.TypeSuggestions[0].SourceText);
    }

    [Fact]
    public void Bad_type_or_payload_blocks_send()
    {
        var vm = new RoutingViewModel(OrderTopic, _graph, new FakeMessageService(), new EmulatorProfile { Name = "Local" });
        Assert.True(vm.SendCommand.CanExecute(null));

        vm.Body = "[1]";
        Assert.True(vm.HasMassTransitError);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.Body = "{}";
        vm.MessageType = "OrderSubmitted";
        Assert.Contains("urn:message:", vm.MassTransitError, StringComparison.Ordinal);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.IsMassTransitMode = false;
        Assert.False(vm.HasMassTransitError);
        Assert.True(vm.SendCommand.CanExecute(null));
        Assert.Equal("application/json", vm.ContentType);
    }

    [Fact]
    public async Task Find_types_peeks_subscriptions_endpoints_dead_letters_and_error_queues()
    {
        var messages = new FakeMessageService();
        messages.Queue(EntityPath.Queue("order-service_error")).Add(Envelope(1, OrderSubmitted, """{ "orderId": "from-error-queue" }"""));
        messages.Queue(EntityPath.Queue("notification-service"), SubQueue.DeadLetter).Add(Envelope(2, "urn:message:Sample.Contracts:CustomerNotified", "{}", reason: "MaxDeliveryCountExceeded"));
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(_graph) };
        var vm = new RoutingViewModel(OrderTopic, _graph, messages, new EmulatorProfile { Name = "Local" }, massTransit: catalog);

        var targets = vm.DiscoveryTargets().ToList();
        Assert.Contains((EntityPath.Queue("order-service"), SubQueue.None), targets);
        Assert.Contains((EntityPath.Queue("order-service_error"), SubQueue.None), targets);
        Assert.Contains((EntityPath.Queue("notification-service"), SubQueue.DeadLetter), targets);
        Assert.DoesNotContain(targets, t => t.Path.Kind == EntityKind.Subscription && t.SubQueue == SubQueue.None); // they forward

        await vm.FindMessageTypesCommand.ExecuteAsync(null);

        Assert.Equal("Read 2 MassTransit messages; 2 new types.", vm.DiscoverStatus);
        Assert.Contains(vm.TypeSuggestions, s => s.SourceText == "seen in dead letters of notification-service");
        Assert.Contains("from-error-queue", vm.Body, StringComparison.Ordinal); // untouched payload takes the peeked template
    }

    [Fact]
    public void Edited_payload_is_kept_and_the_template_is_offered()
    {
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(_graph) };
        catalog.Record(EntityPath.Queue("order-service"), [Envelope(1, "urn:message:Sample.Contracts:PaymentCaptured", """{ "amount": 5 }""")]);
        var vm = new RoutingViewModel(OrderTopic, _graph, massTransit: catalog);
        vm.Body = """{ "mine": true }""";

        vm.SelectedTypeSuggestion = vm.TypeSuggestions.Single(s => s.DisplayName == "Sample.Contracts.PaymentCaptured");

        Assert.Equal("urn:message:Sample.Contracts:PaymentCaptured", vm.MessageType);
        Assert.Contains("mine", vm.Body, StringComparison.Ordinal);
        Assert.True(vm.HasTemplateOffer);
        vm.AcceptTemplateOfferCommand.Execute(null);
        Assert.Contains("amount", vm.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Load_contracts_adds_types_with_skeletons()
    {
        var dialogs = new FakeDialogService { PickedFile = ContractsInspectorTests.ContractsPath };
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(_graph) };
        var vm = new RoutingViewModel(EntityPath.Queue("payments"), _graph, massTransit: catalog, dialogs: dialogs);
        Assert.False(vm.IsMassTransitMode);

        await vm.LoadContractsCommand.ExecuteAsync(null);

        Assert.StartsWith("Found ", vm.DiscoverStatus, StringComparison.Ordinal);
        Assert.Contains(vm.TypeSuggestions, s => s.DisplayName == "Sample.Contracts.OrderCancelled" && s.HasTemplate);
        Assert.Equal("Contracts: AZBStudio.Tests.Contracts.dll", vm.ContractsText);
    }

    [Fact]
    public async Task Lowercased_topic_names_give_a_guessed_type_that_peeks_correct()
    {
        // The emulator lowercases entity names.
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("sample.contracts/ordersubmitted"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("sample.contracts/ordersubmitted", "order-service"), new SubscriptionSettings { ForwardTo = "order-service", Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
            EntityDescriptor.From(EntityPath.Queue("order-service"), new QueueSettings()),
        ]);
        var messages = new FakeMessageService();
        messages.Queue(EntityPath.Queue("order-service")).Add(Envelope(1, OrderSubmitted, """{ "orderId": "peeked" }"""));
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(graph) };
        var vm = new RoutingViewModel(EntityPath.TopicPath("sample.contracts/ordersubmitted"), graph, messages, massTransit: catalog);

        Assert.Equal("urn:message:sample.contracts:ordersubmitted", vm.MessageType);
        Assert.True(vm.HasMessageTypeWarning);
        Assert.True(vm.SendCommand.CanExecute(null)); // a warning, not an error

        await vm.FindMessageTypesCommand.ExecuteAsync(null);

        Assert.Equal(OrderSubmitted, vm.MessageType);
        Assert.False(vm.HasMessageTypeWarning);
        var suggestion = Assert.Single(vm.TypeSuggestions);
        Assert.Equal(OrderSubmitted, suggestion.Urn);
        Assert.Contains("peeked", vm.Body, StringComparison.Ordinal);
    }

    // ---- Peek ----

    [Fact]
    public async Task Peek_shows_the_payload_type_and_fault_and_feeds_the_catalog()
    {
        var messages = new FakeMessageService();
        var queue = EntityPath.Queue("order-service_error");
        messages.Queue(queue).Add(Envelope(1, OrderSubmitted, """{ "orderId": "x1" }""", props: new()
        {
            ["MT-Fault-ExceptionType"] = "System.InvalidOperationException",
            ["MT-Fault-Message"] = "Customer is on hold",
            ["MT-Reason"] = "fault",
        }));
        var catalog = new MessageTypeCatalog();
        (string Type, string Payload)? template = null;
        var vm = new MessagesViewModel(queue, SubQueue.None, messages, null, null, massTransit: catalog, useAsTemplate: (t, p) => template = (t, p));

        await vm.PeekCommand.ExecuteAsync(null);

        var row = Assert.Single(vm.Messages);
        Assert.True(row.IsMassTransit);
        Assert.Equal("OrderSubmitted", row.Title);
        Assert.Equal("""{"orderId":"x1"}""", row.BodyPreview);
        Assert.True(vm.IsSelectedMassTransit);
        Assert.Equal("Message", vm.BodyTitle);
        Assert.DoesNotContain("messageType", vm.SelectedBody, StringComparison.Ordinal);
        var rows = vm.SelectedMassTransit.ToDictionary(r => r.Name, r => r.Value);
        Assert.Equal("Sample.Contracts.OrderSubmitted", rows["Message type"]);
        Assert.Equal("System.InvalidOperationException: Customer is on hold", rows["Fault"]);
        Assert.Equal("sb://localhost/Sample.Contracts/OrderSubmitted", rows["To"]);

        vm.ToggleEnvelopeCommand.Execute(null);
        Assert.Contains("messageType", vm.SelectedBody, StringComparison.Ordinal);

        vm.UseAsTemplateCommand.Execute(null);
        Assert.Equal(OrderSubmitted, template?.Type);
        Assert.Contains("x1", catalog.TemplateFor(OrderSubmitted), StringComparison.Ordinal);
    }

    [Fact]
    public void Use_as_template_from_an_error_queue_opens_the_endpoint()
    {
        var mt = SampleTopology.MassTransit();
        var errorRow = new EntityRowViewModel(new CachedEntity(mt.Single(e => e.Path.Name == "order-service_error"), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null));
        var routing = new RoutingViewModel(errorRow.Path, _graph);
        EntityPath? opened = null;
        var detail = new EntityDetailViewModel(errorRow, null, null, routing, new FakeMessageService(), null, new MessageTypeCatalog(), (path, _, _) => opened = path);
        detail.Messages!.Messages.Add(new MessageRowViewModel(Envelope(1, OrderSubmitted, "{}")));
        detail.Messages.SelectedMessage = detail.Messages.Messages[0];

        detail.Messages.UseAsTemplateCommand.Execute(null);

        Assert.Equal(EntityPath.Queue("order-service"), opened);
    }
}
