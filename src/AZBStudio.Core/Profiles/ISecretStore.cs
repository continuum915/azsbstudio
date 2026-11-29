namespace AZBStudio.Core.Profiles;

/// <summary>
/// OS secret store (Windows Credential Manager, macOS Keychain, libsecret on Linux).
/// Keys and connection strings go here, never into the profile JSON.
/// </summary>
public interface ISecretStore
{
    Task<string?> GetAsync(string key, CancellationToken cancellationToken = default);

    Task SetAsync(string key, string secret, CancellationToken cancellationToken = default);

    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}
