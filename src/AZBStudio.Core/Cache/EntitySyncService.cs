using System.Diagnostics;
using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;

namespace AZBStudio.Core.Cache;

/// <summary>Result of a background sync: the cache contents afterwards and what changed.</summary>
public sealed record SyncOutcome(IReadOnlyList<CachedEntity> Entities, EntityCacheDiff Diff, IReadOnlyList<string> FailedTopics, SyncStats Stats, Exception? TopicError = null);

/// <summary>
/// Result of refreshing one entity: the cache contents afterwards, what changed, and which paths the refresh
/// looked at (the diff says nothing about paths outside <see cref="Scope"/>).
/// </summary>
public sealed record EntityRefreshOutcome(IReadOnlyList<CachedEntity> Entities, EntityCacheDiff Diff, Func<EntityPath, bool> Scope, bool Exists);

/// <summary>Everything a namespace listed, with rules in their subscriptions, and the topics whose subscriptions couldn't be read.</summary>
public sealed record NamespaceListing(IReadOnlyList<EntityDescriptor> Entities, IReadOnlyList<string> FailedTopics);

/// <summary>How long a sync took and what it found.</summary>
/// <param name="ListElapsed">Time until every queue and topic was listed.</param>
/// <param name="Requests">Subscription listings plus rule fetches (queue and topic pages are not counted).</param>
public sealed record SyncStats(int Queues, int Topics, int Subscriptions, int Requests, TimeSpan ListElapsed, TimeSpan Elapsed)
{
    public string Describe() =>
        $"{Queues:N0} queues, {Topics:N0} topics, {Subscriptions:N0} subscriptions in {Elapsed.TotalSeconds:0.0} s "
        + $"(queues and topics {ListElapsed.TotalSeconds:0.0} s, then {Requests:N0} subscription and rule requests)";
}

/// <summary>
/// Pages through the namespace and reconciles the per-profile cache. Queues and topics are listed
/// side by side; each topic's subscriptions start loading as soon as the topic is listed, and every
/// subscription's rules are fetched in parallel, all under one limit on requests in flight. Routing,
/// search and the routing map read subscription settings (with rules) from the cache.
/// </summary>
public sealed class EntitySyncService(IEntityCache cache, TimeProvider time)
{
    public static readonly TimeSpan RemovedRetention = TimeSpan.FromDays(7);

    /// <summary>Subscription listings and rule fetches in flight at once, across all topics.</summary>
    public const int RequestConcurrency = 16;

    /// <summary>Partial results are reported at most this often.</summary>
    public static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(400);

    /// <param name="progress">
    /// Receives the cached entities overlaid with everything listed so far (nothing is removed until the
    /// sync finishes), so the tree can fill in while subscriptions are still loading.
    /// </param>
    /// <param name="includeTopics">False on the Basic tier, which has no topics to list.</param>
    public async Task<SyncOutcome> SyncAsync(
        Guid profileId,
        IEntityManager entities,
        IProgress<IReadOnlyList<CachedEntity>>? progress = null,
        bool includeTopics = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var clock = Stopwatch.StartNew();

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = stop.Token;
        using var run = new Run(entities, progress, clock, time, token);
        if (progress is not null)
        {
            run.Cached = await cache.LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        }

        var listElapsed = await run.ListAllAsync(includeTopics, stop).ConfigureAwait(false);
        var now = time.GetUtcNow();

        // Subscriptions of a topic whose listing failed are out of scope, so they aren't marked removed.
        var topicNames = run.Topics.ToHashSet(StringComparer.Ordinal);
        bool InScope(EntityPath p) => p.Kind switch
        {
            EntityKind.Queue or EntityKind.Topic => true,
            EntityKind.Subscription => run.SyncedTopics.Contains(p.Topic!) || !topicNames.Contains(p.Topic!),
            _ => false,
        };

        var diff = await cache.ReconcileAsync(profileId, run.Found, InScope, now, cancellationToken).ConfigureAwait(false);
        await cache.PurgeRemovedAsync(profileId, now - RemovedRetention, cancellationToken).ConfigureAwait(false);
        var all = await cache.LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        var stats = new SyncStats(
            run.Found.Count(e => e.Path.Kind == EntityKind.Queue),
            run.Topics.Count,
            run.Found.Count(e => e.Path.Kind == EntityKind.Subscription),
            run.Requests,
            listElapsed,
            clock.Elapsed);
        AppLog.Info($"Sync: {stats.Describe()}");
        return new SyncOutcome(all, diff, run.FailedTopics, stats, run.TopicError);
    }

