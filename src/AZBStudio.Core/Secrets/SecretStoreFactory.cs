namespace AZBStudio.Core.Secrets;

/// <summary>Picks the OS secret store for the current platform.</summary>
public static class SecretStoreFactory
{
    /// <summary>
    /// Returns the platform store, or an in-memory store with <paramref name="warning"/> set when the
    /// platform has none (Linux without libsecret-tools).
    /// </summary>
    public static ISecretStore Create(out string? warning)
    {
        warning = null;
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialSecretStore();
        }

        if (OperatingSystem.IsMacOS())
        {
            return new MacKeychainSecretStore();
        }

        if (OperatingSystem.IsLinux() && LibSecretStore.IsAvailable)
        {
            return new LibSecretStore();
        }

        warning = "No OS secret store found (install libsecret-tools). Keys are kept only until AZBStudio closes.";
        return new InMemorySecretStore();
    }
}
