using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.Navigation;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

/// <summary>Queues and topics pinned to the top of the sidebar.</summary>
public sealed class PinnedEntitiesTests : IDisposable
{
    private const string JobTopic = "company.messages.workqueues.v1.salesorders.jobs.icreatejobticket";
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CachedEntity Cached(EntityPath path, EntitySettings settings) =>
        new(new EntityDescriptor(path, settings.ToJson()), T0, T0, null);

    private static List<CachedEntity> Sample() =>
    [
        Cached(EntityPath.TopicPath(JobTopic), new TopicSettings()),
        Cached(EntityPath.SubscriptionPath(JobTopic, "jobs-service"), new SubscriptionSettings()),
        Cached(EntityPath.TopicPath("company.messages.workqueues.v1.salesorders.jobs.icanceljobticket"), new TopicSettings()),
        Cached(EntityPath.TopicPath("company.messages.v1/icreatejobproof"), new TopicSettings()),
        Cached(EntityPath.Queue("productionlog.start"), new QueueSettings()),
        Cached(EntityPath.Queue("productionlog.stop"), new QueueSettings()),
        Cached(EntityPath.Queue("rules.change"), new QueueSettings()),
        Cached(EntityPath.Queue("rules.change_error"), new QueueSettings()),
    ];

    private static EntityBrowserViewModel Build(params EntityPath[] pins)
    {
        var browser = new EntityBrowserViewModel();
        browser.Load(Sample());
        foreach (var pin in pins)
        {
            browser.TogglePinCommand.Execute(browser.Find(pin));
        }

        return browser;
    }

    private static List<string> Shape(EntityBrowserViewModel browser) =>
    [
        .. browser.Items.Select(row => row switch
        {
            GroupRowViewModel { IsSection: true } s => $"# {s.Label} ({s.EntityCount})",
            GroupRowViewModel g => $"{new string(' ', g.Depth * 2)}{(g.IsExpanded ? "-" : "+")} {g.Label} ({g.EntityCount})",
            EntityRowViewModel e => $"{new string(' ', e.Depth * 2)}{e.DisplayName}",
            _ => "?",
        }),
    ];

    [Fact]
    public void Pinned_entities_move_to_a_section_on_top_and_back()
    {
        var browser = Build();
        var before = Shape(browser);
        browser.TogglePinCommand.Execute(browser.Find(EntityPath.TopicPath(JobTopic)));
        browser.TogglePinCommand.Execute(browser.Find(EntityPath.Queue("productionlog.stop")));

        Assert.Equal(
        [
            "# Pinned (2)",
            "jobs.icreatejobticket",
            "productionlog.stop",
            "# Topics (2)",
            "+ company.messages (2)",
            "# Queues (3)",
            "productionlog.start",
            "rules.change",
        ], Shape(browser));

        browser.TogglePinCommand.Execute(browser.Find(EntityPath.TopicPath(JobTopic)));
        browser.TogglePinCommand.Execute(browser.Find(EntityPath.Queue("productionlog.stop")));
        Assert.Equal(before, Shape(browser));
    }

    [Fact]
    public void A_pinned_topic_brings_its_subscriptions_and_an_endpoint_its_error_queue()
    {
        var browser = Build(EntityPath.TopicPath(JobTopic), EntityPath.Queue("rules.change"));

        browser.ToggleExpandCommand.Execute(browser.Rows.Single(r => r.Name == JobTopic));
        browser.ToggleExpandCommand.Execute(browser.Rows.Single(r => r.Name == "rules.change"));

        Assert.Equal(["# Pinned (2)", "jobs.icreatejobticket", "  jobs-service", "rules.change", "  _error"], Shape(browser).Take(5));
    }

    [Fact]
    public void An_error_queue_can_be_pinned_without_its_endpoint()
    {
        var browser = Build(EntityPath.Queue("rules.change_error"));

        Assert.Equal(["# Pinned (1)", "rules.change_error"], Shape(browser).Take(2));
        Assert.False(browser.Find(EntityPath.Queue("rules.change"))!.HasNestedQueues);
    }

    [Fact]
    public void Flat_list_has_pins_first_with_open_subscriptions()
    {
        var browser = Build(EntityPath.TopicPath(JobTopic), EntityPath.Queue("productionlog.stop"));
        browser.ToggleExpandCommand.Execute(browser.Rows[0]);
        browser.IsTreeView = false;

        Assert.Equal(
        [
            "# Pinned (2)",
            "jobs.icreatejobticket",
            "  jobs-service",
            "productionlog.stop",
            "# Everything else (5)",
            "company.messages.v1/icreatejobproof",
            "company.messages.workqueues.v1.salesorders.jobs.icanceljobticket",
            "productionlog.start",
            "rules.change",
            "rules.change_error",
        ], Shape(browser));

        browser.Find(EntityPath.Queue("productionlog.stop"))!.Counts = new EntityRuntimeCounts(0, 4, 0, 0, T0);
        Assert.Equal(4, browser.Items.OfType<GroupRowViewModel>().First().DeadLetters);

        browser.SearchText = "productionlog";
        Assert.Equal(["# Pinned (1)", "productionlog.stop", "# Everything else (1)", "productionlog.start"], Shape(browser));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Search_and_the_filter_apply_to_pins(bool tree)
    {
        var browser = Build(EntityPath.Queue("productionlog.stop"), EntityPath.Queue("rules.change"));
        browser.IsTreeView = tree;

        browser.SearchText = "stop";
        Assert.Equal(["# Pinned (1)", "productionlog.stop"], Shape(browser));
        browser.SearchText = "icancel";
        Assert.DoesNotContain(browser.Items, r => r is GroupRowViewModel { Label: "Pinned" });
        browser.SearchText = string.Empty;

        browser.UpdateViewFilter(f => f.WithExclude("productionlog.*"));
        Assert.DoesNotContain(browser.Rows, r => r.Name == "productionlog.stop");
        browser.UpdateViewFilter(_ => EntityViewFilter.Default with { ShowQueues = false });
        Assert.DoesNotContain(browser.Rows, r => r.IsPinned);
        browser.UpdateViewFilter(_ => EntityViewFilter.Default);
        Assert.Equal(2, browser.Rows.Count(r => r.IsPinned));
    }

    [Fact]
    public void Only_error_queues_keeps_a_pinned_endpoint_on_top_to_hold_them()
    {
        var browser = Build(EntityPath.Queue("rules.change"));

        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Only });

