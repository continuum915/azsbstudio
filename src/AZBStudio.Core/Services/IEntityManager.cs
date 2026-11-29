using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Services;

/// <summary>
/// List, get, create, update and delete for queues, topics, subscriptions and rules.
/// One implementation wraps the Azure administration client; the emulator one uses the
/// same admin API (emulator 2.0+) and falls back to editing Config.json on older versions.
/// </summary>
public interface IEntityManager
{
    /// <summary>Pages through queues and topics only (names-first loading). Subscriptions load on demand.</summary>
    IAsyncEnumerable<EntityDescriptor> ListQueuesAndTopicsAsync(CancellationToken cancellationToken = default);

    IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(string topic, CancellationToken cancellationToken = default);

    IAsyncEnumerable<EntityDescriptor> ListRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default);

    /// <summary>Returns null when the entity does not exist.</summary>
    Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default);

    Task<EntityRuntimeCounts> GetRuntimeCountsAsync(EntityPath path, CancellationToken cancellationToken = default);

    Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default);

    Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default);

    Task DeleteAsync(EntityPath path, CancellationToken cancellationToken = default);
}
