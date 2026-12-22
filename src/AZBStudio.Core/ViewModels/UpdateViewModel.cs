using System.Net.Http;
using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Updates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>The version in the status bar: looks for updates, downloads them and offers a restart.</summary>
public sealed partial class UpdateViewModel : ViewModelBase, IDisposable
{
    /// <summary>How often an open app looks again.</summary>
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    private readonly IAppUpdater _updater;
    private readonly Action<bool> _saveCheckAutomatically;
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _closing = new();
    private bool _started;

    public UpdateViewModel(IAppUpdater updater, bool checkAutomatically, Action<bool> saveCheckAutomatically, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(updater);
        _updater = updater;
        _saveCheckAutomatically = saveCheckAutomatically;
        _time = time ?? TimeProvider.System;
        CheckAutomatically = checkAutomatically;
        ReadyVersion = updater.DownloadedVersion;
        Status = !updater.CanUpdate ? "This copy wasn't installed from a release, so it doesn't update itself."
            : IsReady ? ReadyText
            : null;
    }

    /// <summary>Set by the shell: true while messages are being moved, deleted or sent, which a restart would cut short.</summary>
    public Func<bool>? IsAppBusy { get; set; }

    public string VersionText => $"v{_updater.CurrentVersion}";

    public bool CanUpdate => _updater.CanUpdate;

    public Uri ReleasesPage => _updater.ReleasesPage;

    [ObservableProperty]
    public partial bool CheckAutomatically { get; set; }

    /// <summary>What the last check or download came to.</summary>
    [ObservableProperty]
    public partial string? Status { get; private set; }

    /// <summary>The downloaded version waiting for a restart.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReady), nameof(RestartText))]
    [NotifyCanExecuteChangedFor(nameof(RestartCommand))]
    public partial string? ReadyVersion { get; private set; }

    public bool IsReady => ReadyVersion is not null;

    public string RestartText => $"Restart to update to {ReadyVersion}";

    private string ReadyText => $"Version {ReadyVersion} is downloaded. It's installed when you restart, or the next time you open AZBStudio.";

    partial void OnCheckAutomaticallyChanged(bool value)
    {
        if (_started)
        {
            _saveCheckAutomatically(value);
        }
    }

    /// <summary>Looks for updates now and every few hours, while that's turned on, until the app closes.</summary>
    public async Task RunAsync()
    {
        _started = true;
        if (!CanUpdate)
        {
            return;
        }

        try
        {
            while (true)
            {
                if (CheckAutomatically && !CheckCommand.IsRunning)
                {
                    await CheckCommand.ExecuteAsync(null).ConfigureAwait(true);
                }

                await Task.Delay(CheckInterval, _time, _closing.Token).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            // The app is closing.
        }
    }

    /// <summary>Looks for a newer version and downloads it. Failures only show here: the app works fine without updates.</summary>
    [RelayCommand(CanExecute = nameof(CanUpdate))]
    private async Task CheckAsync()
    {
        Status = "Checking for updates…";
        try
        {
            var found = await _updater.CheckAsync(_closing.Token).ConfigureAwait(true);
            if (found is null)
            {
                Status = IsReady ? ReadyText : "This is the newest version.";
                return;
            }

            if (found != ReadyVersion)
            {
                Status = $"Downloading version {found}…";
                var progress = new Progress<int>(percent =>
                {
                    // Reports are posted, so one can arrive after the download is done.
                    if (ReadyVersion != found && CheckCommand.IsRunning)
                    {
                        Status = $"Downloading version {found}… {percent}%";
                    }
                });
                await _updater.DownloadAsync(progress, _closing.Token).ConfigureAwait(true);
                ReadyVersion = found;
                AppLog.Info($"Version {found} is downloaded and waiting for a restart");
            }

            Status = ReadyText;
        }
        catch (OperationCanceledException) when (_closing.IsCancellationRequested)
        {
            // The app is closing.
        }
#pragma warning disable CA1031 // Offline, rate-limited or a bad download: say so and try again later.
        catch (Exception ex)
        {
            AppLog.Failure("Looking for updates failed", ex);
            Status = ex is HttpRequestException or TaskCanceledException
                ? "Couldn't reach GitHub to look for updates."
                : $"Couldn't update. {ex.Message}";
        }
#pragma warning restore CA1031
    }

    [RelayCommand(CanExecute = nameof(IsReady))]
    private void Restart()
    {
        BlockedText = IsAppBusy?.Invoke() == true ? "Messages are still being worked on. Wait for that to finish, then restart."
            : _updater.IsAnotherCopyRunning ? "Another AZBStudio window is open. Close it, then restart."
            : null;
        if (BlockedText is null)
        {
            _updater.RestartToUpdate();
        }
    }

    /// <summary>Why the last press of Restart did nothing.</summary>
    [ObservableProperty]
    public partial string? BlockedText { get; private set; }

    public void Dispose()
    {
        _closing.Cancel();
        _closing.Dispose();
    }
}
