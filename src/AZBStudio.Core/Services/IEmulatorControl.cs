using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Services;

/// <summary>Emulator-only operations: health, container restart, Config.json persistence and reset.</summary>
public interface IEmulatorControl
{
    /// <summary>True when the emulator answers the admin API on its management port (emulator 2.0+).</summary>
    Task<bool> SupportsAdminApiAsync(EmulatorProfile profile, CancellationToken cancellationToken = default);

    Task<bool> IsHealthyAsync(EmulatorProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Restarts the emulator container. Callers should trigger a cache sync afterwards.</summary>
    Task RestartAsync(EmulatorProfile profile, CancellationToken cancellationToken = default);

    /// <summary>Writes the given entities to Config.json so they survive a container restart.</summary>
    Task SaveToConfigAsync(EmulatorProfile profile, IReadOnlyCollection<EntityDescriptor> entities, CancellationToken cancellationToken = default);

    /// <summary>Restores Config.json from the saved baseline and restarts the container.</summary>
    Task ResetAsync(EmulatorProfile profile, CancellationToken cancellationToken = default);
}
