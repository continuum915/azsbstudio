using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class MainWindowViewModelTests : IDisposable
{
    private readonly TempDir _dir = new();

    private readonly FakeProfileStore _store = new(
        new EmulatorProfile { Name = "Local" },
        new AzureProfile { Name = "Prod", ReadOnly = true });

    private readonly InMemorySecretStore _secrets = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeConnectionService _connections = new(E.Queue("orders"), E.Queue("billing"), E.Topic("order-events"));

    private MainWindowViewModel Create() =>
        new(_store, _secrets, _connections, _dialogs, new SqliteEntityCache(id => _dir.File($"{id:N}.db")));

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Loading_profiles_connects_to_the_first_and_lists_entities()
    {
        var vm = Create();

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.Equal(2, vm.Profiles.Count);
        Assert.Equal("Local", vm.ActiveProfile?.Name);
        Assert.True(vm.IsEmulatorConnected);
        Assert.False(vm.IsReadOnlyConnected);
        Assert.Equal(3, vm.Browser.EntityCount);
        Assert.NotNull(vm.LastSyncedAt);
        Assert.True(vm.RefreshCommand.CanExecute(null));
    }

    [Fact]
    public async Task Switching_to_a_read_only_profile_shows_the_read_only_banner()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);

        Assert.True(vm.IsReadOnlyConnected);
        Assert.False(vm.IsEmulatorConnected);
        Assert.True(vm.Profiles[1].IsActive);
        Assert.False(vm.Profiles[0].IsActive);
    }

    [Fact]
    public async Task Connect_failure_shows_an_error_and_no_entities()
    {
        _connections.ConnectError = new InvalidOperationException("No secret saved for profile 'Local'.");
        var vm = Create();

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.Contains("No secret saved", vm.ErrorText, StringComparison.Ordinal);
        Assert.False(vm.IsConnected);
        Assert.Empty(vm.Browser.Rows);
    }

    [Fact]
    public async Task A_startup_connect_that_fails_after_another_profile_is_picked_shows_no_error()
    {
        // The first profile is unreachable: its connect is slow and then refused, ignoring cancellation as the SDK's retries can.
        var refuse = new TaskCompletionSource();
        _connections.BeforeConnect = async profile =>
        {
            if (profile.Name == "Local")
            {
                await refuse.Task;
                throw new InvalidOperationException("Connection refused");
            }
        };
        var vm = Create();

        var startup = vm.LoadProfilesCommand.ExecuteAsync(null);
        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);
        refuse.SetResult();
        await startup;

        Assert.Null(vm.ErrorText);
        Assert.Equal("Prod", vm.ConnectedProfile?.Name);
        Assert.False(vm.IsSyncing);
        Assert.Equal(3, vm.Browser.EntityCount);
    }

    [Fact]
    public async Task Connect_failure_names_the_profile_that_failed()
    {
        _connections.ConnectError = new InvalidOperationException("Connection refused");
        var vm = Create();

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.StartsWith("Could not connect to Local.", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Second_connect_shows_the_cache_before_syncing()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        _connections.Entities.All.Add(E.Queue("added-later"));

        await vm.RetryCommand.ExecuteAsync(null);

        Assert.Equal(4, vm.Browser.EntityCount);
        Assert.True(vm.Browser.Find(Core.Entities.EntityPath.Queue("added-later"))!.IsNew);
        Assert.False(vm.IsFromCache);
    }

    [Fact]
    public async Task Deleted_entity_stays_greyed_until_seen_then_leaves_the_tree()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        _connections.Entities.All.RemoveAll(e => e.Path.Name == "billing");

        await vm.RefreshCommand.ExecuteAsync(null);
        var billing = vm.Browser.Rows.Single(r => r.Name == "billing");
        Assert.True(billing.IsRemoved);

        // It was on screen during that sync, so the next sync hides it.
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.DoesNotContain(vm.Browser.Rows, r => r.Name == "billing");

        vm.Browser.Filter = BrowserFilter.RecentlyRemoved;
        Assert.Equal("billing", Assert.Single(vm.Browser.Rows).Name);
    }

    [Fact]
    public async Task Selecting_a_row_opens_the_detail_on_the_routing_tab()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        vm.Browser.SelectedRow = vm.Browser.Rows.First(r => r.Name == "orders");

        Assert.NotNull(vm.Detail);
        Assert.True(vm.Detail!.IsRoutingTab);
        Assert.Equal(["Routing & send", "Messages", "Dead-letter", "Live", "Scheduled", "Settings"], vm.Detail.Tabs.Select(t => t.Label));
    }

    [Fact]
    public async Task New_profile_is_saved_with_its_secret_and_selected()
    {
        _dialogs.OnEditProfile = editor =>
        {
            editor.IsAzure = true;
            editor.Name = "contoso-dev";
            editor.ConnectionString = "Endpoint=sb://contoso.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=abc";
            editor.SaveCommand.Execute(null);
            return Task.CompletedTask;
        };
        var vm = Create();

        await vm.NewProfileCommand.ExecuteAsync(null);

        var saved = Assert.IsType<AzureProfile>(_store.Saved.Last());
        Assert.Equal("contoso.servicebus.windows.net", saved.FullyQualifiedNamespace);
        Assert.StartsWith("Endpoint=sb://contoso", await _secrets.GetAsync(saved.SecretKey, TestContext.Current.CancellationToken), StringComparison.Ordinal);
        Assert.Equal("contoso-dev", vm.ActiveProfile?.Name);
    }

    [Fact]
    public async Task Cancelled_edit_changes_nothing()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        _dialogs.OnEditProfile = editor =>
        {
            editor.Name = "renamed";
            editor.CancelCommand.Execute(null);
            return Task.CompletedTask;
        };

        await vm.EditProfileCommand.ExecuteAsync(vm.Profiles[0]);

        Assert.Equal("Local", _store.Saved[0].Name);
    }

    [Fact]
    public async Task Deleting_a_profile_removes_it_and_its_secret_after_confirmation()
    {
        var vm = Create();
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        var prod = vm.Profiles[1];
        await _secrets.SetAsync(prod.Profile.SecretKey, "cs", TestContext.Current.CancellationToken);

        await vm.DeleteProfileCommand.ExecuteAsync(prod);

        Assert.Single(_store.Saved);
        Assert.Null(await _secrets.GetAsync(prod.Profile.SecretKey, TestContext.Current.CancellationToken));
        Assert.Contains("Prod", _dialogs.Confirmations.Single(), StringComparison.Ordinal);
    }
}
