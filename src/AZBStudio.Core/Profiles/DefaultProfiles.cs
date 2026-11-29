using AZBStudio.Core.Secrets;
namespace AZBStudio.Core.Profiles;

/// <summary>First-run defaults, so a fresh install can talk to a local emulator straight away.</summary>
public static class DefaultProfiles
{
    /// <summary>The emulator's documented default SAS key. It is public and only works locally.</summary>
    public const string EmulatorDefaultSasKey = "SAS_KEY_VALUE";

    public static EmulatorProfile LocalEmulator() => new()
    {
        Name = "Local emulator",
        ContainerName = "servicebus-emulator",
    };

    /// <summary>
    /// Adds a local emulator profile when none exist, and gives emulator profiles without a saved
    /// key the emulator's default key.
    /// </summary>
    public static async Task EnsureAsync(IProfileStore profiles, ISecretStore secrets, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(secrets);

        var existing = await profiles.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (existing.Count == 0)
        {
            existing = [LocalEmulator()];
            await profiles.SaveAsync(existing, cancellationToken).ConfigureAwait(false);
        }

        foreach (var emulator in existing.OfType<EmulatorProfile>())
        {
            if (await secrets.GetAsync(emulator.SecretKey, cancellationToken).ConfigureAwait(false) is null)
            {
                await secrets.SetAsync(emulator.SecretKey, EmulatorDefaultSasKey, cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
