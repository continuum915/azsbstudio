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
/// Finding, completing, dead-lettering and returning deferred messages of a queue, a subscription and session-enabled
/// ones against a running emulator. Skipped unless AZBSTUDIO_EMULATOR=1.
/// </summary>
[Collection("emulator")]
public sealed class DeferredEmulatorTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private readonly string _name = "def-" + Guid.NewGuid().ToString("N")[..8];
    private readonly EmulatorProfile _profile = new() { Name = "Local emulator" };
    private IProfileConnection? _connection;

    private EntityPath Queue => EntityPath.Queue(_name);

    private EntityPath SessionQueue => EntityPath.Queue(_name + "-s");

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
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Queue, new QueueSettings()), Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(SessionQueue, new QueueSettings { RequiresSession = true }), Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Topic, new TopicSettings()), Ct);
        await _connection.Entities.CreateAsync(EntityDescriptor.From(Subscription, new SubscriptionSettings
        {
            Rules = [new RuleSettings("all", new FilterSettings(FilterKind.True))],
        }), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
        {
            await _connection.Entities.DeleteAsync(Subscription, Ct);
            await _connection.Entities.DeleteAsync(Topic, Ct);
            await _connection.Entities.DeleteAsync(SessionQueue, Ct);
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

    private Task SendAsync(EntityPath target, params string[] bodies) =>
        Messages.SendAsync(target, [.. bodies.Select(b => new OutgoingMessage(Encoding.UTF8.GetBytes(b)))], Ct);

    /// <summary>Receives until every message is locked, then defers the ones whose body is in <paramref name="bodies"/>.</summary>
    private async Task DeferAsync(EntityPath path, SubQueue subQueue, int total, params string[] bodies)
    {
        var received = new List<ServiceBusMessageView>();
        for (var i = 0; i < 10 && received.Count < total; i++)
        {
            received.AddRange(await Messages.ReceiveAsync(path, subQueue, ReceiveMode.PeekLock, 100, TimeSpan.FromSeconds(3), Ct));
        }

        Assert.Equal(total, received.Count);
        foreach (var m in received)
        {
            await Messages.SettleAsync(m, bodies.Contains(Body(m)) ? SettleAction.Defer : SettleAction.Abandon, Ct);
        }
    }

    private static string Body(ServiceBusMessageView m) => Encoding.UTF8.GetString(m.Body.Span);

    private async Task<string[]> BodiesAsync(EntityPath path, SubQueue subQueue = SubQueue.None) =>
        [.. (await Messages.PeekAsync(path, subQueue, null, 100, Ct)).Select(Body)];

    private MessagesViewModel ViewModel(EntityPath path, SubQueue subQueue = SubQueue.None, bool sessions = false) =>
        new(path, subQueue, Messages, _profile, new FakeDialogService(), requiresSession: sessions);

    private static async Task ActAsync(MessagesViewModel vm, CommunityToolkit.Mvvm.Input.IAsyncRelayCommand command, params string[] bodies)
    {
        foreach (var row in vm.Messages)
        {
            row.IsChecked = bodies.Contains(Body(row.Message));
        }

        Assert.True(command.CanExecute(null));
        await command.ExecuteAsync(null);
    }

    [Fact]
    public async Task Queue_deferred_messages_are_found_completed_dead_lettered_and_returned()
    {
        RequireEmulator();
        await SendAsync(Queue, "a", "b", "c", "d", "e");
        await DeferAsync(Queue, SubQueue.None, 5, "b", "c", "d");
        var vm = ViewModel(Queue);
        await vm.FindDeferredCommand.ExecuteAsync(null);
        Assert.Equal(["b", "c", "d"], vm.Messages.Select(m => Body(m.Message)));

        await ActAsync(vm, vm.CompleteDeferredCommand, "b");
        Assert.False(vm.StatusIsError, vm.Status);
        await ActAsync(vm, vm.DeadLetterDeferredCommand, "c");
        Assert.False(vm.StatusIsError, vm.Status);
        await ActAsync(vm, vm.ReturnDeferredCommand, "d");
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Empty(vm.Messages);

        Assert.Equal(["c"], await BodiesAsync(Queue, SubQueue.DeadLetter));
        var left = await Messages.PeekAsync(Queue, SubQueue.None, null, 100, Ct);
        Assert.Equal(["a", "d", "e"], left.Select(Body).Order(StringComparer.Ordinal));
        Assert.All(left, m => Assert.Equal(MessageState.Active, m.State));
    }

    [Fact]
    public async Task A_message_that_is_gone_does_not_hold_up_the_others()
    {
        RequireEmulator();
        await SendAsync(Queue, "a", "b", "c");
        await DeferAsync(Queue, SubQueue.None, 3, "a", "c");
        var all = await Messages.PeekAsync(Queue, SubQueue.None, null, 10, Ct);

        // "b" is active, so it can't be fetched as a deferred message.
        var result = await Messages.SettleDeferredAsync(Queue, all, DeferredAction.Complete, false, TransferOptions.Default, null, Ct);
        Assert.Equal(2, result.Done);
        Assert.Equal(all.Single(m => Body(m) == "b").SequenceNumber, Assert.Single(result.Failures).SequenceNumber);
        Assert.Equal(1, result.Count(TransferProblem.NotFound));
        Assert.Equal(["b"], await BodiesAsync(Queue));
    }

    [Fact]
    public async Task Move_and_delete_reach_deferred_messages_and_purge_leaves_them()
    {
        RequireEmulator();
        await SendAsync(Queue, "a", "b", "c", "d");
        foreach (var m in await Messages.ReceiveAsync(Queue, SubQueue.None, ReceiveMode.PeekLock, 100, TimeSpan.FromSeconds(3), Ct))
        {
            await Messages.SettleAsync(m, SettleAction.DeadLetter, Ct);
        }

        await DeferAsync(Queue, SubQueue.DeadLetter, 4, "a", "b", "d");
        var dead = (await Messages.PeekAsync(Queue, SubQueue.DeadLetter, null, 10, Ct)).ToDictionary(Body, m => m.SequenceNumber);

        // One deferred and one active together.
        var moved = await Messages.MoveAsync(Queue, SubQueue.DeadLetter, [dead["a"], dead["c"]], Queue, TransferOptions.Default, null, Ct);
        Assert.Equal(2, moved.Done);
        Assert.Equal(1, await Messages.DeleteAsync(Queue, SubQueue.DeadLetter, [dead["b"]], null, Ct));
        Assert.Equal(["d"], await BodiesAsync(Queue, SubQueue.DeadLetter));

        var vm = ViewModel(Queue, SubQueue.DeadLetter);
        await vm.PurgeCommand.ExecuteAsync(null);
        Assert.Equal("d", Body(Assert.Single(vm.Messages).Message));
        Assert.Contains("Deferred messages are still here", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscription_deferred_messages_return_through_the_topic()
    {
        RequireEmulator();
        await SendAsync(Topic, "a", "b");
        await DeferAsync(Subscription, SubQueue.None, 2, "a", "b");
        var vm = ViewModel(Subscription);
        await vm.FindDeferredCommand.ExecuteAsync(null);
        await ActAsync(vm, vm.ReturnDeferredCommand, "a");
        Assert.False(vm.StatusIsError, vm.Status);
        await ActAsync(vm, vm.DeadLetterDeferredCommand, "b");
        Assert.False(vm.StatusIsError, vm.Status);
        Assert.Equal(["b"], await BodiesAsync(Subscription, SubQueue.DeadLetter));
        Assert.Equal(MessageState.Active, Assert.Single(await Messages.PeekAsync(Subscription, SubQueue.None, null, 10, Ct)).State);
    }

    [Fact]
    public async Task Session_deferred_messages_are_settled_through_their_sessions()
    {
        RequireEmulator();
        await Messages.SendAsync(SessionQueue, [.. "a1 a2 b1 c1".Split(' ').Select(b => new OutgoingMessage(Encoding.UTF8.GetBytes(b)) { SessionId = b[..1] })], Ct);
        foreach (var id in "abc".Select(c => c.ToString()))
        {
            await using var session = await Messages.Sessions.AcceptAsync(SessionQueue, id, TimeSpan.FromSeconds(5), Ct);
            foreach (var m in await session!.ReceiveAsync(10, TimeSpan.FromSeconds(3), Ct))
            {
                await session.SettleAsync(m, SettleAction.Defer, Ct);
            }
        }

        var vm = ViewModel(SessionQueue, sessions: true);
        await vm.FindDeferredCommand.ExecuteAsync(null);
        Assert.Equal(4, vm.Messages.Count);
        await using (await Messages.Sessions.AcceptAsync(SessionQueue, "c", TimeSpan.FromSeconds(5), Ct))
        {
            await ActAsync(vm, vm.DeadLetterDeferredCommand, "a1", "b1", "c1");
            Assert.Contains("Dead-lettered 2 of 3", vm.Status, StringComparison.Ordinal);
            Assert.Contains("Session c is locked by another consumer", vm.Status, StringComparison.Ordinal);
        }

        await ActAsync(vm, vm.ReturnDeferredCommand, "a2");
        Assert.False(vm.StatusIsError, vm.Status);
        await ActAsync(vm, vm.CompleteDeferredCommand, "c1");
        Assert.False(vm.StatusIsError, vm.Status);

        Assert.Equal("a1 b1", string.Join(' ', (await BodiesAsync(SessionQueue, SubQueue.DeadLetter)).Order(StringComparer.Ordinal)));
        var back = Assert.Single(await Messages.PeekAsync(SessionQueue, SubQueue.None, null, 10, Ct));
        Assert.Equal("a2", Body(back));
        Assert.Equal("a", back.SessionId);
        Assert.Equal(MessageState.Active, back.State);
    }
}
