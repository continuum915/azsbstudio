using System.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.Emulator;

/// <summary>
/// Emulator control through the admin API (health, capability probe) and the Docker CLI (restart).
/// </summary>
public sealed class DockerEmulatorControl(ISecretStore secrets) : IEmulatorControl
{
    /// <summary>Probes GetNamespacePropertiesAsync on the management port; emulator 2.0+ answers it.</summary>
    public async Task<bool> SupportsAdminApiAsync(EmulatorProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var key = await secrets.GetAsync(profile.SecretKey, cancellationToken).ConfigureAwait(false);
        if (key is null)
        {
            return false;
        }

        try
        {
            var admin = new ServiceBusAdministrationClient(EmulatorConnectionStrings.ForAdministration(profile, key));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await admin.GetNamespacePropertiesAsync(timeout.Token).ConfigureAwait(false);
            return true;
        }
#pragma warning disable CA1031 // Any failure means "no admin API"; the caller picks the Config.json path instead.
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
#pragma warning restore CA1031
    }

    // TODO(M1): add an AMQP-level check for pre-2.0 emulators that have no admin endpoint.
    public Task<bool> IsHealthyAsync(EmulatorProfile profile, CancellationToken cancellationToken = default) =>
        SupportsAdminApiAsync(profile, cancellationToken);

    public async Task RestartAsync(EmulatorProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (string.IsNullOrWhiteSpace(profile.ContainerName))
        {
            throw new InvalidOperationException($"Profile '{profile.Name}' has no Docker container name.");
        }

        await RunDockerAsync(["restart", profile.ContainerName], cancellationToken).ConfigureAwait(false);
    }

    // TODO(M4): map cached entities into EmulatorConfig and write it with EmulatorConfigFile.
    public Task SaveToConfigAsync(EmulatorProfile profile, IReadOnlyCollection<EntityDescriptor> entities, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Save to Config.json lands in milestone M4.");

    // TODO(M4): restore the saved baseline Config.json, then restart.
    public Task ResetAsync(EmulatorProfile profile, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Emulator reset lands in milestone M4.");

    private static async Task RunDockerAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo("docker")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start docker. Is Docker on PATH?");
        var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker exited with {process.ExitCode}: {(await stderr.ConfigureAwait(false)).Trim()}");
        }
    }
}
