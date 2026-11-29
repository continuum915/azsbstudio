using System.Runtime.Versioning;
using System.Text;

namespace AZBStudio.Core.Secrets;

/// <summary>
/// macOS login keychain through the <c>security</c> tool. Writes go through <c>security -i</c>
/// on stdin so the secret is never visible in the process list.
/// </summary>
[SupportedOSPlatform("macos")]
public sealed class MacKeychainSecretStore : ISecretStore
{
    public async Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        var (exit, stdout, _) = await ProcessRunner.RunAsync(
            "security", ["find-generic-password", "-s", KeychainCommand.Service, "-a", key, "-w"], null, cancellationToken).ConfigureAwait(false);
        return exit == 0 ? stdout.TrimEnd('\n') : null;
    }

    public async Task SetAsync(string key, string secret, CancellationToken cancellationToken = default)
    {
        var (exit, _, stderr) = await ProcessRunner.RunAsync(
            "security", ["-i"], KeychainCommand.BuildAddCommand(key, secret), cancellationToken).ConfigureAwait(false);
        if (exit != 0)
        {
            throw new InvalidOperationException($"Could not save to the keychain: {stderr.Trim()}");
        }
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        await ProcessRunner.RunAsync(
            "security", ["delete-generic-password", "-s", KeychainCommand.Service, "-a", key], null, cancellationToken).ConfigureAwait(false);
}

/// <summary>Builds <c>security -i</c> command lines (platform-neutral so it can be unit tested).</summary>
internal static class KeychainCommand
{
    internal const string Service = "AZBStudio";

    /// <summary>One <c>security -i</c> command line; -U updates an existing item.</summary>
    internal static string BuildAddCommand(string key, string secret) =>
        $"add-generic-password -U -s {Quote(Service)} -a {Quote(key)} -w {Quote(secret)}\n";

    // security -i splits like a shell: double quotes, with backslash escaping " and \.
    internal static string Quote(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (var c in value)
        {
            if (c is '"' or '\\')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.Append('"').ToString();
    }
}
