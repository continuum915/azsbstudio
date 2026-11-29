using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Services;

/// <summary>
/// Per-profile entity cache (SQLite). Shown instantly on connect, then reconciled in the
/// background. Holds names, settings and seen/removed timestamps; never counts, messages or secrets.
/// </summary>
public interface IEntityCache
{
    Task<IReadOnlyList<CachedEntity>> LoadAsync(Guid profileId, CancellationToken cancellationToken = default);

    /// <summary>Applies a full sync result: inserts new rows, updates settings, stamps removed-at on missing rows.</summary>
    Task<EntityCacheDiff> ReconcileAsync(
        Guid profileId,
        IReadOnlyCollection<EntityDescriptor> current,
        DateTimeOffset syncedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Writes one entity straight away after an in-app create or edit.</summary>
    Task UpsertAsync(Guid profileId, EntityDescriptor entity, CancellationToken cancellationToken = default);

    /// <summary>Marks an entity removed after an in-app delete or a "not found" error.</summary>
    Task MarkRemovedAsync(Guid profileId, EntityPath path, DateTimeOffset removedAt, CancellationToken cancellationToken = default);

    /// <summary>Entities removed within the window, for the "Recently removed" filter.</summary>
    Task<IReadOnlyList<CachedEntity>> GetRecentlyRemovedAsync(Guid profileId, TimeSpan window, CancellationToken cancellationToken = default);

    /// <summary>Drops removed rows older than <paramref name="olderThan"/>.</summary>
    Task PurgeRemovedAsync(Guid profileId, DateTimeOffset olderThan, CancellationToken cancellationToken = default);

    Task ClearAsync(Guid profileId, CancellationToken cancellationToken = default);
}

public sealed record EntityCacheDiff(
    IReadOnlyList<EntityPath> Added,
    IReadOnlyList<EntityPath> Changed,
    IReadOnlyList<EntityPath> Removed)
{
    public static EntityCacheDiff Empty { get; } = new([], [], []);

    public bool IsEmpty => Added.Count == 0 && Changed.Count == 0 && Removed.Count == 0;
}
