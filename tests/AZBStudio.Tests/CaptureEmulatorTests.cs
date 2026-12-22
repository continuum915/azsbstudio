using System.Text;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>Captures a topic and a queue on a running emulator while a consumer reads them. Skipped unless AZBSTUDIO_EMULATOR=1.</summary>
[Collection("emulator")]
public sealed class CaptureEmulatorTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") == "1";
    private readonly string _name = "cap-" + Guid.NewGuid().ToString("N")[..8];
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private readonly TempDir _dir = new();
    private IProfileConnection? _connection;

    private EntityPath Queue => EntityPath.Queue(_name);

    private EntityPath Topic => EntityPath.TopicPath(_name + "-t");

    private EntityPath Consumer => EntityPath.SubscriptionPath(Topic.Name, "consumer");

    private IProfileConnection Connection => _connection!;

    public async ValueTask InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(_profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        _connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(_profile, Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Queue, new QueueSettings()), Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Topic, new TopicSettings()), Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Consumer, new SubscriptionSettings { Rules = [new RuleSettings("all", FilterSettings.True)] }), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _dir.Dispose();
        if (_connection is not null)
        {
            await Connection.Entities.DeleteAsync(Consumer, Ct);
            await Connection.Entities.DeleteAsync(Topic, Ct);
            await Connection.Entities.DeleteAsync(Queue, Ct);
            await _connection.DisposeAsync();
        }
    }

    private CaptureSession Session(EntityPath path, string? filter = null) => new(
        new CaptureInfo { Id = Guid.NewGuid(), ProfileId = _profile.Id, Path = path, Filter = filter, StartedAt = DateTimeOffset.UtcNow },
        Connection.Entities, Connection.Messages, new JsonCaptureStore(_dir.Path), _profile, new CaptureOptions { PollInterval = TimeSpan.FromMilliseconds(250) });

    private Task SendAsync(EntityPath path, int from, int count) => Connection.Messages.SendAsync(path, [.. Enumerable.Range(from, count).Select(i =>
        new OutgoingMessage(Encoding.UTF8.GetBytes($"{{\"n\":{i}}}")) { MessageId = $"m{i}", ApplicationProperties = new Dictionary<string, object?> { ["n"] = i } })], Ct);

    private static async Task Until(CaptureSession session, Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (!condition())
        {
            Assert.True(session.IsRunning, session.Error);
            Assert.True(DateTime.UtcNow < deadline, $"Timed out: {session.State}, {session.Count} captured, {session.LastProblem}");
            await Task.Delay(50, Ct);
        }
    }

    private async Task<int> ConsumeAsync(EntityPath path)
    {
        // One receiver with locks, as a real consumer has. Receive-and-delete with a receiver per batch loses the messages
        // on their way when it closes, capture or not.
        var total = 0;
        await using var reader = Connection.Messages.OpenReader(path);
        while (true)
        {
            var batch = await reader.ReceiveAsync(100, TimeSpan.FromSeconds(3), Ct);
            if (batch.Count == 0)
            {
                return total;
            }

            await reader.CompleteAsync(batch, Ct);
            total += batch.Count;
        }
    }

    [Fact]
    public async Task Topic_capture_records_everything_and_the_consumer_still_gets_it_all()
    {
        Assert.SkipUnless(Enabled, "Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        await using var all = Session(Topic);
        await using var some = Session(Topic, "n > 20");
        all.Start();
        some.Start();
        await Until(all, () => all.State == CaptureState.Recording);
        await Until(some, () => some.State == CaptureState.Recording);

        var consumer = ConsumeAsync(Consumer);
        await SendAsync(Topic, 1, 30);
        await Until(all, () => all.Count == 30);
        await Until(some, () => some.Count == 10);
        await Task.WhenAll(all.StopAsync(), some.StopAsync());

        // The emulator can pause for longer than the consumer waits, so what it hasn't taken yet has to still be there.
        var consumed = await consumer;
        var waiting = await Connection.Messages.PeekAsync(Consumer, SubQueue.None, 0, 100, Ct);
        Assert.Equal(30, consumed + waiting.Count);
        var saved = await new JsonCaptureStore(_dir.Path).LoadMessagesAsync(all.Info, Ct);
        Assert.Equal(Enumerable.Range(1, 30), saved.Select(m => (int)m.ApplicationProperties["n"]!).Order());
        var left = new List<string>();
        await foreach (var sub in Connection.Entities.ListSubscriptionsAsync(Topic.Name, Ct))
        {
            left.Add(sub.Path.Name);
        }

        Assert.Equal(["consumer"], left);
    }

    [Fact]
    public async Task Queue_capture_records_new_messages_leaves_them_there_and_counts_the_missed()
    {
        Assert.SkipUnless(Enabled, "Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        await SendAsync(Queue, 1, 5);
        await using var session = Session(Queue);
        session.Start();
        await Until(session, () => session.State == CaptureState.Recording);
        await SendAsync(Queue, 6, 3);
        await Until(session, () => session.Count == 3);
        Assert.Equal(0, session.Missed);
        Assert.Equal(8, await ConsumeAsync(Queue));

        // A consumer that keeps up: whatever the capture doesn't see has to show up as missed.
        var consumer = Task.Run(() => ConsumeAsync(Queue), Ct);
        await SendAsync(Queue, 9, 40);
        await consumer;
        await SendAsync(Queue, 49, 1); // A jump only shows once something newer is seen.
        await Until(session, () => session.Count + session.Missed == 44);
        await session.StopAsync();
        Assert.Equal(1, await ConsumeAsync(Queue));
    }
}
