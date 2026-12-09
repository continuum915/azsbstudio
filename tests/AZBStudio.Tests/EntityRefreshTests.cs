using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

/// <summary>Refreshing one entity: <see cref="EntitySyncService.SyncOneAsync"/> and the Refresh command that uses it.</summary>
public sealed class EntityRefreshTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly SqliteEntityCache _cache;
    private readonly Guid _profile = Guid.NewGuid();

    public EntityRefreshTests() => _cache = new SqliteEntityCache(id => _dir.File($"{id:N}.db"));

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntityDescriptor SubWithRule(string topic, string name, string sql) => EntityDescriptor.From(
        EntityPath.SubscriptionPath(topic, name),
        new SubscriptionSettings { Rules = [new RuleSettings("only", FilterSettings.Sql(sql))] });

    private async Task<(EntitySyncService Sync, FakeEntityManager Manager)> SyncedAsync(params EntityDescriptor[] entities)
    {
        var manager = new FakeEntityManager(entities);
        var sync = new EntitySyncService(_cache, TimeProvider.System);
        await sync.SyncAsync(_profile, manager, cancellationToken: Ct);
        return (sync, manager);
    }

    private static CachedEntity Get(EntityRefreshOutcome outcome, EntityPath path) => outcome.Entities.Single(e => e.Path == path);

    [Fact]
    public async Task Queue_with_changed_settings_is_updated()
    {
        var (sync, manager) = await SyncedAsync(E.Queue("orders"), E.Queue("billing"));
        manager.All.RemoveAll(e => e.Path == EntityPath.Queue("orders"));
        manager.All.Add(EntityDescriptor.From(EntityPath.Queue("orders"), new QueueSettings { MaxDeliveryCount = 3 }));

        var outcome = await sync.SyncOneAsync(_profile, manager, EntityPath.Queue("orders"), cancellationToken: Ct);

        Assert.NotNull(outcome);
        Assert.True(outcome.Exists);
        Assert.Equal([EntityPath.Queue("orders")], outcome.Diff.Changed);
        Assert.Equal(3, ((QueueSettings)Get(outcome, EntityPath.Queue("orders")).Descriptor.Settings!).MaxDeliveryCount);
        Assert.False(outcome.Scope(EntityPath.Queue("billing")));
    }

    [Fact]
    public async Task Queue_deleted_elsewhere_is_marked_removed()
    {
        var (sync, manager) = await SyncedAsync(E.Queue("orders"), E.Queue("billing"));
        manager.All.RemoveAll(e => e.Path.Kind == EntityKind.Queue);

        var outcome = await sync.SyncOneAsync(_profile, manager, EntityPath.Queue("orders"), cancellationToken: Ct);

        Assert.NotNull(outcome);
        Assert.False(outcome.Exists);
        Assert.Equal([EntityPath.Queue("orders")], outcome.Diff.Removed);
        Assert.True(Get(outcome, EntityPath.Queue("orders")).IsRemoved);
        Assert.False(Get(outcome, EntityPath.Queue("billing")).IsRemoved); // out of scope, though also gone
    }

    [Fact]
    public async Task Failed_get_marks_nothing_removed()
    {
        var (sync, manager) = await SyncedAsync(E.Queue("orders"));
        manager.FailingGets.Add(EntityPath.Queue("orders"));

        await Assert.ThrowsAsync<TimeoutException>(() => sync.SyncOneAsync(_profile, manager, EntityPath.Queue("orders"), cancellationToken: Ct));

        Assert.False((await _cache.LoadAsync(_profile, Ct)).Single().IsRemoved);
    }

    [Fact]
    public async Task Topic_refresh_flags_only_its_deleted_subscription_and_keeps_rules()
    {
        var keep = SubWithRule("orders", "audit", "kind = 'a'");
        var (sync, manager) = await SyncedAsync(
            E.Topic("orders"), keep, E.Sub("orders", "gone"), E.Topic("billing"), E.Sub("billing", "ledger"));
        manager.All.RemoveAll(e => e.Path == EntityPath.SubscriptionPath("orders", "gone") || e.Path == EntityPath.SubscriptionPath("billing", "ledger"));
        manager.All.Add(E.Sub("orders", "late"));

        var outcome = await sync.SyncOneAsync(_profile, manager, EntityPath.TopicPath("orders"), cancellationToken: Ct);

        Assert.NotNull(outcome);
        Assert.Equal([EntityPath.SubscriptionPath("orders", "gone")], outcome.Diff.Removed);
        Assert.Equal([EntityPath.SubscriptionPath("orders", "late")], outcome.Diff.Added);
        Assert.Empty(outcome.Diff.Changed); // the rules came back with the subscription, so its settings match
        Assert.Equal(keep.SettingsJson, Get(outcome, keep.Path).Descriptor.SettingsJson);
        Assert.False(Get(outcome, EntityPath.SubscriptionPath("billing", "ledger")).IsRemoved); // another topic: untouched
    }

    [Fact]
    public async Task Topic_listing_failure_marks_nothing_removed()
    {
        var (sync, manager) = await SyncedAsync(E.Topic("orders"), E.Sub("orders", "audit"));
        manager.FailingTopics.Add("orders");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sync.SyncOneAsync(_profile, manager, EntityPath.TopicPath("orders"), cancellationToken: Ct));

        Assert.DoesNotContain(await _cache.LoadAsync(_profile, Ct), e => e.IsRemoved);
    }

    [Fact]
    public async Task Deleted_topic_takes_its_subscriptions_with_it()
    {
        var (sync, manager) = await SyncedAsync(E.Topic("orders"), E.Sub("orders", "audit"), E.Topic("billing"));
        manager.All.RemoveAll(e => e.Path.Name == "orders" || e.Path.Topic == "orders");

        var outcome = await sync.SyncOneAsync(_profile, manager, EntityPath.TopicPath("orders"), cancellationToken: Ct);

        Assert.NotNull(outcome);
        Assert.False(outcome.Exists);
        Assert.Equal(2, outcome.Diff.Removed.Count);
        Assert.True(Get(outcome, EntityPath.SubscriptionPath("orders", "audit")).IsRemoved);
        Assert.False(Get(outcome, EntityPath.TopicPath("billing")).IsRemoved);
    }

    [Fact]
    public async Task Superseded_refresh_writes_nothing()
    {
        var (sync, manager) = await SyncedAsync(E.Queue("orders"));
        manager.All.Clear();

        var outcome = await sync.SyncOneAsync(_profile, manager, EntityPath.Queue("orders"), () => false, Ct);

        Assert.Null(outcome);
        Assert.False((await _cache.LoadAsync(_profile, Ct)).Single().IsRemoved);
    }

    // ---- The command ----

    private readonly FakeConnectionService _connections = new(E.Queue("orders"), E.Queue("billing"), E.Topic("events"), E.Sub("events", "audit"));

    private async Task<MainWindowViewModel> ConnectedAsync()
    {
        var vm = new MainWindowViewModel(new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), _connections, new FakeDialogService(), _cache);
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        return vm;
    }

    [Fact]
    public async Task Command_reloads_the_row_and_reports_it()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(EntityPath.Queue("orders"))!;
        _connections.Entities.All.RemoveAll(e => e.Path == row.Path);
        _connections.Entities.All.Add(EntityDescriptor.From(row.Path, new QueueSettings { ForwardTo = "billing" }));

        Assert.True(vm.RefreshEntityCommand.CanExecute(row));
        await vm.RefreshEntityCommand.ExecuteAsync(row);

        Assert.Equal("billing", row.ForwardTarget);
        Assert.False(row.IsRefreshing);
        Assert.StartsWith("Refreshed orders · 1 changed", vm.StatusMessage, StringComparison.Ordinal);
        Assert.NotEmpty(vm.Routing.Inbound("billing")); // the routing graph was rebuilt
    }

    [Fact]
    public async Task Command_updates_the_open_entity_in_place()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(EntityPath.Queue("orders"))!;
        vm.Browser.SelectedRow = row;
        var detail = vm.Detail!;
        detail.SelectedTab = detail.Tabs.Single(t => t.Tab == EntityTab.Settings);
        _connections.Entities.All.RemoveAll(e => e.Path == row.Path);
        _connections.Entities.All.Add(EntityDescriptor.From(row.Path, new QueueSettings { MaxDeliveryCount = 2 }));

        await vm.RefreshEntityCommand.ExecuteAsync(null); // no row: the open entity (Shift+F5, header ↻)

        Assert.Same(detail, vm.Detail);
        Assert.Equal(EntityTab.Settings, detail.SelectedTab.Tab);
        Assert.Contains(detail.Settings, s => s is { Label: "Max delivery count", Value: "2" });
    }

    [Fact]
    public async Task Command_is_off_for_removed_rows_and_without_a_connection()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(EntityPath.Queue("orders"))!;
        _connections.Entities.All.RemoveAll(e => e.Path == row.Path);
        await vm.RefreshEntityCommand.ExecuteAsync(row);

        Assert.True(row.IsRemoved);
        Assert.False(vm.RefreshEntityCommand.CanExecute(row));
        Assert.False(vm.RefreshEntityCommand.CanExecute(null)); // nothing open
    }

    [Fact]
    public async Task Failure_is_reported_and_changes_nothing()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(EntityPath.Queue("orders"))!;
        _connections.Entities.FailingGets.Add(row.Path);

        await vm.RefreshEntityCommand.ExecuteAsync(row);

        Assert.False(row.IsRemoved);
        Assert.StartsWith("Couldn't refresh orders.", vm.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_full_sync_started_during_a_refresh_wins()
    {
        var vm = await ConnectedAsync();
        var row = vm.Browser.Find(EntityPath.Queue("orders"))!;
        var release = new TaskCompletionSource();
        _connections.Entities.BeforeGet = _ => release.Task;

        // The refresh reads "orders" as deleted, but is held until after a full sync that still finds it.
        _connections.Entities.All.RemoveAll(e => e.Path == row.Path);
        var refresh = vm.RefreshEntityCommand.ExecuteAsync(row);
        _connections.Entities.All.Add(E.Queue("orders"));
        await vm.RefreshCommand.ExecuteAsync(null);
        _connections.Entities.All.RemoveAll(e => e.Path == row.Path);
        release.SetResult();
        await refresh;

        Assert.False(row.IsRemoved);
        Assert.False((await _cache.LoadAsync(vm.ConnectedProfile!.Id, Ct)).Single(e => e.Path == row.Path).IsRemoved);
    }

    [Fact]
    public async Task Refresh_keeps_new_badges_elsewhere()
    {
        var vm = await ConnectedAsync();
        _connections.Entities.All.Add(E.Queue("fresh"));
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.Browser.Find(EntityPath.Queue("fresh"))!.IsNew);

        _connections.Entities.All.Add(E.Sub("events", "late"));
        await vm.RefreshEntityCommand.ExecuteAsync(vm.Browser.Find(EntityPath.TopicPath("events")));

        Assert.True(vm.Browser.Find(EntityPath.Queue("fresh"))!.IsNew);
        Assert.True(vm.Browser.Find(EntityPath.SubscriptionPath("events", "late"))!.IsNew);
    }
}
