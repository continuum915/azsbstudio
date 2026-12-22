using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Services;

/// <summary>
/// List, get, create, update and delete for queues, topics, subscriptions and rules.
/// One implementation wraps the Azure administration client; the emulator one uses the
/// same admin API (emulator 2.0+) and falls back to editing Config.json on older versions.
/// </summary>
public interface IEntityManager
{
    /// <summary>
    /// The namespace's name and pricing tier, or null when it can't say (the emulator). Any SAS right is enough on
    /// Azure, so this also tells a key with few rights from a wrong key.
    /// </summary>
    Task<NamespaceInfo?> GetNamespaceAsync(CancellationToken cancellationToken = default) => Task.FromResult<NamespaceInfo?>(null);

    /// <summary>Pages through the queues.</summary>
    IAsyncEnumerable<EntityDescriptor> ListQueuesAsync(CancellationToken cancellationToken = default);

    /// <summary>Pages through the topics.</summary>
    IAsyncEnumerable<EntityDescriptor> ListTopicsAsync(CancellationToken cancellationToken = default);

    /// <summary>Pages through queues, then topics (names-first loading). Subscriptions load on demand.</summary>
    async IAsyncEnumerable<EntityDescriptor> ListQueuesAndTopicsAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var queue in ListQueuesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return queue;
        }

        await foreach (var topic in ListTopicsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return topic;
        }
    }

    /// <summary>
    /// Pages through a topic's subscriptions. With <paramref name="includeRules"/> false the settings
    /// carry no rules, and the caller fetches them with <see cref="GetRulesAsync"/> (so it can do that in parallel).
    /// </summary>
    IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(string topic, bool includeRules, CancellationToken cancellationToken = default);

    /// <summary>Pages through a topic's subscriptions, each with its rules.</summary>
    IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(string topic, CancellationToken cancellationToken = default) =>
        ListSubscriptionsAsync(topic, includeRules: true, cancellationToken);

    /// <summary>A subscription's rules, as they appear in its <see cref="SubscriptionSettings.Rules"/>.</summary>
    Task<IReadOnlyList<RuleSettings>> GetRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default);

    IAsyncEnumerable<EntityDescriptor> ListRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default);

    /// <summary>Returns null when the entity does not exist.</summary>
    Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default);

    Task<EntityRuntimeCounts> GetRuntimeCountsAsync(EntityPath path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Counts for many entities at once, in the order asked, each with its own error. By default this
    /// fetches them one by one, a few at a time; Azure lists them in pages of 100 instead.
    /// </summary>
    Task<IReadOnlyList<RuntimeCountsResult>> GetRuntimeCountsAsync(IReadOnlyCollection<EntityPath> paths, CancellationToken cancellationToken = default) =>
        RuntimeCountsBatch.EachAsync(GetRuntimeCountsAsync, paths, RuntimeCountsBatch.DefaultParallelism, cancellationToken);

    Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default);

    Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default);

    Task DeleteAsync(EntityPath path, CancellationToken cancellationToken = default);
}