        Assert.Equal(["# Pinned (1)", "rules.change", "  _error"], Shape(browser));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reveal_opens_a_closed_pinned_section_which_can_be_closed_again(bool tree)
    {
        var path = EntityPath.Queue("productionlog.stop");
        var browser = Build(path);
        browser.IsTreeView = tree;
        var section = browser.Items.OfType<GroupRowViewModel>().First();
        browser.ToggleGroupCommand.Execute(section);
        Assert.DoesNotContain(browser.Rows, r => r.Path == path);

        browser.Reveal(path);
        Assert.Contains(browser.Rows, r => r.Path == path);

        browser.ToggleGroupCommand.Execute(browser.Items.OfType<GroupRowViewModel>().First());
        Assert.DoesNotContain(browser.Rows, r => r.Path == path);
    }

    [Fact]
    public void A_pin_outlives_its_entity_being_deleted_and_recreated()
    {
        var browser = Build(EntityPath.Queue("productionlog.stop"));
        browser.Load([.. Sample().Where(e => e.Path.Name != "productionlog.stop")]);
        Assert.DoesNotContain(browser.Items, r => r is GroupRowViewModel { Label: "Pinned" });

        browser.Load(Sample());

        Assert.True(browser.Rows[0].IsPinned);
    }

    [Fact]
    public void Subscriptions_cant_be_pinned()
    {
        var browser = Build();

        Assert.False(browser.TogglePinCommand.CanExecute(browser.Find(EntityPath.SubscriptionPath(JobTopic, "jobs-service"))));
        Assert.False(browser.TogglePinCommand.CanExecute(null));
    }

    [Theory]
    [InlineData("orders", "orders")]
    [InlineData("company.messages.workqueues.v1.salesorders.jobs.icreatejobticket", "jobs.icreatejobticket")]
    [InlineData("company.messages.proofing.v1/icreatejobproof", "proofing.v1/icreatejobproof")]
    [InlineData("company.orders.jobs.v1.2", "orders.jobs.v1.2")]
    [InlineData("v1", "v1")]
    [InlineData("company.messages.v", "messages.v")]
    public void Label_is_the_end_of_the_name(string name, string label) =>
        Assert.Equal(label, EntityBrowserViewModel.PinLabel(name));

    [Fact]
    public void Labels_that_would_look_the_same_are_longer() =>
        Assert.Equal(
            ["eu.orders.start", "us.orders.start", "orders.start", "orders.stop"],
            EntityBrowserViewModel.PinLabels(["company.eu.orders.start", "company.us.orders.start", "orders.start", "company.orders.stop"]));

    [Fact]
    public async Task Pins_are_saved_per_connection_and_keep_the_open_entity()
    {
        var store = new FakeProfileStore(new EmulatorProfile { Name = "Test" }, new EmulatorProfile { Name = "Other" });
        using var layouts = new JsonSidebarLayoutStore(_dir.File("layouts.json"));
        var vm = new MainWindowViewModel(store, new InMemorySecretStore(), new FakeConnectionService(E.Queue("billing"), E.Queue("orders")),
            new FakeDialogService(), new SqliteEntityCache(id => _dir.File($"{id:N}.db")), sidebarLayouts: layouts);
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.Navigate(EntityPath.Queue("orders"));
        var detail = vm.Detail;

        // As the list does when the selected row is taken out to be moved.
        vm.Browser.Items.CollectionChanged += (_, e) =>
        {
            if (e.OldItems is not null)
            {
                vm.Browser.SelectedItem = null;
            }
        };
        vm.Browser.TogglePinCommand.Execute(vm.Browser.SelectedRow);

        Assert.NotNull(detail);
        Assert.Same(detail, vm.Detail);
        Assert.Equal("orders", vm.Browser.Rows[0].Name);

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);
        Assert.Equal("billing", vm.Browser.Rows[0].Name);
        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[0]);
        Assert.Equal("orders", vm.Browser.Rows[0].Name);
    }

    [Fact]
    public async Task A_layout_saved_before_pins_still_loads()
    {
        var id = Guid.NewGuid();
        Directory.CreateDirectory(Path.GetDirectoryName(_dir.File("old.json"))!);
        await File.WriteAllTextAsync(_dir.File("old.json"), $$$"""{"{{{id}}}":{"flat":true,"open":["q:a"],"closedSections":[]}}""", TestContext.Current.CancellationToken);
        using var layouts = new JsonSidebarLayoutStore(_dir.File("old.json"));

        var layout = await layouts.LoadAsync(id, TestContext.Current.CancellationToken);

        Assert.True(layout.Flat);
        Assert.Empty(layout.Pinned);
    }
}
