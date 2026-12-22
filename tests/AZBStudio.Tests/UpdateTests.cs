using AZBStudio.Core.Updates;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public sealed class UpdateTests
{
    private readonly FakeUpdater _updater = new();
    private readonly List<bool> _saved = [];

    private UpdateViewModel Create(bool automatic = true) => new(_updater, automatic, _saved.Add);

    [Fact]
    public async Task A_newer_version_is_downloaded_and_waits_for_a_restart()
    {
        _updater.Newest = "1.1.0";
        using var vm = Create();
        Assert.False(vm.RestartCommand.CanExecute(null));

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(1, _updater.Downloads);
        Assert.Equal("Restart to update to 1.1.0", vm.RestartText);
        Assert.False(_updater.Restarted);

        vm.RestartCommand.Execute(null);

        Assert.True(_updater.Restarted);
    }

    [Fact]
    public async Task Checking_again_doesnt_download_the_same_version_twice()
    {
        _updater.Newest = "1.1.0";
        using var vm = Create();

        await vm.CheckCommand.ExecuteAsync(null);
        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal(1, _updater.Downloads);
        Assert.True(vm.IsReady);
    }

    [Fact]
    public async Task The_newest_version_says_so()
    {
        using var vm = Create();

        await vm.CheckCommand.ExecuteAsync(null);

        Assert.Equal("This is the newest version.", vm.Status);
        Assert.False(vm.IsReady);
    }

    [Fact]
    public async Task A_failed_check_is_reported_and_can_be_tried_again()
    {
        _updater.Error = new HttpRequestException("No such host");
        using var vm = Create();

        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Equal("Couldn't reach GitHub to look for updates.", vm.Status);

        _updater.Error = null;
        _updater.Newest = "1.1.0";
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.True(vm.IsReady);
    }

    [Fact]
    public async Task A_restart_waits_for_running_work_and_other_windows()
    {
        _updater.Newest = "1.1.0";
        var busy = true;
        using var vm = Create();
        vm.IsAppBusy = () => busy;
        await vm.CheckCommand.ExecuteAsync(null);

        vm.RestartCommand.Execute(null);
        Assert.Contains("still being worked on", vm.BlockedText, StringComparison.Ordinal);

        busy = false;
        _updater.IsAnotherCopyRunning = true;
        vm.RestartCommand.Execute(null);
        Assert.Contains("Another AZBStudio window", vm.BlockedText, StringComparison.Ordinal);
        Assert.False(_updater.Restarted);

        _updater.IsAnotherCopyRunning = false;
        vm.RestartCommand.Execute(null);
        Assert.Null(vm.BlockedText);
        Assert.True(_updater.Restarted);
    }

    [Fact]
    public void A_version_downloaded_earlier_is_offered_straight_away()
    {
        _updater.DownloadedVersion = "1.1.0";
        using var vm = Create();

        Assert.True(vm.RestartCommand.CanExecute(null));
    }

    [Theory]
    [InlineData(true, true, 1)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    public void Opening_the_app_checks_only_when_turned_on_and_installed(bool automatic, bool installed, int checks)
    {
        _updater.CanUpdate = installed;
        var vm = Create(automatic);

        _ = vm.RunAsync();

        Assert.Equal(checks, _updater.Checks);
        Assert.Equal(installed, vm.CheckCommand.CanExecute(null));
        vm.Dispose();
    }

    [Fact]
    public void Turning_automatic_checks_off_is_saved()
    {
        using var vm = Create();
        _ = vm.RunAsync();
        Assert.Empty(_saved);

        vm.CheckAutomatically = false;

        Assert.Equal([false], _saved);
    }

    internal sealed class FakeUpdater : IAppUpdater
    {
        public string CurrentVersion => "1.0.0";

        public bool CanUpdate { get; set; } = true;

        public string? DownloadedVersion { get; set; }

        public Uri ReleasesPage { get; } = new("https://example.test/releases");

        public bool IsAnotherCopyRunning { get; set; }

        public string? Newest { get; set; }

        public Exception? Error { get; set; }

        public int Checks { get; private set; }

        public int Downloads { get; private set; }

        public bool Restarted { get; private set; }

        public Task<string?> CheckAsync(CancellationToken cancellationToken = default)
        {
            Checks++;
            return Error is null ? Task.FromResult(Newest) : Task.FromException<string?>(Error);
        }

        public Task DownloadAsync(IProgress<int>? progress = null, CancellationToken cancellationToken = default)
        {
            Downloads++;
            progress?.Report(100);
            return Task.CompletedTask;
        }

        public void RestartToUpdate() => Restarted = true;
    }
}
