using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;

namespace AZBStudio.Tests;

/// <summary>
/// MassTransit support against a running emulator, using the MassTransit-shaped entities in emulator/Config.json:
/// message-type topics, subscriptions forwarding to receive endpoint queues, and error queues.
/// Skipped unless AZBSTUDIO_EMULATOR=1.
/// </summary>
[Collection("emulator")]
public sealed class MassTransitEmulatorTests : IAsyncLifetime
{
    private const string OrderSubmitted = "urn:message:Sample.Contracts:OrderSubmitted";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly EntityPath Topic = EntityPath.TopicPath("Sample.Contracts/OrderSubmitted");
    private static readonly EntityPath OrderService = EntityPath.Queue("order-service");
    private static readonly EntityPath Notifications = EntityPath.Queue("notification-service");
    private static readonly EntityPath ErrorQueue = EntityPath.Queue("order-service_error");
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private IProfileConnection? _connection;

    private IProfileConnection Connection => _connection!;

    public async ValueTask InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            return;
        }

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(_profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        _connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(_profile, Ct);
        foreach (var path in new[] { OrderService, Notifications, ErrorQueue })
        {
            await Connection.Messages.PurgeAsync(path, SubQueue.None, cancellationToken: Ct);
            await Connection.Messages.PurgeAsync(path, SubQueue.DeadLetter, cancellationToken: Ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }
    }

    private static void RequireEmulator()
    {
        if (Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") != "1")
        {
            Assert.Skip("Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        }
    }

    private async Task<RoutingGraph> GraphAsync()
    {
        var entities = await Connection.Entities.ListQueuesAndTopicsAsync(Ct).ToListAsync(Ct);
        foreach (var topic in entities.Where(e => e.Path.Kind == EntityKind.Topic).ToList())
        {
            entities.AddRange(await Connection.Entities.ListSubscriptionsAsync(topic.Path.Name, Ct).ToListAsync(Ct));
        }

        return new RoutingGraph(entities);
    }

    [Fact]
    public async Task Recognises_the_masstransit_topology_from_live_entities()
    {
        RequireEmulator();
        var mt = new MassTransitTopology(await GraphAsync());

        // The emulator lowercases entity names, so the type's casing is a guess until a message or contracts DLL confirms it.
        var urn = mt.TypeOfTopic(Topic.Name);
        Assert.Equal(OrderSubmitted, urn?.Value, ignoreCase: true);
        Assert.Equal(["ordersubmitted", "paymentcaptured"], mt.TypesConsumedBy("order-service").Select(u => u.ShortName.ToLowerInvariant()));
        Assert.Equal("order-service", mt.SideQueue("order-service_error")?.Endpoint);
        Assert.Equal("notification-service", mt.Consumer(EntityPath.SubscriptionPath(Topic.Name, "notification-service"))?.Queue);
    }

    [Fact]
    public async Task Send_in_masstransit_mode_reaches_both_endpoints_and_peeks_as_masstransit()
    {
        RequireEmulator();
        var graph = await GraphAsync();
        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(graph) };
        var send = new RoutingViewModel(Topic, graph, Connection.Messages, _profile, massTransit: catalog);
        Assert.True(send.IsMassTransitMode);
        Assert.Equal(OrderSubmitted, send.MessageType, ignoreCase: true);
        Assert.Equal("Lands in 2 places", send.ResultSummary);

        // With lowercased names the casing is flagged as a guess; the user types the real one.
        Assert.True(send.HasMessageTypeWarning);
        send.MessageType = OrderSubmitted;
        Assert.False(send.HasMessageTypeWarning);

        send.Body = """{ "orderId": "3f1c9a52-6a43-4c55-9a1e-0c1f8c1a7d10", "customerNumber": "C-1001", "total": 129.5 }""";
        send.CorrelationId = "3f1c9a52-6a43-4c55-9a1e-0c1f8c1a7d10";
        await send.SendCommand.ExecuteAsync(null);
        Assert.False(send.SendFailed, send.SendStatus);

        foreach (var endpoint in new[] { OrderService, Notifications })
        {
            var peek = new MessagesViewModel(endpoint, SubQueue.None, Connection.Messages, _profile, null, massTransit: catalog);
            for (var i = 0; i < 20 && peek.Messages.Count == 0; i++)
            {
                await peek.PeekCommand.ExecuteAsync(null);
                if (peek.Messages.Count == 0)
                {
                    await Task.Delay(500, Ct);
                }
            }

            var row = Assert.Single(peek.Messages);
            Assert.Equal(MassTransitEnvelope.ContentType, row.Message.ContentType);
            Assert.Equal("OrderSubmitted", row.Title);
            Assert.Contains("C-1001", peek.SelectedBody, StringComparison.Ordinal);
            Assert.DoesNotContain("messageType", peek.SelectedBody, StringComparison.Ordinal);
            var rows = peek.SelectedMassTransit.ToDictionary(r => r.Name, r => r.Value);
            Assert.Equal("Sample.Contracts.OrderSubmitted", rows["Message type"]);
            Assert.Equal(row.Message.MessageId, rows["Message ID"]);
            Assert.Equal("3f1c9a52-6a43-4c55-9a1e-0c1f8c1a7d10", row.Message.CorrelationId);
            Assert.Equal("sb://localhost/Sample.Contracts/OrderSubmitted", rows["To"]);
        }

        Assert.Contains("C-1001", catalog.TemplateFor(OrderSubmitted), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Find_types_reads_error_queues_and_dead_letters()
    {
        RequireEmulator();
        var graph = await GraphAsync();

        // What MassTransit leaves behind: a faulted message in the endpoint's error queue, with fault headers...
        var faulted = MassTransitEnvelope.ToOutgoing("""{ "orderId": "a1", "amount": 42.0 }""", new EnvelopeOptions
        {
            MessageType = "urn:message:Sample.Contracts:PaymentCaptured",
            Host = "localhost",
            Destination = EntityPath.TopicPath("Sample.Contracts/PaymentCaptured"),
        }, new OutgoingMessage(Array.Empty<byte>())
        {
            ApplicationProperties = new Dictionary<string, object?>
            {
                ["MT-Fault-ExceptionType"] = "System.TimeoutException",
                ["MT-Fault-Message"] = "Payment gateway timed out",
                ["MT-Reason"] = "fault",
            },
        });
        await Connection.Messages.SendAsync(ErrorQueue, [faulted], Ct);

        // ...and a message dead-lettered by the broker after too many deliveries.
        var poison = MassTransitEnvelope.ToOutgoing("""{ "customerNumber": "C-7" }""", new EnvelopeOptions
        {
            MessageType = "urn:message:Sample.Contracts:CustomerNotified",
            Host = "localhost",
            Destination = Notifications,
        }, new OutgoingMessage(Array.Empty<byte>()));
        await Connection.Messages.SendAsync(Notifications, [poison], Ct);
        var locked = await Connection.Messages.ReceiveAsync(Notifications, SubQueue.None, ReceiveMode.PeekLock, 1, TimeSpan.FromSeconds(5), Ct);
        await Connection.Messages.SettleAsync(Assert.Single(locked), SettleAction.DeadLetter, Ct);

        var catalog = new MessageTypeCatalog { Topology = new MassTransitTopology(graph) };
        var send = new RoutingViewModel(Topic, graph, Connection.Messages, _profile, massTransit: catalog);
        for (var i = 0; i < 10; i++)
        {
            await send.FindMessageTypesCommand.ExecuteAsync(null);
            if (send.TypeSuggestions.Count(s => s.Source == MessageTypeSource.Peeked) >= 2)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }

        Assert.Contains(send.TypeSuggestions, s => s.Urn == "urn:message:Sample.Contracts:PaymentCaptured" && s.SourceText == "seen in order-service_error");
        Assert.Contains(send.TypeSuggestions, s => s.Urn == "urn:message:Sample.Contracts:CustomerNotified" && s.SourceText == "seen in dead letters of notification-service");

        var errors = new MessagesViewModel(ErrorQueue, SubQueue.None, Connection.Messages, _profile, null);
        await errors.PeekCommand.ExecuteAsync(null);
        var fault = errors.SelectedMassTransit.Single(r => r.Name == "Fault");
        Assert.Equal("System.TimeoutException: Payment gateway timed out", fault.Value);
    }
}
