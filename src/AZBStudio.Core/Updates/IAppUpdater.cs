namespace AZBStudio.Core.Updates;

/// <summary>Finds, downloads and installs new versions of the app.</summary>
public interface IAppUpdater
{
    /// <summary>The running version, such as "1.2.0".</summary>
    string CurrentVersion { get; }

    /// <summary>False when the app wasn't installed from a release, such as a build from source.</summary>
    bool CanUpdate { get; }

    /// <summary>A newer version that's already downloaded, or null.</summary>
    string? DownloadedVersion { get; }

    /// <summary>Where every version and its notes are listed.</summary>
    Uri ReleasesPage { get; }

    /// <summary>Another copy of the app is open. Installing replaces the files it runs from.</summary>
    bool IsAnotherCopyRunning { get; }

    /// <summary>Asks for the newest version; null when this is it.</summary>
    Task<string?> CheckAsync(CancellationToken cancellationToken = default);

    /// <summary>Downloads the version the last check found.</summary>
    Task DownloadAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Closes the app the usual way, installs the downloaded version and opens it again.</summary>
    void RestartToUpdate();
}