    /// <summary>Reads the whole namespace the way a sync does, without touching any cache.</summary>
    /// <param name="progress">Receives how many entities have been listed so far.</param>
    public static async Task<NamespaceListing> ListAsync(
        IEntityManager entities, bool includeTopics = true, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var run = new Run(entities, progress is null ? null : new CountProgress(progress), Stopwatch.StartNew(), TimeProvider.System, stop.Token);
        await run.ListAllAsync(includeTopics, stop).ConfigureAwait(false);
        return new NamespaceListing(run.Found, run.FailedTopics);
    }

    private sealed class CountProgress(IProgress<int> inner) : IProgress<IReadOnlyList<CachedEntity>>
    {
        public void Report(IReadOnlyList<CachedEntity> value) => inner.Report(value.Count);
    }

    /// <summary>
    /// Re-reads one queue, topic or subscription and reconciles just that part of the cache. A topic brings its
    /// subscriptions (with their rules), so ones added or deleted elsewhere show up; the rest of the tree is left
    /// alone. An entity is marked removed only when the namespace says it doesn't exist (a null from
    /// <see cref="IEntityManager.GetAsync"/>): any other failure throws and changes nothing. When a deleted topic
    /// is refreshed, its subscriptions are marked removed with it.
    /// </summary>
    /// <param name="isCurrent">
    /// Checked just before the cache is written; returning false (a full sync started meanwhile) discards the
    /// refresh and the method returns null.
    /// </param>
    public async Task<EntityRefreshOutcome?> SyncOneAsync(
        Guid profileId,
        IEntityManager entities,
        EntityPath path,
        Func<bool>? isCurrent = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);
        if (path.Kind is not (EntityKind.Queue or EntityKind.Topic or EntityKind.Subscription))
        {
            throw new ArgumentException($"{path.Kind} entities are refreshed with their subscription.", nameof(path));
        }

        var entity = await entities.GetAsync(path, cancellationToken).ConfigureAwait(false);
        var current = new List<EntityDescriptor>();
        if (entity is not null)
        {
            current.Add(entity);
        }

        Func<EntityPath, bool> scope = p => p == path;
        if (path.Kind == EntityKind.Topic)
        {
            // Rules live inside their subscription's settings, so only subscriptions are in scope.
            var topic = path.Name;
            scope = p => p == path || (p.Kind == EntityKind.Subscription && string.Equals(p.Topic, topic, StringComparison.Ordinal));
            if (entity is not null)
            {
                current.AddRange(await ListSubscriptionsWithRulesAsync(entities, topic, cancellationToken).ConfigureAwait(false));
            }
        }

        if (isCurrent is not null && !isCurrent())
        {
            return null;
        }

