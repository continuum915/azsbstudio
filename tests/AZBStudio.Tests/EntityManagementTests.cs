using System.Text.Json.Nodes;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Emulator;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class EntityManagementTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly List<EntityDescriptor> _entities = SampleTopology.Build();

    public void Dispose() => _dir.Dispose();

    private RoutingGraph Graph => new(_entities);

    [Theory]
    [InlineData("30s", 30)]
    [InlineData("5m", 300)]
    [InlineData("2h", 7200)]
    [InlineData("1d", 86400)]
    [InlineData("PT1H", 3600)]
    [InlineData("00:01:30", 90)]
    public void Durations_parse(string text, int seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), EntityEditorViewModel.ParseDuration(text));

    [Theory]
    [InlineData("soon")]
    [InlineData("-5m")]
    [InlineData("PTX")]
    public void Bad_durations_are_null(string text) => Assert.Null(EntityEditorViewModel.ParseDuration(text));

    [Fact]
    public void Durations_format_compactly()
    {
        Assert.Equal("14d", EntityEditorViewModel.FormatDuration(TimeSpan.FromDays(14)));
        Assert.Equal("90s", EntityEditorViewModel.FormatDuration(TimeSpan.FromSeconds(90)));
        Assert.Equal(string.Empty, EntityEditorViewModel.FormatDuration(TimeSpan.MaxValue));
    }

    [Fact]
    public void New_queue_validates_name_and_forward_target()
    {
        var vm = new EntityEditorViewModel(new FakeEntityManager([]), Graph, EntityKind.Queue);
        Assert.Contains("Enter a name.", vm.Errors);
        Assert.False(vm.SaveCommand.CanExecute(null));

        vm.Name = "payments";
        Assert.Contains("'payments' already exists.", vm.Errors);

        vm.Name = "refunds";
        vm.ForwardTo = "nowhere";
        Assert.Contains(vm.Errors, e => e.Contains("'nowhere' doesn't exist", StringComparison.Ordinal));

        vm.ForwardTo = "refunds";
        Assert.Contains(vm.Errors, e => e.Contains("can't forward to itself", StringComparison.Ordinal));

        vm.ForwardTo = "orders";
        vm.LockDuration = "10m";
        Assert.Contains(vm.Errors, e => e.StartsWith("Lock duration", StringComparison.Ordinal));
        vm.LockDuration = "30s";
        Assert.False(vm.HasErrors);
        Assert.True(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void Forward_loop_is_a_warning()
    {
        var vm = new EntityEditorViewModel(new FakeEntityManager([]), Graph, _entities.Single(e => e.Path.Name == "shipping-notify" && e.Path.Kind == EntityKind.Queue));
        vm.ForwardTo = "warehouse-eu"; // warehouse-eu → shipping-notify → back
        Assert.False(vm.HasErrors);
        Assert.Contains(vm.Warnings, w => w.Contains("loop", StringComparison.Ordinal));
    }

    [Fact]
    public void Subscription_rules_are_checked_locally()
    {
        var vm = new EntityEditorViewModel(new FakeEntityManager([]), Graph, EntityKind.Subscription, "orders") { Name = "fraud" };
        Assert.Equal("$Default", Assert.Single(vm.Rules).Name);
        Assert.False(vm.HasErrors);

        vm.Rules[0].Kind = RuleEditorRow.Kinds[0]; // SQL
        Assert.Contains(vm.Errors, e => e.Contains("needs a SQL expression", StringComparison.Ordinal));

        vm.Rules[0].SqlExpression = "newid() = 'x'";
        Assert.False(vm.HasErrors);
        Assert.StartsWith("Can't check this locally", vm.Rules[0].Hint, StringComparison.Ordinal);

        vm.Rules[0].SqlExpression = "score > 80";
        Assert.Null(vm.Rules[0].Hint);

        vm.AddRuleCommand.Execute(null);
        vm.Rules[1].Name = vm.Rules[0].Name;
        Assert.Contains(vm.Errors, e => e.StartsWith("There are two rules", StringComparison.Ordinal));

        vm.RemoveRuleCommand.Execute(vm.Rules[1]);
        vm.RemoveRuleCommand.Execute(vm.Rules[0]);
        Assert.Contains("With no rules this subscription never receives messages.", vm.Warnings);
    }

    [Fact]
    public void Editing_keeps_settings_the_form_does_not_show()
    {
        var billing = _entities.Single(e => e.Path.Name == "billing");
        var original = (SubscriptionSettings)billing.Settings!;
        var withMeta = EntityDescriptor.From(billing.Path, original with { UserMetadata = "owner: payments team", MaxDeliveryCount = 7 });
        var vm = new EntityEditorViewModel(new FakeEntityManager([]), Graph, withMeta);
        Assert.Equal("7", vm.MaxDeliveryCount);
        Assert.True(vm.Rules[0].IsCorrelation);
        Assert.Equal("OrderPlaced", vm.Rules[0].Subject);

        vm.Rules[0].Properties = "tier = gold";
        var built = (SubscriptionSettings)vm.Build();
        Assert.Equal("owner: payments team", built.UserMetadata);
        var corr = built.Rules[0].Filter.Correlation!;
        Assert.Equal("OrderPlaced", corr.Subject);
        Assert.Equal([new CorrelationProperty("tier", "gold")], corr.Properties);
    }

    [Fact]
    public async Task Save_calls_the_service_and_closes()
    {
        var manager = new FakeEntityManager([]);
        var vm = new EntityEditorViewModel(manager, Graph, EntityKind.Topic) { Name = "invoices", DefaultTimeToLive = "1d" };
        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.True(vm.Saved && closed);
        var created = Assert.Single(manager.All);
        Assert.Equal(EntityPath.TopicPath("invoices"), created.Path);
        Assert.Equal(TimeSpan.FromDays(1), created.Settings!.DefaultMessageTimeToLive);
    }

    [Fact]
    public async Task Main_window_creates_deletes_and_recreates()
    {
        var connections = new FakeConnectionService([.. _entities]);
        var dialogs = new FakeDialogService
        {
            OnEditEntity = async editor =>
            {
                editor.Name = "refunds";
                editor.ForwardDeadLetteredTo = "ops-deadletters";
                await editor.SaveCommand.ExecuteAsync(null);
            },
        };
        var vm = new MainWindowViewModel(
            new FakeProfileStore(new AzureProfile { Name = "contoso-prod" }), new InMemorySecretStore(), connections, dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        Assert.True(vm.CanModifyEntities);

        await vm.NewEntityCommand.ExecuteAsync("queue");
        Assert.Equal(EntityPath.Queue("refunds"), vm.Detail?.Path);
        Assert.Contains(vm.Routing.Inbound("ops-deadletters"), i => i.Source == EntityPath.Queue("refunds"));

        await vm.DeleteEntityCommand.ExecuteAsync(null);
        Assert.Contains("refunds and every message in it on contoso-prod", dialogs.Confirmations[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(connections.Entities.All, e => e.Path.Name == "refunds");
        Assert.True(vm.Browser.Find(EntityPath.Queue("refunds"))!.IsRemoved);
        Assert.Null(vm.Detail);

        await vm.RecreateCommand.ExecuteAsync(vm.Browser.Find(EntityPath.Queue("refunds")));
        Assert.Contains(connections.Entities.All, e => e.Path.Name == "refunds");
        Assert.False(vm.Browser.Find(EntityPath.Queue("refunds"))!.IsRemoved);
    }

    [Fact]
    public async Task Deleting_a_forward_target_warns_about_inbound_forwards()
    {
        var connections = new FakeConnectionService([.. _entities]);
        var dialogs = new FakeDialogService { ConfirmResult = false };
        var vm = new MainWindowViewModel(
            new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections, dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.Navigate(EntityPath.Queue("ops-deadletters"));

        await vm.DeleteEntityCommand.ExecuteAsync(null);

        Assert.Contains("2 entities forward here", dialogs.Confirmations[^1], StringComparison.Ordinal);
        Assert.Contains(connections.Entities.All, e => e.Path.Name == "ops-deadletters"); // declined
    }

    [Fact]
    public async Task Read_only_profiles_cannot_modify()
    {
        var vm = new MainWindowViewModel(
            new FakeProfileStore(new AzureProfile { Name = "prod", ReadOnly = true }), new InMemorySecretStore(), new FakeConnectionService([.. _entities]),
            new FakeDialogService(), new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.Navigate(EntityPath.Queue("payments"));

        Assert.False(vm.CanModifyEntities);
        Assert.False(vm.NewEntityCommand.CanExecute("queue"));
        Assert.False(vm.DeleteEntityCommand.CanExecute(null));
        Assert.False(vm.EditEntityCommand.CanExecute(null));
    }

    [Fact]
    public async Task Save_to_config_preserves_unknown_properties_and_keeps_a_baseline()
    {
        Directory.CreateDirectory(_dir.Path);
        var path = _dir.File("Config.json");
        await File.WriteAllTextAsync(path, """
            { "UserConfig": { "Namespaces": [ { "Name": "sbemulatorns",
              "Queues": [ { "Name": "payments", "Properties": { "MaxDeliveryCount": 3, "SomethingNew": 42 } } ],
              "Topics": [] } ], "Logging": { "Type": "File" } } }
            """, TestContext.Current.CancellationToken);
        var control = new DockerEmulatorControl(new InMemorySecretStore());
        var profile = new EmulatorProfile { Name = "Local", ConfigJsonPath = path };

        await control.SaveToConfigAsync(profile, _entities, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(DockerEmulatorControl.BaselinePath(path)));
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken))!;
        var ns = json["UserConfig"]!["Namespaces"]![0]!;
        var payments = ns["Queues"]!.AsArray().Single(q => (string?)q!["Name"] == "payments")!;
        Assert.Equal(42, (int)payments["Properties"]!["SomethingNew"]!);
        Assert.Equal(10, (int)payments["Properties"]!["MaxDeliveryCount"]!);
        Assert.Equal("File", (string?)json["UserConfig"]!["Logging"]!["Type"]);

        var orders = ns["Topics"]!.AsArray().Single(t => (string?)t!["Name"] == "orders")!;
        var big = orders["Subscriptions"]!.AsArray().Single(s => (string?)s!["Name"] == "big-orders")!;
        var rule = big["Rules"]![0]!["Properties"]!;
        Assert.Equal("Sql", (string?)rule["FilterType"]);
        Assert.Equal("total > 300", (string?)rule["SqlFilter"]!["SqlExpression"]);
        Assert.Equal("SET priority = 'high'", (string?)rule["Action"]!["SqlExpression"]);
        var billing = orders["Subscriptions"]!.AsArray().Single(s => (string?)s!["Name"] == "billing")!;
        Assert.Equal("OrderPlaced", (string?)billing["Rules"]![0]!["Properties"]!["CorrelationFilter"]!["Label"]);
        var audit = orders["Subscriptions"]!.AsArray().Single(s => (string?)s!["Name"] == "audit")!;
        Assert.Empty(audit["Rules"]!.AsArray()); // $Default is implicit
        var eu = orders["Subscriptions"]!.AsArray().Single(s => (string?)s!["Name"] == "eu-warehouse")!;
        Assert.Equal("sb://sbemulatorns.servicebus.onebox.windows-int.net/warehouse-eu", (string?)eu["Properties"]!["ForwardTo"]);

        // A second save leaves the original baseline alone.
        var baseline = await File.ReadAllTextAsync(DockerEmulatorControl.BaselinePath(path), TestContext.Current.CancellationToken);
        await control.SaveToConfigAsync(profile, _entities, TestContext.Current.CancellationToken);
        Assert.Equal(baseline, await File.ReadAllTextAsync(DockerEmulatorControl.BaselinePath(path), TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Rule_mapping_turns_true_and_false_into_sql()
    {
        Assert.Equal("1=0", (string?)EmulatorConfigMapper.Rule(new RuleSettings("off", FilterSettings.False), null).Properties!["SqlFilter"]!["SqlExpression"]);
        Assert.Equal("1=1", (string?)EmulatorConfigMapper.Rule(new RuleSettings("all", FilterSettings.True), null).Properties!["SqlFilter"]!["SqlExpression"]);
    }

    [Fact]
    public async Task Save_to_config_without_a_path_explains_what_to_do()
    {
        var dialogs = new FakeDialogService();
        var vm = new MainWindowViewModel(
            new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), new FakeConnectionService([.. _entities]),
            dialogs, new SqliteEntityCache(id => _dir.File($"{id:N}.db")), emulator: new DockerEmulatorControl(new InMemorySecretStore()));
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        await vm.SaveToConfigCommand.ExecuteAsync(null);

        Assert.Contains("set the path to the Config.json", Assert.Single(dialogs.Errors), StringComparison.Ordinal);
    }

    [Fact]
    public void Container_cli_prefers_podman_then_docker_and_honours_the_override()
    {
        Assert.Equal(["podman", "docker"], DockerEmulatorControl.ContainerClis(_ => null, _ => true));
        Assert.Equal(["docker"], DockerEmulatorControl.ContainerClis(_ => null, c => c == "docker"));
        Assert.Equal(["podman"], DockerEmulatorControl.ContainerClis(_ => null, c => c == "podman"));
        Assert.Equal(["docker"], DockerEmulatorControl.ContainerClis(_ => null, _ => false));
        Assert.Equal(["nerdctl"], DockerEmulatorControl.ContainerClis(_ => "nerdctl", _ => true));
    }
}
