using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Services;

/// <summary>
/// Per-profile entity cache (SQLite). Shown instantly on connect, then reconciled in the
/// background. Holds paths, settings and seen/removed timestamps; never counts, messages or secrets.
/// </summary>
public interface IEntityCache
{
    Task<IReadOnlyList<CachedEntity>> LoadAsync(Guid profileId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Applies a sync result: inserts new rows, updates changed settings, and stamps removed-at on rows
    /// that are missing from <paramref name="current"/>. Only rows for which <paramref name="inScope"/>
    /// returns true can be marked removed, so a partial sync never deletes what it didn't look at.
    /// Removed rows that were already marked seen become hidden.
    /// </summary>
    Task<EntityCacheDiff> ReconcileAsync(
        Guid profileId,
        IReadOnlyCollection<EntityDescriptor> current,
        Func<EntityPath, bool> inScope,
        DateTimeOffset syncedAt,
        CancellationToken cancellationToken = default);

    /// <summary>Writes one entity straight away after an in-app create or edit (clears any removed mark).</summary>
    Task UpsertAsync(Guid profileId, EntityDescriptor entity, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>Marks an entity removed after an in-app delete or a "not found" error.</summary>
    Task MarkRemovedAsync(Guid profileId, EntityPath path, DateTimeOffset removedAt, CancellationToken cancellationToken = default);

    /// <summary>Deletes an entity's row outright, leaving no removed mark (one the user had added by name).</summary>
    Task ForgetAsync(Guid profileId, EntityPath path, CancellationToken cancellationToken = default);

    /// <summary>Records that the user has seen these removed entities, so the next sync hides them.</summary>
    Task MarkSeenAsync(Guid profileId, IReadOnlyCollection<EntityPath> paths, CancellationToken cancellationToken = default);

    /// <summary>Drops removed rows whose removed-at is older than <paramref name="olderThan"/>.</summary>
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
