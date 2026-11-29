using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;

namespace AZBStudio.Core.Cache;

/// <summary>Result of a background sync: the cache contents afterwards and what changed.</summary>
public sealed record SyncOutcome(IReadOnlyList<CachedEntity> Entities, EntityCacheDiff Diff, IReadOnlyList<string> FailedTopics);

/// <summary>
/// Pages through the namespace and reconciles the per-profile cache. Queues and topics come first;
/// then subscriptions (with their rules) for every topic, a few topics at a time, because routing,
/// search and the routing map all read subscription settings from the cache.
/// </summary>
public sealed class EntitySyncService(IEntityCache cache, TimeProvider time)
{
    public static readonly TimeSpan RemovedRetention = TimeSpan.FromDays(7);

    private const int TopicConcurrency = 4;

    public async Task<SyncOutcome> SyncAsync(Guid profileId, IEntityManager entities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entities);

        var found = new List<EntityDescriptor>();
        await foreach (var entity in entities.ListQueuesAndTopicsAsync(cancellationToken).ConfigureAwait(false))
        {
            found.Add(entity);
        }

        var topics = found.Where(e => e.Path.Kind == EntityKind.Topic).Select(e => e.Path.Name).ToList();
        var syncedTopics = new HashSet<string>(StringComparer.Ordinal);
        var failedTopics = new List<string>();
        var subscriptions = new List<EntityDescriptor>();
        using var gate = new SemaphoreSlim(TopicConcurrency);

        await Task.WhenAll(topics.Select(async topic =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var subs = new List<EntityDescriptor>();
                await foreach (var sub in entities.ListSubscriptionsAsync(topic, cancellationToken).ConfigureAwait(false))
                {
                    subs.Add(sub);
                }

                lock (subscriptions)
                {
                    subscriptions.AddRange(subs);
                    syncedTopics.Add(topic);
                }
            }
#pragma warning disable CA1031 // One topic failing must not lose the rest of the sync.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (subscriptions)
                {
                    failedTopics.Add(topic);
                }
            }
#pragma warning restore CA1031
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);

        found.AddRange(subscriptions);
        var now = time.GetUtcNow();

        // Subscriptions of a topic whose listing failed are out of scope, so they aren't marked removed.
        bool InScope(EntityPath p) => p.Kind switch
        {
            EntityKind.Queue or EntityKind.Topic => true,
            EntityKind.Subscription => syncedTopics.Contains(p.Topic!) || !topics.Contains(p.Topic!),
            _ => false,
        };

        var diff = await cache.ReconcileAsync(profileId, found, InScope, now, cancellationToken).ConfigureAwait(false);
        await cache.PurgeRemovedAsync(profileId, now - RemovedRetention, cancellationToken).ConfigureAwait(false);
        var all = await cache.LoadAsync(profileId, cancellationToken).ConfigureAwait(false);
        return new SyncOutcome(all, diff, failedTopics);
    }
}
