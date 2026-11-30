using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>
/// Scheduling, listing, rescheduling and cancelling against a running emulator.
/// Skipped unless AZBSTUDIO_EMULATOR=1.
/// </summary>
[Collection("emulator")]
public sealed class ScheduledEmulatorTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly string _name = "sch-" + Guid.NewGuid().ToString("N")[..8];
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private readonly InMemoryScheduledLog _log = new();
    private IProfileConnection? _connection;

    private EntityPath Queue => EntityPath.Queue(_name);

    private EntityPath Topic => EntityPath.TopicPath(_name + "-t");

    private EntityPath Subscription => EntityPath.SubscriptionPath(Topic.Name, "all");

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
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Queue, new QueueSettings()), Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Topic, new TopicSettings()), Ct);
        await Connection.Entities.CreateAsync(EntityDescriptor.From(Subscription, new SubscriptionSettings
        {
            Rules = [new RuleSettings("all", new FilterSettings(FilterKind.True))],
        }), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await Connection.Entities.DeleteAsync(Subscription, Ct);
            await Connection.Entities.DeleteAsync(Topic, Ct);
            await Connection.Entities.DeleteAsync(Queue, Ct);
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

    private RoutingGraph Graph() => new([
        EntityDescriptor.From(Queue, new QueueSettings()),
        EntityDescriptor.From(Topic, new TopicSettings()),
        EntityDescriptor.From(Subscription, new SubscriptionSettings { Rules = [new RuleSettings("all", new FilterSettings(FilterKind.True))] }),
    ]);

    private RoutingViewModel Routing(EntityPath path) =>
        new(path, Graph(), Connection.Messages, _profile, dialogs: new FakeDialogService(), scheduledLog: _log);

    private ScheduledMessagesViewModel Scheduled(EntityPath path, FakeDialogService? dialogs = null) =>
        new(path, Connection.Messages, _profile, dialogs ?? new FakeDialogService(), _log);

    /// <summary>The emulator can take a moment before a new scheduled message shows up in a peek.</summary>
    private static async Task<int> RefreshUntilAsync(ScheduledMessagesViewModel vm, int count)
    {
        for (var i = 0; i < 20; i++)
        {
            await vm.RefreshCommand.ExecuteAsync(null);
            if (vm.Rows.Count == count)
            {
                break;
            }

            await Task.Delay(500, Ct);
        }

        return vm.Rows.Count;
    }

    [Fact]
    public async Task A_queue_lists_counts_reschedules_and_cancels_scheduled_messages()
    {
        RequireEmulator();
        var send = Routing(Queue);
        send.Subject = "Later";
        send.IsScheduling = true;
        send.ScheduleText = "+30m";
        await send.SendCommand.ExecuteAsync(null);
        Assert.False(send.SendFailed, send.SendStatus);
        send.Subject = "Much later";
        send.ScheduleText = "+2h";
        await send.SendCommand.ExecuteAsync(null);
        await Connection.Messages.SendAsync(Queue, [new OutgoingMessage("{}"u8.ToArray()) { Subject = "Now" }], Ct);

        var vm = Scheduled(Queue);
        Assert.Equal(2, await RefreshUntilAsync(vm, 2));
        Assert.Equal(["Later", "Much later"], vm.Rows.Select(r => r.Title));

        var counts = await Connection.Entities.GetRuntimeCountsAsync(Queue, Ct);
        Assert.Equal(2, counts.Scheduled);
        Assert.Equal(1, counts.Active);

        var dialogs = new FakeDialogService { PromptAnswer = "+3h" };
        vm = Scheduled(Queue, dialogs);
        await RefreshUntilAsync(vm, 2);
        vm.SelectedRow = vm.Rows[0];
        var original = vm.SelectedRow.SequenceNumber;
        await vm.RescheduleCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Equal(2, await RefreshUntilAsync(vm, 2));
        Assert.DoesNotContain(vm.Rows, r => r.SequenceNumber == original);
        Assert.Equal(["Much later", "Later"], vm.Rows.Select(r => r.Title));

        await vm.CancelAllCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Equal(0, await RefreshUntilAsync(vm, 0));
        Assert.Equal(0, (await Connection.Entities.GetRuntimeCountsAsync(Queue, Ct)).Scheduled);
    }

    [Fact]
    public async Task A_topic_cancels_from_the_log_and_the_rest_arrive_on_time()
    {
        RequireEmulator();
        var send = Routing(Subscription); // a subscription's send panel schedules on its topic
        send.IsScheduling = true;
        send.Subject = "Cancelled";
        send.ScheduleText = "+4s";
        await send.SendCommand.ExecuteAsync(null);
        send.Subject = "Delivered";
        send.ScheduleText = "+4s";
        await send.SendCommand.ExecuteAsync(null);
        Assert.False(send.SendFailed, send.SendStatus);

        var vm = Scheduled(Topic);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(["Cancelled", "Delivered"], vm.Rows.Select(r => r.Title).Order(StringComparer.Ordinal));
        vm.Rows.Single(r => r.Title == "Cancelled").IsChecked = true;
        await vm.CancelCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Equal("Delivered", Assert.Single(vm.Rows).Title);

        // Nothing waits on the subscription until it's due.
        Assert.Empty(await Connection.Messages.PeekAsync(Subscription, SubQueue.None, null, 10, Ct));
        IReadOnlyList<ServiceBusMessageView> arrived = [];
        for (var i = 0; i < 30 && arrived.Count == 0; i++)
        {
            await Task.Delay(500, Ct);
            arrived = await Connection.Messages.PeekAsync(Subscription, SubQueue.None, null, 10, Ct);
        }

        await Task.Delay(2000, Ct);
        arrived = await Connection.Messages.PeekAsync(Subscription, SubQueue.None, null, 10, Ct);
        Assert.Equal("Delivered", Assert.Single(arrived).Subject);
    }
}
