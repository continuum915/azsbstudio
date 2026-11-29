using System.Text.Json.Serialization;

namespace AZBStudio.Core.Profiles;

/// <summary>
/// A saved connection. Profiles are persisted as JSON in the user's app-data folder.
/// Secrets (SAS keys, connection strings) are never stored on the profile itself;
/// they live in the OS secret store under <see cref="SecretKey"/>.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(EmulatorProfile), "emulator")]
[JsonDerivedType(typeof(AzureProfile), "azure")]
public abstract record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Name { get; init; }

    /// <summary>Optional colour for the profile badge, e.g. "#D13438" for production.</summary>
    public string? BadgeColor { get; init; }

    /// <summary>How often the entity cache reconciles in the background. Off by default.</summary>
    public AutoRefreshInterval AutoRefresh { get; init; } = AutoRefreshInterval.Off;

    /// <summary>Key under which this profile's secret is kept in the OS secret store.</summary>
    [JsonIgnore]
    public string SecretKey => $"azbstudio/profile/{Id:N}";

    [JsonIgnore]
    public abstract ProfileKind Kind { get; }

    /// <summary>When true, every destructive or mutating action is disabled.</summary>
    [JsonIgnore]
    public abstract bool IsReadOnly { get; }
}

public enum ProfileKind
{
    Emulator,
    Azure,
}

public enum AutoRefreshInterval
{
    Off = 0,
    OneMinute = 1,
    FiveMinutes = 5,
    FifteenMinutes = 15,
}
