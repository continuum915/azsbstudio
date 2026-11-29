using System.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.Emulator;

/// <summary>
/// Emulator control through the admin API (health, capability probe) and the Podman or Docker CLI (restart).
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
            throw new InvalidOperationException($"Profile '{profile.Name}' has no container name.");
        }

        await RunDockerAsync(["restart", profile.ContainerName], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Writes the entities to Config.json. The first save keeps the original file as
    /// Config.json.baseline, which <see cref="ResetAsync"/> restores.
    /// </summary>
    public async Task SaveToConfigAsync(EmulatorProfile profile, IReadOnlyCollection<EntityDescriptor> entities, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        var path = RequireConfigPath(profile);
        var config = File.Exists(path)
            ? await EmulatorConfigFile.ReadAsync(path, cancellationToken).ConfigureAwait(false)
            : new EmulatorConfig();
        var baseline = BaselinePath(path);
        if (File.Exists(path) && !File.Exists(baseline))
        {
            File.Copy(path, baseline);
        }

        EmulatorConfigMapper.Apply(config, entities);
        await EmulatorConfigFile.WriteAsync(path, config, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Restores Config.json from the baseline (when there is one) and restarts the container.</summary>
    public async Task ResetAsync(EmulatorProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.ConfigJsonPath is { Length: > 0 } path && File.Exists(BaselinePath(path)))
        {
            File.Copy(path, path + ".bak", overwrite: true);
            File.Copy(BaselinePath(path), path, overwrite: true);
        }

        await RestartAsync(profile, cancellationToken).ConfigureAwait(false);
    }

    public static string BaselinePath(string configPath) => configPath + ".baseline";

    private static string RequireConfigPath(EmulatorProfile profile) =>
        string.IsNullOrWhiteSpace(profile.ConfigJsonPath)
            ? throw new InvalidOperationException($"Set the Config.json path in the '{profile.Name}' profile first (Edit profile).")
            : profile.ConfigJsonPath;

    private static readonly string[] KnownClis = ["podman", "docker"];

    /// <summary>
    /// The container CLIs to try, in order. AZBSTUDIO_CONTAINER_CLI picks one explicitly; otherwise
    /// Podman comes first when it's installed, then Docker.
    /// </summary>
    public static IReadOnlyList<string> ContainerClis(Func<string, string?>? getEnv = null, Func<string, bool>? isInstalled = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        isInstalled ??= IsOnPath;
        if (getEnv("AZBSTUDIO_CONTAINER_CLI") is { Length: > 0 } chosen)
        {
            return [chosen];
        }

        var found = KnownClis.Where(isInstalled).ToList();
        return found.Count > 0 ? found : ["docker"];
    }

    private static bool IsOnPath(string command)
    {
        var extensions = OperatingSystem.IsWindows()
            ? (Environment.GetEnvironmentVariable("PATHEXT") ?? ".EXE;.CMD;.BAT").Split(';', StringSplitOptions.RemoveEmptyEntries)
            : [string.Empty];
        return (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => extensions.Any(ext => File.Exists(Path.Combine(dir, command + ext))));
    }

    /// <summary>Runs the command with each available container CLI until one succeeds.</summary>
    private static async Task RunDockerAsync(IEnumerable<string> arguments, CancellationToken cancellationToken)
    {
        var args = arguments.ToList();
        var failures = new List<string>();
        foreach (var cli in ContainerClis())
        {
            var error = await RunAsync(cli, args, cancellationToken).ConfigureAwait(false);
            if (error is null)
            {
                return;
            }

            failures.Add(error);
        }

        throw new InvalidOperationException(string.Join(Environment.NewLine, failures));
    }

    private static async Task<string?> RunAsync(string cli, List<string> arguments, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(cli)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            process = null;
        }

        if (process is null)
        {
            return $"Could not start {cli}. Install Podman or Docker, or set AZBSTUDIO_CONTAINER_CLI.";
        }

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await stdout.ConfigureAwait(false);
            return process.ExitCode == 0
                ? null
                : $"{cli} exited with {process.ExitCode}: {(await stderr.ConfigureAwait(false)).Trim()}";
        }
    }
}
