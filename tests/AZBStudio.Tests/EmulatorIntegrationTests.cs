using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Emulator;
using AZBStudio.ServiceBus;

namespace AZBStudio.Tests;

/// <summary>
/// End-to-end checks against a running emulator started from emulator/docker-compose.yml.
/// Skipped unless AZBSTUDIO_EMULATOR=1, so CI and machines without the emulator stay green.
/// </summary>
[Collection("emulator")]
public sealed class EmulatorIntegrationTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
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
        var service = new ServiceBusConnectionService(new ServiceBusClientFactory(secrets));
        var test = await service.TestAsync(_profile, cancellationToken: Ct);
        Assert.True(test.Success, test.Message);
        _connection = await service.ConnectAsync(_profile, Ct);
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

    [Fact]
    public async Task Lists_the_sample_topology_with_rules()
    {
        RequireEmulator();
        var top = await Connection.Entities.ListQueuesAndTopicsAsync(Ct).ToListAsync(Ct);
        Assert.Contains(top, e => e.Path == EntityPath.Queue("order-commands") && ((QueueSettings)e.Settings!).ForwardTo == "orders");
        var subs = await Connection.Entities.ListSubscriptionsAsync("orders", Ct).ToListAsync(Ct);
        var eu = subs.Single(s => s.Path.Name == "eu-warehouse");
        var settings = (SubscriptionSettings)eu.Settings!;
        Assert.Equal("warehouse-eu", settings.ForwardTo);
        Assert.Equal("region = 'EU'", Assert.Single(settings.Rules).Filter.SqlExpression);
        var billing = (SubscriptionSettings)subs.Single(s => s.Path.Name == "billing").Settings!;
        Assert.Equal("OrderPlaced", billing.Rules[0].Filter.Correlation?.Subject);
    }

    [Fact]
    public async Task Send_peek_receive_settle_resubmit_and_purge()
    {
        RequireEmulator();
        var queue = EntityPath.Queue("payments");
        await Connection.Messages.PurgeAsync(queue, SubQueue.None, cancellationToken: Ct);
        Assert.Equal(0, await Connection.Messages.PurgeAsync(queue, SubQueue.DeadLetter, cancellationToken: Ct)); // forwarded DLQ

        await Connection.Messages.SendAsync(queue,
        [
            new OutgoingMessage(Encoding.UTF8.GetBytes("""{"n":1}""")) { Subject = "one", ApplicationProperties = new Dictionary<string, object?> { ["region"] = "EU" } },
            new OutgoingMessage(Encoding.UTF8.GetBytes("""{"n":2}""")) { Subject = "two" },
        ], Ct);

        var peeked = await Connection.Messages.PeekAsync(queue, SubQueue.None, null, 10, Ct);
        Assert.Equal(["one", "two"], peeked.Select(m => m.Subject));
        Assert.Equal("EU", peeked[0].ApplicationProperties["region"]);

        var locked = await Connection.Messages.ReceiveAsync(queue, SubQueue.None, ReceiveMode.PeekLock, 10, TimeSpan.FromSeconds(5), Ct);
        Assert.Equal(2, locked.Count);
        Assert.All(locked, m => Assert.NotNull(m.LockToken));
        await Connection.Messages.SettleAsync(locked.Single(m => m.Subject == "one"), SettleAction.DeadLetter, Ct);
        await Connection.Messages.SettleAsync(locked.Single(m => m.Subject == "two"), SettleAction.Complete, Ct);

        // payments forwards dead letters to ops-deadletters in the sample, so read that queue.
        var dlqTarget = EntityPath.Queue("ops-deadletters");
        var forwarded = await PollAsync(() => Connection.Messages.PeekAsync(dlqTarget, SubQueue.None, null, 50, Ct), m => m.Any(x => x.Subject == "one"));
        Assert.Contains(forwarded, m => m.Subject == "one");

        // Resubmit straight from a queue's own dead-letter queue.
        var plain = EntityPath.Queue("ops-deadletters");
        await Connection.Messages.PurgeAsync(plain, SubQueue.None, cancellationToken: Ct);
        await Connection.Messages.SendAsync(plain, [new OutgoingMessage(Encoding.UTF8.GetBytes("x")) { Subject = "retry-me" }], Ct);
        var got = await Connection.Messages.ReceiveAsync(plain, SubQueue.None, ReceiveMode.PeekLock, 1, TimeSpan.FromSeconds(5), Ct);
        await Connection.Messages.SettleAsync(got[0], SettleAction.DeadLetter, Ct);
        var dead = await PollAsync(() => Connection.Messages.PeekAsync(plain, SubQueue.DeadLetter, null, 10, Ct), m => m.Count > 0);
        Assert.Equal("ManualDeadLetter", dead[0].DeadLetterReason);

        var resubmitted = await Connection.Messages.MoveAsync(plain, SubQueue.DeadLetter, [dead[0].SequenceNumber], plain, TransferOptions.Default, cancellationToken: Ct);
        Assert.Equal(1, resubmitted.Done);
        var back = await Connection.Messages.PeekAsync(plain, SubQueue.None, null, 10, Ct);
        var again = Assert.Single(back);
        Assert.Equal("retry-me", again.Subject);
        Assert.False(again.ApplicationProperties.ContainsKey("DeadLetterReason"));
        Assert.Empty(await Connection.Messages.PeekAsync(plain, SubQueue.DeadLetter, null, 10, Ct));

        var purged = await Connection.Messages.PurgeAsync(plain, SubQueue.None, cancellationToken: Ct);
        Assert.Equal(1, purged);
    }

    [Fact]
    public async Task Topic_send_follows_the_forward_chain_like_the_local_route_test()
    {
        RequireEmulator();
        var email = EntityPath.SubscriptionPath("notifications", "email");
        await Connection.Messages.PurgeAsync(email, SubQueue.None, cancellationToken: Ct);
        await Connection.Messages.PurgeAsync(EntityPath.SubscriptionPath("orders", "big-orders"), SubQueue.None, cancellationToken: Ct);

        await Connection.Messages.SendAsync(EntityPath.TopicPath("orders"),
        [
            new OutgoingMessage(Encoding.UTF8.GetBytes("{}"))
            {
                Subject = "OrderPlaced",
                ApplicationProperties = new Dictionary<string, object?> { ["region"] = "EU", ["total"] = 450L },
            },
        ], Ct);

        // orders → eu-warehouse → warehouse-eu → shipping-notify → notifications → email
        var landed = await PollAsync(() => Connection.Messages.PeekAsync(email, SubQueue.None, null, 10, Ct), m => m.Count > 0);
        Assert.Equal("OrderPlaced", landed[0].Subject);

        var big = await PollAsync(() => Connection.Messages.PeekAsync(EntityPath.SubscriptionPath("orders", "big-orders"), SubQueue.None, null, 10, Ct), m => m.Count > 0);
        Assert.Equal("high", big[0].ApplicationProperties["priority"]); // rule action ran
    }

    [Fact]
    public async Task Create_update_and_delete_entities()
    {
        RequireEmulator();
        var name = "it-" + Guid.NewGuid().ToString("N")[..8];
        var queue = EntityDescriptor.From(EntityPath.Queue(name), new QueueSettings { MaxDeliveryCount = 4, ForwardDeadLetteredMessagesTo = "ops-deadletters" });
        var created = await Connection.Entities.CreateAsync(queue, Ct);
        Assert.Equal(4, ((QueueSettings)created.Settings!).MaxDeliveryCount);

        var updated = await Connection.Entities.UpdateAsync(EntityDescriptor.From(queue.Path, (QueueSettings)created.Settings! with { MaxDeliveryCount = 7 }), Ct);
        Assert.Equal(7, ((QueueSettings)updated.Settings!).MaxDeliveryCount);

        var sub = EntityDescriptor.From(EntityPath.SubscriptionPath("orders", name), new SubscriptionSettings
        {
            Rules =
            [
                new RuleSettings("vip", FilterSettings.Sql("tier = 'gold'"), "SET vip = TRUE"),
                new RuleSettings("placed", new FilterSettings(FilterKind.Correlation) { Correlation = new CorrelationFilterSettings { Subject = "OrderPlaced" } }),
            ],
        });
        var createdSub = (SubscriptionSettings)(await Connection.Entities.CreateAsync(sub, Ct)).Settings!;
        Assert.Equal(["placed", "vip"], createdSub.Rules.Select(r => r.Name).Order(StringComparer.Ordinal));

        var edited = (SubscriptionSettings)(await Connection.Entities.UpdateAsync(
            EntityDescriptor.From(sub.Path, createdSub with { Rules = [new RuleSettings("vip", FilterSettings.Sql("tier = 'platinum'"))] }), Ct)).Settings!;
        var rule = Assert.Single(edited.Rules);
        Assert.Equal("tier = 'platinum'", rule.Filter.SqlExpression);

        await Connection.Entities.DeleteAsync(sub.Path, Ct);
        await Connection.Entities.DeleteAsync(queue.Path, Ct);
        Assert.Null(await Connection.Entities.GetAsync(queue.Path, Ct));
    }

    [Fact]
    public async Task Restart_works_with_the_installed_container_cli()
    {
        RequireEmulator();
        var profile = _profile with { ContainerName = "servicebus-emulator" };
        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        var control = new DockerEmulatorControl(secrets);
        Assert.True(await control.IsHealthyAsync(profile, Ct));
        await control.RestartAsync(profile, Ct);

        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (!await control.IsHealthyAsync(profile, Ct))
        {
            Assert.True(DateTime.UtcNow < deadline, "The emulator didn't come back within 3 minutes of a restart.");
            await Task.Delay(2000, Ct);
        }
    }

    [Fact]
    public async Task Runtime_counts_reflect_messages()
    {
        RequireEmulator();
        var queue = EntityPath.Queue("warehouse-us");
        await Connection.Messages.PurgeAsync(queue, SubQueue.None, cancellationToken: Ct);
        await Connection.Messages.SendAsync(queue, [new OutgoingMessage(Encoding.UTF8.GetBytes("x"))], Ct);
        // Counts are eventually consistent, as on Azure.
        EntityRuntimeCounts counts = null!;
        for (var i = 0; i < 20; i++)
        {
            counts = await Connection.Entities.GetRuntimeCountsAsync(queue, Ct);
            if (counts.Active == 1)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }

        Assert.Equal(1, counts.Active);
        await Connection.Messages.PurgeAsync(queue, SubQueue.None, cancellationToken: Ct);
    }

    private static async Task<IReadOnlyList<ServiceBusMessageView>> PollAsync(
        Func<Task<IReadOnlyList<ServiceBusMessageView>>> read, Func<IReadOnlyList<ServiceBusMessageView>, bool> done)
    {
        IReadOnlyList<ServiceBusMessageView> last = [];
        for (var i = 0; i < 20; i++)
        {
            last = await read();
            if (done(last))
            {
                return last;
            }

            await Task.Delay(500, Ct);
        }

        return last;
    }
}
