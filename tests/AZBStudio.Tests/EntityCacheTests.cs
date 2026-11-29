using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class EntityCacheTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly Guid _profile = Guid.NewGuid();
    private readonly SqliteEntityCache _cache;
    private readonly DateTimeOffset _t0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);

    public EntityCacheTests() => _cache = new SqliteEntityCache(id => _dir.File($"{id:N}.db"));

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Reconcile_reports_added_changed_and_removed()
    {
        await _cache.ReconcileAsync(_profile, [E.Queue("a"), E.Queue("b", "{\"x\":1}"), E.Topic("c")], _ => true, _t0, Ct);

        var diff = await _cache.ReconcileAsync(_profile, [E.Queue("b", "{\"x\":2}"), E.Topic("c"), E.Queue("d")], _ => true, _t0.AddMinutes(1), Ct);

        Assert.Equal([EntityPath.Queue("d")], diff.Added);
        Assert.Equal([EntityPath.Queue("b")], diff.Changed);
        Assert.Equal([EntityPath.Queue("a")], diff.Removed);

        var all = await _cache.LoadAsync(_profile, Ct);
        var a = all.Single(e => e.Path == EntityPath.Queue("a"));
        Assert.Equal(_t0.AddMinutes(1), a.RemovedAt);
        Assert.False(a.Hidden);
        Assert.Equal("{\"x\":2}", all.Single(e => e.Path == EntityPath.Queue("b")).Descriptor.SettingsJson);
    }

    [Fact]
    public async Task Out_of_scope_rows_are_not_marked_removed()
    {
        await _cache.ReconcileAsync(_profile, [E.Topic("t"), E.Sub("t", "s1")], _ => true, _t0, Ct);

        var diff = await _cache.ReconcileAsync(_profile, [E.Topic("t")], p => p.Kind != EntityKind.Subscription, _t0, Ct);

        Assert.Empty(diff.Removed);
        Assert.Null((await _cache.LoadAsync(_profile, Ct)).Single(e => e.Path.Kind == EntityKind.Subscription).RemovedAt);
    }

    [Fact]
    public async Task Seen_removed_rows_are_hidden_on_the_next_sync_and_purged_after_retention()
    {
        await _cache.ReconcileAsync(_profile, [E.Queue("a")], _ => true, _t0, Ct);
        await _cache.ReconcileAsync(_profile, [], _ => true, _t0.AddMinutes(1), Ct);
        await _cache.MarkSeenAsync(_profile, [EntityPath.Queue("a")], Ct);
        await _cache.ReconcileAsync(_profile, [], _ => true, _t0.AddMinutes(2), Ct);

        Assert.True(Assert.Single(await _cache.LoadAsync(_profile, Ct)).Hidden);

        await _cache.PurgeRemovedAsync(_profile, _t0.AddDays(8), Ct);
        Assert.Empty(await _cache.LoadAsync(_profile, Ct));
    }

    [Fact]
    public async Task Entity_that_comes_back_counts_as_new_and_is_restored()
    {
        await _cache.ReconcileAsync(_profile, [E.Queue("a")], _ => true, _t0, Ct);
        await _cache.ReconcileAsync(_profile, [], _ => true, _t0.AddMinutes(1), Ct);

        var diff = await _cache.ReconcileAsync(_profile, [E.Queue("a")], _ => true, _t0.AddMinutes(2), Ct);

        Assert.Equal([EntityPath.Queue("a")], diff.Added);
        Assert.False(Assert.Single(await _cache.LoadAsync(_profile, Ct)).IsRemoved);
    }

    [Fact]
    public async Task Queue_and_topic_with_the_same_name_are_separate_rows()
    {
        await _cache.ReconcileAsync(_profile, [E.Queue("same"), E.Topic("same")], _ => true, _t0, Ct);

        Assert.Equal(2, (await _cache.LoadAsync(_profile, Ct)).Count);
    }

    [Fact]
    public async Task Upsert_and_mark_removed_apply_immediately()
    {
        await _cache.UpsertAsync(_profile, E.Queue("new"), _t0, Ct);
        await _cache.MarkRemovedAsync(_profile, EntityPath.Queue("new"), _t0.AddSeconds(5), Ct);

        Assert.True(Assert.Single(await _cache.LoadAsync(_profile, Ct)).IsRemoved);

        await _cache.ClearAsync(_profile, Ct);
        Assert.Empty(await _cache.LoadAsync(_profile, Ct));
    }

    [Fact]
    public async Task Sync_service_lists_subscriptions_for_every_topic()
    {
        var manager = new FakeEntityManager([E.Topic("t1"), E.Topic("t2"), E.Queue("q"), E.Sub("t1", "a"), E.Sub("t2", "b")]);
        var sync = new EntitySyncService(_cache, TimeProvider.System);

        var outcome = await sync.SyncAsync(_profile, manager, Ct);

        Assert.Equal(5, outcome.Entities.Count);
        Assert.Equal(5, outcome.Diff.Added.Count);
        Assert.Empty(outcome.FailedTopics);
    }
}
