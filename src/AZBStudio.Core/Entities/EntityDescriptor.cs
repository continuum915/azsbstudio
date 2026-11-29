namespace AZBStudio.Core.Entities;

/// <summary>
/// An entity as listed by <see cref="Services.IEntityManager"/> and kept in the entity cache.
/// Settings are carried as provider-neutral JSON so the cache can store them as-is and
/// "Recreate" can rebuild the entity later.
/// </summary>
public sealed record EntityDescriptor(EntityPath Path, string SettingsJson);

/// <summary>Live message counts, fetched only for rows that are on screen.</summary>
public sealed record EntityRuntimeCounts(
    long Active,
    long DeadLetter,
    long Scheduled,
    long TransferDeadLetter,
    DateTimeOffset FetchedAt);

/// <summary>A row in the per-profile entity cache.</summary>
public sealed record CachedEntity(
    EntityDescriptor Descriptor,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    DateTimeOffset? RemovedAt)
{
    public bool IsRemoved => RemovedAt is not null;
}
