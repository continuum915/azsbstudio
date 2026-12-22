using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

/// <summary>
/// Listing, locking, settling, state and purge on a session-enabled queue and subscription against a running
/// emulator. Skipped unless AZBSTUDIO_EMULATOR=1.
/// </summary>
[Collection("emulator")]
public sealed class SessionEmulatorTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly string _name = "ses-" + Guid.NewGuid().ToString("N")[..8];
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private IProfileConnection? _connection;

    private EntityPath Queue => EntityPath.Queue(_name);

    private EntityPath Topic => EntityPath.TopicPath(_name + "-t");

    private EntityPath Subscription => EntityPath.SubscriptionPath(Topic.Name, "all");

    private IMessageService Messages => _connection!.Messages;

    private static bool Enabled => Environment.GetEnvironmentVariable("AZBSTUDIO_EMULATOR") == "1";

    public async ValueTask InitializeAsync()
    {
        if (!Enabled)
        {
            return;
        }

        var secrets = new InMemorySecretStore();
        await secrets.SetAsync(_profile.SecretKey, DefaultProfiles.EmulatorDefaultSasKey, Ct);
        _connection = await new ServiceBusConnectionService(new ServiceBusClientFactory(secrets)).ConnectAsync(_profile, Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Queue, new QueueSettings { RequiresSession = true }), Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Topic, new TopicSettings()), Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Subscription, new SubscriptionSettings
        {
            RequiresSession = true,
            Rules = [new RuleSettings("all", new FilterSettings(FilterKind.True))],
        }), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.Entities.DeleteAsync(Subscription, Ct);
            await _connection.Entities.DeleteAsync(Topic, Ct);
            await _connection.Entities.DeleteAsync(Queue, Ct);
            await _connection.DisposeAsync();
        }
    }

    private static void RequireEmulator()
    {
        if (!Enabled)
        {
            Assert.Skip("Set AZBSTUDIO_EMULATOR=1 with the emulator running to run this test.");
        }
    }

    private Task SendAsync(EntityPath target, params string[] sessions) =>
        Messages.SendAsync(target, [.. sessions.Select(s => new OutgoingMessage(Encoding.UTF8.GetBytes(s)) { SessionId = s })], Ct);

    private MessagesViewModel ViewModel(EntityPath path) =>
        new(path, SubQueue.None, Messages, _profile, new FakeDialogService(), requiresSession: true);

    private static async Task PickAsync(MessagesViewModel vm, string? id)
    {
        vm.Sessions!.Selected = new SessionOption(id);
        await (vm.PeekCommand.ExecutionTask ?? Task.CompletedTask);
    }

    [Fact]
    public async Task Queue_sessions_are_listed_received_settled_and_dead_lettered()
    {
        RequireEmulator();
        await SendAsync(Queue, "a", "b", "a", "b", "a");
        var vm = ViewModel(Queue);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal([null, "a", "b"], vm.Sessions!.Options.Select(o => o.Id));
        Assert.Equal(5, vm.LoadedCount);

        await PickAsync(vm, "a");
        Assert.Equal(3, vm.LoadedCount);

        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Equal("a", vm.Sessions.Held!.SessionId);
        Assert.All(vm.Messages, m => Assert.True(m.IsLocked && m.SessionId == "a"));
        await vm.CompleteCommand.ExecuteAsync(vm.Messages[0]);
        await vm.DeadLetterCommand.ExecuteAsync(vm.Messages[0]);
        Assert.False(vm.StatusIsError, vm.Status);
        await vm.Sessions.RenewCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        await vm.Sessions.ReleaseCommand.ExecuteAsync(null);

        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Single(vm.Messages);
        var dead = Assert.Single(await Messages.PeekAsync(Queue, SubQueue.DeadLetter, null, 10, Ct));
        Assert.Equal("a", dead.SessionId);

        // Dead letters go back to their session.
        var moved = await Messages.MoveAsync(Queue, SubQueue.DeadLetter, [dead.SequenceNumber], Queue, TransferOptions.Default, null, Ct);
        Assert.True(moved.Succeeded);
        await vm.PeekCommand.ExecuteAsync(null);
        Assert.Equal(2, vm.LoadedCount);
    }

    [Fact]
    public async Task A_session_held_elsewhere_is_reported_and_skipped_by_purge()
    {
        RequireEmulator();
        await SendAsync(Queue, "a", "b", "b", "c");
        var vm = ViewModel(Queue);
        await using (var other = await Messages.Sessions.AcceptAsync(Queue, "a", TimeSpan.FromSeconds(5), Ct))
        {
            await PickAsync(vm, "a");
            await vm.ReceiveCommand.ExecuteAsync(null);
            Assert.Contains("locked by another consumer", vm.Status, StringComparison.Ordinal);

            await PickAsync(vm, null);
            await vm.PurgeCommand.ExecuteAsync(null);
            Assert.Contains("Purged 3 messages", vm.Status, StringComparison.Ordinal);
            Assert.Contains("1 session held by other consumers was skipped", vm.Status, StringComparison.Ordinal);
            Assert.Equal("a", Assert.Single(vm.Messages).SessionId);

            await vm.ReceiveCommand.ExecuteAsync(null);
            Assert.StartsWith("No session has messages", vm.Status, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task State_is_kept_without_messages_and_can_be_changed_and_cleared()
    {
        RequireEmulator();
        await using (var session = await Messages.Sessions.AcceptAsync(Queue, "idle", TimeSpan.FromSeconds(5), Ct))
        {
            Assert.Null(await session!.GetStateAsync(Ct));
            await session.SetStateAsync("one"u8.ToArray(), Ct);
        }

        var vm = ViewModel(Queue);
        await PickAsync(vm, "idle");
        Assert.Contains(new SessionOption("idle"), vm.Sessions!.Options);
        await vm.Sessions.ReadStateCommand.ExecuteAsync(null);
        Assert.Equal("one", vm.Sessions.StateText);
        vm.Sessions.StateText = "two";
        await vm.Sessions.SaveStateCommand.ExecuteAsync(null);
        await vm.Sessions.ReadStateCommand.ExecuteAsync(null);
        Assert.Equal("two", vm.Sessions.StateText);
        await vm.Sessions.ClearStateCommand.ExecuteAsync(null);
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Empty(await Messages.Sessions.ListAsync(Queue, 10, Ct));
    }

    [Fact]
    public async Task Subscription_sessions_work_the_same()
    {
        RequireEmulator();
        await SendAsync(Topic, "x", "y", "x");
        await Task.Delay(1000, Ct);
        var vm = ViewModel(Subscription);
        await PickAsync(vm, "x");
        Assert.Equal(2, vm.LoadedCount);
        await vm.ReceiveCommand.ExecuteAsync(null);
        Assert.NotEmpty(vm.Messages);
        await vm.CompleteCommand.ExecuteAsync(vm.Messages[0]);
        Assert.False(vm.StatusIsError, vm.Status);

        // Purging lets go of the session this app holds first.
        await PickAsync(vm, null);
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Contains("Purged 2 messages", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, vm.LoadedCount);
    }
}
