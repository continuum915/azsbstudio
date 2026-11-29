using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public class MainWindowViewModelTests
{
    private static MainWindowViewModel Create(params ConnectionProfile[] profiles) =>
        new(new FakeProfileStore(profiles), new FakeConnectionService());

    [Fact]
    public async Task Loads_profiles_and_selects_the_first()
    {
        var vm = Create(new EmulatorProfile { Name = "Local" }, new AzureProfile { Name = "Prod" });

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Profiles.Count);
        Assert.Equal("Local", vm.SelectedProfile?.Name);
        Assert.True(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public void Search_text_filters_visible_entities()
    {
        var vm = Create();
        vm.SetEntities([EntityPath.Queue("orders"), EntityPath.Queue("billing"), EntityPath.TopicPath("order-events")]);

        vm.SearchText = "order";

        Assert.Equal(["order-events", "orders"], vm.VisibleEntities.Select(e => e.FullPath));
    }

    [Fact]
    public void Selection_survives_a_filter_that_still_shows_it()
    {
        var vm = Create();
        vm.SetEntities([EntityPath.Queue("orders"), EntityPath.Queue("billing")]);
        vm.SelectedEntity = vm.VisibleEntities.Single(e => e.FullPath == "orders");

        vm.SearchText = "ord";
        Assert.Equal("orders", vm.SelectedEntity?.FullPath);

        vm.SearchText = "bill";
        Assert.Null(vm.SelectedEntity);
    }

    private sealed class FakeProfileStore(IReadOnlyList<ConnectionProfile> profiles) : IProfileStore
    {
        public Task<IReadOnlyList<ConnectionProfile>> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(profiles);

        public Task SaveAsync(IReadOnlyList<ConnectionProfile> profiles, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeConnectionService : IConnectionService
    {
        public Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, CancellationToken cancellationToken = default) =>
            Task.FromResult(ConnectionTestResult.Ok("ok", TimeSpan.Zero));

        public Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
