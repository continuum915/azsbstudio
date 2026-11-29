using System.Runtime.Versioning;

namespace AZBStudio.Core.Secrets;

/// <summary>Linux Secret Service (GNOME Keyring, KWallet) through <c>secret-tool</c> from libsecret-tools.</summary>
[SupportedOSPlatform("linux")]
public sealed class LibSecretStore : ISecretStore
{
    private const string Attribute = "azbstudio";

    public static bool IsAvailable => ProcessRunner.IsOnPath("secret-tool");

    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var (exit, stdout, _) = await ProcessRunner.RunAsync(
            "secret-tool", ["lookup", Attribute, key], null, cancellationToken).ConfigureAwait(false);
        return exit == 0 ? stdout : null;
    }

    public async Task SetAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        var (exit, _, stderr) = await ProcessRunner.RunAsync(
            "secret-tool", ["store", $"--label=AZBStudio {key}", Attribute, key], secret, cancellationToken).ConfigureAwait(false);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Could not save to the Secret Service: {stderr.Trim()}");
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        await ProcessRunner.RunAsync("secret-tool", ["clear", Attribute, key], null, cancellationToken).ConfigureAwait(false);
}
