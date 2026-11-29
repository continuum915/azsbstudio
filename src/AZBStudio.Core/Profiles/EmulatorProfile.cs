using System.Text.Json.Serialization;

namespace AZBStudio.Core.Profiles;

/// <summary>
/// The local Service Bus emulator. The SAS key is kept in the secret store.
/// </summary>
public sealed record EmulatorProfile : ConnectionProfile
{
    public const string DefaultHost = "localhost";
    public const int DefaultManagementPort = 5300;
    public const string DefaultSasKeyName = "RootManageSharedAccessKey";

    public string Host { get; init; } = DefaultHost;

    /// <summary>Port of the emulator's administration endpoint (emulator 2.0+).</summary>
    public int ManagementPort { get; init; } = DefaultManagementPort;

    public string SasKeyName { get; init; } = DefaultSasKeyName;

    /// <summary>Path to the emulator's Config.json, used for "Save to Config.json" and the pre-2.0 fallback.</summary>
    public string? ConfigJsonPath { get; init; }

    /// <summary>Podman or Docker container name, used to restart or reset the emulator.</summary>
    public string? ContainerName { get; init; }

    [JsonIgnore]
    public override ProfileKind Kind => ProfileKind.Emulator;

    // The emulator is a local sandbox, so it is never read-only.
    [JsonIgnore]
    public override bool IsReadOnly => false;
}
