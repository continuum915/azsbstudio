using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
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

        var outcome = await sync.SyncAsync(_profile, manager, cancellationToken: Ct);

        Assert.Equal(5, outcome.Entities.Count);
        Assert.Equal(5, outcome.Diff.Added.Count);
        Assert.Empty(outcome.FailedTopics);
    }

    private static EntityDescriptor SubWithRule(string topic, string name, string sql) => EntityDescriptor.From(
        EntityPath.SubscriptionPath(topic, name),
        new SubscriptionSettings { MaxDeliveryCount = 7, Rules = [new RuleSettings("only", new FilterSettings(FilterKind.Sql) { SqlExpression = sql })] });

    [Fact]
    public async Task Sync_fetches_each_subscriptions_rules_and_stores_them_with_it()
    {
        var a = SubWithRule("t1", "a", "kind = 'a'");
        var b = SubWithRule("t2", "b", "kind = 'b'");
        var manager = new FakeEntityManager([E.Topic("t1"), E.Topic("t2"), E.Queue("q"), a, b]);
        var sync = new EntitySyncService(_cache, TimeProvider.System);

        var outcome = await sync.SyncAsync(_profile, manager, cancellationToken: Ct);

        Assert.Equal(2, manager.RuleCalls);
        Assert.Equal(a.SettingsJson, outcome.Entities.Single(e => e.Path == a.Path).Descriptor.SettingsJson);
        Assert.Equal(b.SettingsJson, outcome.Entities.Single(e => e.Path == b.Path).Descriptor.SettingsJson);
        Assert.Equal(new SyncStats(1, 2, 2, 4, outcome.Stats.ListElapsed, outcome.Stats.Elapsed), outcome.Stats);

        // Same settings next time: nothing reported as changed.
        var again = await sync.SyncAsync(_profile, manager, cancellationToken: Ct);
        Assert.Empty(again.Diff.Changed);
        Assert.Empty(again.Diff.Added);
    }

    [Fact]
    public async Task Sync_keeps_subscriptions_of_a_topic_whose_listing_failed()
    {
        var manager = new FakeEntityManager([E.Topic("t1"), E.Topic("t2"), E.Sub("t1", "a"), E.Sub("t2", "b")]);
        var sync = new EntitySyncService(_cache, TimeProvider.System);
        await sync.SyncAsync(_profile, manager, cancellationToken: Ct);

        manager.FailingTopics.Add("t2");
        var outcome = await sync.SyncAsync(_profile, manager, cancellationToken: Ct);

        Assert.Equal(["t2"], outcome.FailedTopics);
        Assert.Empty(outcome.Diff.Removed);
        Assert.Contains(outcome.Entities, e => e.Path == EntityPath.SubscriptionPath("t2", "b") && !e.IsRemoved);
    }

    [Fact]
    public async Task Sync_reports_partial_results_over_the_cache_without_removing_anything()
    {
        var manager = new FakeEntityManager([E.Queue("old"), E.Topic("t1"), E.Sub("t1", "a")]);
        var sync = new EntitySyncService(_cache, TimeProvider.System);
        await sync.SyncAsync(_profile, manager, cancellationToken: Ct);

        manager.All.RemoveAll(e => e.Path == EntityPath.Queue("old"));
        manager.All.Add(E.Queue("new"));
        var reports = new List<IReadOnlyList<CachedEntity>>();
        var outcome = await sync.SyncAsync(_profile, manager, new SyncProgress(reports), cancellationToken: Ct);

        Assert.NotEmpty(reports);
        Assert.All(reports, r => Assert.Contains(r, e => e.Path == EntityPath.Queue("old") && !e.IsRemoved));
        Assert.Contains(reports[^1], e => e.Path == EntityPath.Queue("new"));
        Assert.True(outcome.Entities.Single(e => e.Path == EntityPath.Queue("old")).IsRemoved);
    }

    [Fact]
    public async Task Batch_counts_report_each_failure_on_its_own_entity()
    {
        var ok = EntityPath.Queue("ok");
        var bad = EntityPath.Queue("bad");

        var results = await RuntimeCountsBatch.EachAsync(
            (p, _) => p == bad ? throw new InvalidOperationException("boom") : Task.FromResult(new EntityRuntimeCounts(1, 2, 3, 4, _t0)),
            [ok, bad],
            2,
            Ct);

        Assert.Equal([ok, bad], results.Select(r => r.Path));
        Assert.Equal(1, results[0].Counts!.Active);
        Assert.Equal("boom", results[1].Error!.Message);
    }

    /// <summary>Records reports synchronously (Progress&lt;T&gt; would post them later).</summary>
    private sealed class SyncProgress(List<IReadOnlyList<CachedEntity>> reports) : IProgress<IReadOnlyList<CachedEntity>>
    {
        public void Report(IReadOnlyList<CachedEntity> value)
        {
            lock (reports)
            {
                reports.Add(value);
            }
        }
    }
}
