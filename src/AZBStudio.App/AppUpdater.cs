using System.Diagnostics;
using System.Reflection;
using Avalonia.Controls.ApplicationLifetimes;
using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Updates;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace AZBStudio.App;

/// <summary>Updates from the project's GitHub releases, through Velopack.</summary>
internal sealed class AppUpdater : IAppUpdater
{
    private const string Repository = "https://github.com/continuum915/azsbstudio";

    /// <summary>A folder or URL to update from instead, for testing a package before it's released.</summary>
    private const string SourceVariable = "AZBSTUDIO_UPDATE_SOURCE";

    private readonly UpdateManager _manager;
    private UpdateInfo? _found;
    private bool _installOnExit;

    public AppUpdater()
    {
        _manager = Environment.GetEnvironmentVariable(SourceVariable) is { Length: > 0 } source
            ? new UpdateManager(source)
            : new UpdateManager(new GithubSource(Repository, accessToken: null, prerelease: false));
    }

    /// <summary>The version without the commit that the build adds after a plus sign.</summary>
    public static string Version { get; } =
        typeof(AppUpdater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static bool AnotherCopyIsRunning
    {
        get
        {
            using var self = Process.GetCurrentProcess();
            var all = Process.GetProcessesByName(self.ProcessName);
            var others = all.Any(p => p.Id != self.Id && p.SessionId == self.SessionId);
            foreach (var process in all)
            {
                process.Dispose();
            }

            return others;
        }
    }

    public string CurrentVersion => Version;

    public bool CanUpdate => _manager.IsInstalled;

    public string? DownloadedVersion => CanUpdate ? _manager.UpdatePendingRestart?.Version.ToString() : null;

    public Uri ReleasesPage { get; } = new($"{Repository}/releases");

    public bool IsAnotherCopyRunning => AnotherCopyIsRunning;

    public async Task<string?> CheckAsync(CancellationToken cancellationToken = default)
    {
        _found = await _manager.CheckForUpdatesAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        return _found?.TargetFullRelease.Version.ToString();
    }

    public Task DownloadAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default) =>
        _found is null ? Task.CompletedTask : _manager.DownloadUpdatesAsync(_found, percent => progress?.Report(percent), cancellationToken);

    public void RestartToUpdate()
    {
        // Closing the window (rather than exiting here) stops captures and saves the layout first.
        _installOnExit = true;
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Close();
    }

    /// <summary>Called as the app exits: the updater waits for it to end, installs and starts the new version.</summary>
    public void InstallIfAsked()
    {
        if (_installOnExit)
        {
            _manager.WaitExitThenApplyUpdates(_manager.UpdatePendingRestart, silent: false, restart: true);
        }
    }

    /// <summary>
    /// <c>AZBStudio --update</c>: installs the newest version without opening a window or starting the app after.
    /// Returns the exit code.
    /// </summary>
    public static int UpdateFromCommandLine()
    {
        try
        {
            var updater = new AppUpdater();
            if (!updater.CanUpdate)
            {
                return Fail("This copy wasn't installed from a release, so it can't update itself.");
            }

            if (updater.IsAnotherCopyRunning)
            {
                return Fail("AZBStudio is open. Close it, then update.");
            }

            var found = updater.CheckAsync().GetAwaiter().GetResult();
            if (found is null)
            {
                Console.WriteLine($"AZBStudio {Version} is the newest version.");
                return 0;
            }

            updater.DownloadAsync().GetAwaiter().GetResult();
            Console.WriteLine($"Updating AZBStudio {Version} to {found}.");
            updater._manager.WaitExitThenApplyUpdates(updater._found!.TargetFullRelease, silent: true, restart: false);
            return 0;
        }
#pragma warning disable CA1031 // Any failure becomes the exit code.
        catch (Exception ex)
        {
            AppLog.Failure("Updating from the command line failed", ex);
            return Fail(ex.Message);
        }
#pragma warning restore CA1031
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 1;
    }
}

/// <summary>Sends Velopack's own messages to the diagnostic log.</summary>
internal sealed class UpdateLog : IVelopackLogger
{
    public void Log(VelopackLogLevel logLevel, string? message, Exception? exception)
    {
        if (exception is not null)
        {
            AppLog.Failure($"Updater: {message}", exception);
        }
        else if (logLevel >= VelopackLogLevel.Warning)
        {
            AppLog.Warning($"Updater: {message}");
        }
        else if (logLevel == VelopackLogLevel.Information)
        {
            AppLog.Info($"Updater: {message}");
        }
    }
}
