namespace AZBStudio.Core.Entities;

/// <summary>
/// An entity as listed by <see cref="Services.IEntityManager"/> and kept in the entity cache.
/// Settings are carried as provider-neutral JSON so the cache can store them as-is and
/// "Recreate" can rebuild the entity later.
/// </summary>
public sealed record EntityDescriptor(EntityPath Path, string SettingsJson)
{
    private EntitySettings? _settings;
    private bool _parsed;

    /// <summary>The parsed settings, or null when the JSON isn't provider-neutral settings.</summary>
    public EntitySettings? Settings
    {
        get
        {
            if (!_parsed)
            {
                _settings = EntitySettings.FromJson(SettingsJson);
                _parsed = true;
            }

            return _settings;
        }
    }

    public static EntityDescriptor From(EntityPath path, EntitySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new EntityDescriptor(path, settings.ToJson());
    }

    public bool Equals(EntityDescriptor? other) =>
        other is not null && Path == other.Path && string.Equals(SettingsJson, other.SettingsJson, StringComparison.Ordinal);

    public override int GetHashCode() => HashCode.Combine(Path, SettingsJson);
}

/// <summary>Live message counts, fetched only for rows that are on screen.</summary>
public sealed record EntityRuntimeCounts(
    long Active,
    long DeadLetter,
    long Scheduled,
    long TransferDeadLetter,
    DateTimeOffset FetchedAt);

/// <summary>A row in the per-profile entity cache.</summary>
/// <param name="Hidden">Removed and already seen greyed out by the user, so it no longer shows in the tree.</param>
public sealed record CachedEntity(
    EntityDescriptor Descriptor,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    DateTimeOffset? RemovedAt,
    bool Hidden = false)
{
    public EntityPath Path => Descriptor.Path;

    public bool IsRemoved => RemovedAt is not null;
}