        var diff = await cache.ReconcileAsync(profileId, current, scope, time.GetUtcNow(), cancellationToken).ConfigureAwait(false);
        var all = await cache.LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        return new EntityRefreshOutcome(all, diff, scope, entity is not null);
    }

    /// <summary>A topic's subscriptions, each with its rules fetched in parallel (as a full sync does).</summary>
    private static async Task<EntityDescriptor[]> ListSubscriptionsWithRulesAsync(IEntityManager entities, string topic, CancellationToken cancellationToken)
    {
        var subs = new List<EntityDescriptor>();
        await foreach (var sub in entities.ListSubscriptionsAsync(topic, includeRules: false, cancellationToken).ConfigureAwait(false))
        {
            subs.Add(sub);
        }

        using var gate = new SemaphoreSlim(RequestConcurrency);
        return await Task.WhenAll(subs.Select(async sub =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var rules = await entities.GetRulesAsync(topic, sub.Path.Name, cancellationToken).ConfigureAwait(false);
                return sub.Settings is SubscriptionSettings settings ? EntityDescriptor.From(sub.Path, settings with { Rules = rules }) : sub;
            }
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <summary>State for one sync. Lists are guarded by <see cref="_lock"/>.</summary>
    private sealed class Run(
        IEntityManager entities,
        IProgress<IReadOnlyList<CachedEntity>>? progress,
        Stopwatch clock,
        TimeProvider time,
        CancellationToken token) : IDisposable
    {
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _gate = new(RequestConcurrency);
        private TimeSpan? _lastReport;
        private int _reportedCount = -1;
        private int _requests;

        public IReadOnlyList<CachedEntity> Cached { get; set; } = [];

        public List<EntityDescriptor> Found { get; } = [];

        public List<string> Topics { get; } = [];

        public List<Task> TopicTasks { get; } = [];

        public HashSet<string> SyncedTopics { get; } = new(StringComparer.Ordinal);

        public List<string> FailedTopics { get; } = [];

        /// <summary>Why the first of <see cref="FailedTopics"/> failed.</summary>
        public Exception? TopicError { get; private set; }

        public int Requests => _requests;

        /// <summary>Lists everything into <see cref="Found"/>. Returns how long the queues and topics alone took.</summary>
        /// <param name="stop">The source of this run's token, cancelled when listing fails so nothing keeps running.</param>
        public async Task<TimeSpan> ListAllAsync(bool includeTopics, CancellationTokenSource stop)
        {
            try
            {
                var queues = Task.Run(ListQueuesAsync, token);
                var topics = includeTopics ? Task.Run(ListTopicsAsync, token) : Task.CompletedTask;
                await Task.WhenAll(queues, topics).ConfigureAwait(false);
                var elapsed = clock.Elapsed;
                Report(force: true);
                await Task.WhenAll(TopicTasks).ConfigureAwait(false);
                return elapsed;
            }
            catch
            {
                // Listing queues or topics failed: stop the subscription work still running.
                await stop.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }

        private async Task ListQueuesAsync()
        {
            await foreach (var queue in entities.ListQueuesAsync(token).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    Found.Add(queue);
                }

                Report();
            }
        }

        private async Task ListTopicsAsync()
        {
            await foreach (var topic in entities.ListTopicsAsync(token).ConfigureAwait(false))
            {
                lock (_lock)
                {
                    Found.Add(topic);
                    Topics.Add(topic.Path.Name);
                    TopicTasks.Add(Task.Run(() => SyncTopicAsync(topic.Path.Name), token));
                }

                Report();
            }
        }

        private async Task SyncTopicAsync(string topic)
        {
            try
            {
                var subs = new List<EntityDescriptor>();
                await _gate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    Interlocked.Increment(ref _requests);
                    await foreach (var sub in entities.ListSubscriptionsAsync(topic, includeRules: false, token).ConfigureAwait(false))
                    {
                        subs.Add(sub);
                    }
                }
                finally
                {
                    _gate.Release();
                }

                var withRules = await Task.WhenAll(subs.Select(WithRulesAsync)).ConfigureAwait(false);
                lock (_lock)
                {
                    Found.AddRange(withRules);
                    SyncedTopics.Add(topic);
                }

                Report();
            }
#pragma warning disable CA1031 // One topic failing must not lose the rest of the sync.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (_lock)
                {
                    FailedTopics.Add(topic);
                    TopicError ??= ex;
                }

                AppLog.Failure($"Listing the subscriptions of {topic} failed", ex);
            }
#pragma warning restore CA1031
        }

        /// <summary>Rules travel with their subscription, so routing and search work from the cache alone.</summary>
        private async Task<EntityDescriptor> WithRulesAsync(EntityDescriptor sub)
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                Interlocked.Increment(ref _requests);
                var rules = await entities.GetRulesAsync(sub.Path.Topic!, sub.Path.Name, token).ConfigureAwait(false);
                return sub.Settings is SubscriptionSettings settings
                    ? EntityDescriptor.From(sub.Path, settings with { Rules = rules })
                    : sub;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Reports the cache overlaid with what has been listed so far, at most every <see cref="ProgressInterval"/>.</summary>
        public void Report(bool force = false)
        {
            if (progress is null)
            {
                return;
            }

            EntityDescriptor[] found;
            lock (_lock)
            {
                var elapsed = clock.Elapsed;
                if (Found.Count == _reportedCount || (!force && _lastReport is { } last && elapsed - last < ProgressInterval))
                {
                    return;
                }

                _lastReport = elapsed;
                _reportedCount = Found.Count;
                found = [.. Found];
            }

            progress.Report(Overlay(Cached, found, time.GetUtcNow()));
        }

        public void Dispose() => _gate.Dispose();
    }

    internal static List<CachedEntity> Overlay(IReadOnlyList<CachedEntity> cached, IReadOnlyList<EntityDescriptor> found, DateTimeOffset now)
    {
        var byPath = new Dictionary<EntityPath, CachedEntity>(cached.Count);
        foreach (var entity in cached)
        {
            byPath[entity.Path] = entity;
        }

        foreach (var descriptor in found)
        {
            byPath[descriptor.Path] = byPath.TryGetValue(descriptor.Path, out var old)
                ? old with { Descriptor = descriptor, LastSeen = now, RemovedAt = null, Hidden = false }
                : new CachedEntity(descriptor, now, now, null);
        }

        return [.. byPath.Values];
    }
}
