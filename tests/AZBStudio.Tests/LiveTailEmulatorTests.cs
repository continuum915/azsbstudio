using System.Text;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>Watches an endpoint queue on a running emulator while a consumer empties it. Skipped unless AZBSTUDIO_EMULATOR=1.</summary>
[Collection("emulator")]
public sealed class LiveTailEmulatorTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") == "1";

    [Fact]
    public async Task An_endpoint_shows_everything_its_topic_sends_and_the_consumer_still_gets_it_all()
    {
        Assert.SkipUnless(Enabled, "Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        await UiThread.RunAsync(RunAsync);
    }

    private static async Task RunAsync()
    {
        using var dir = new TempDir();
        var name = "live-" + Guid.NewGuid().ToString("N")[..8];
        var queue = EntityPath.Queue(name);
        var topic = EntityPath.TopicPath(name + "-t");
        var feed = EntityPath.SubscriptionPath(topic.Name, name);
        var profile = new EmulatorProfile { Name = "Local emulator" };
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        await using var connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(profile, Ct);
        List<EntityDescriptor> entities =
        [
            EntityDescriptor.From(queue, new QueueSettings()),
            EntityDescriptor.From(topic, new TopicSettings()),
            EntityDescriptor.From(feed, new SubscriptionSettings { ForwardTo = name, Rules = [new RuleSettings("some", FilterSettings.Sql("n > 5"))] }),
        ];
        foreach (var entity in entities)
        {
            await connection.Entities.CreateAsync(entity, Ct);
        }

        try
        {
            var graph = new RoutingGraph(entities);
            await using var tails = new LiveTailsViewModel(new LiveTailContext(profile, connection.Entities, connection.Messages,
                new JsonCaptureStore(dir.Path), () => graph, new MessageTypeCatalog { Topology = new MassTransitTopology(graph) }));
            var tail = tails.For(queue);
            await tail.StartCommand.ExecuteAsync(null);
            await Until(() => tail.IsLive, tail);

            var consumer = ConsumeAsync(connection.Messages, queue, 25);
            await connection.Messages.SendAsync(topic, [.. Enumerable.Range(1, 30).Select(i =>
                new OutgoingMessage(Encoding.UTF8.GetBytes("{}")) { MessageId = $"m{i}", ApplicationProperties = new Dictionary<string, object?> { ["n"] = i } })], Ct);
            await Until(() => tail.Rows.Count >= 25, tail);
            Assert.Equal(25, await consumer);
            await tail.StopCommand.ExecuteAsync(null);
            Assert.Equal(Enumerable.Range(6, 25), tail.Rows.Select(r => (int)r.Row.Message.ApplicationProperties["n"]!).Order());

            var left = new List<string>();
            await foreach (var sub in connection.Entities.ListSubscriptionsAsync(topic.Name, Ct))
            {
                left.Add(sub.Path.Name);
            }

            Assert.Equal([name], left);
        }
        finally
        {
            foreach (var path in new[] { feed, topic, queue })
            {
                await connection.Entities.DeleteAsync(path, Ct);
            }
        }
    }

    private static async Task<int> ConsumeAsync(IMessageService messages, EntityPath path, int wanted)
    {
        var total = 0;
        await using var reader = messages.OpenReader(path);
        for (var tries = 0; total < wanted && tries < 15; tries++)
        {
            var batch = await reader.ReceiveAsync(100, TimeSpan.FromSeconds(3), Ct);
            await reader.CompleteAsync(batch, Ct);
            total += batch.Count;
        }

        return total;
    }

    private static async Task Until(Func<bool> condition, LiveTailViewModel tail)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out: {tail.StateText}, {tail.CountText}, {tail.ProblemText}");
            await Task.Delay(50, Ct);
        }
    }
}
