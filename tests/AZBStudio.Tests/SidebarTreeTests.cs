using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.Navigation;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class SidebarTreeTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CachedEntity Cached(EntityPath path, EntitySettings? settings = null) =>
        new(new EntityDescriptor(path, settings?.ToJson() ?? "{}"), T0, T0, null);

    private static CachedEntity Topic(string name) => Cached(EntityPath.TopicPath(name), new TopicSettings());

    private static CachedEntity Sub(string topic, string name, string? forwardTo = null) =>
        Cached(EntityPath.SubscriptionPath(topic, name), new SubscriptionSettings { ForwardTo = forwardTo });

    private static CachedEntity Queue(string name) => Cached(EntityPath.Queue(name), new QueueSettings());

    private static EntityBrowserViewModel Build()
    {
        var browser = new EntityBrowserViewModel();
        browser.Load(
        [
            Topic("company.messages.workqueues.v1.salesorders.jobs.icreatejobticket"),
            Topic("company.messages.workqueues.v1.salesorders.jobs.icanceljobticket"),
            Sub("company.messages.workqueues.v1.salesorders.jobs.icreatejobticket", "jobs-service"),
            Topic("company.messages.proofing.v1/icreatejobproof"),
            Topic("company.messages.v1/icreatejobproofresult"),
            Queue("productionlog.start"),
            Queue("productionlog.stop"),
            Queue("sales_order_submit_workflow"),
            Queue("rules.salesorder.change"),
            Queue("rules.salesorder.change_error"),
            Queue("rules.salesorder.change_skipped"),
        ]);
        return browser;
    }

    /// <summary>The list as text: "# Section", "+ group" / "- group", entity labels, indented two spaces a level.</summary>
    private static List<string> Shape(EntityBrowserViewModel browser) =>
    [
        .. browser.Items.Select(row => row switch
        {
            GroupRowViewModel { IsSection: true } s => $"# {s.Label}",
            GroupRowViewModel g => $"{new string(' ', g.Depth * 2)}{(g.IsExpanded ? "-" : "+")} {g.Label} ({g.EntityCount})",
            EntityRowViewModel e => $"{new string(' ', e.Depth * 2)}{e.DisplayName}",
            _ => "?",
        }),
    ];

    private static GroupRowViewModel Group(EntityBrowserViewModel browser, string label) =>
        browser.Items.OfType<GroupRowViewModel>().Single(g => g.Label == label);

    [Fact]
    public void Lists_sections_with_closed_prefix_groups_and_nested_error_queues()
    {
        var browser = Build();

        Assert.Equal(
        [
            "# Topics",
            "+ company.messages (4)",
            "# Queues",
            "+ productionlog (2)",
            "rules.salesorder.change",
            "sales_order_submit_workflow",
        ], Shape(browser));

        var endpoint = browser.Rows.Single(r => r.Name == "rules.salesorder.change");
        Assert.True(endpoint.HasNestedQueues);
        Assert.NotNull(endpoint.IfExpandable);
    }

    [Fact]
    public void Opening_groups_shows_the_rest_of_each_name()
    {
        var browser = Build();

        browser.ToggleGroupCommand.Execute(Group(browser, "company.messages"));
        browser.ToggleGroupCommand.Execute(Group(browser, "workqueues.v1.salesorders.jobs"));
        browser.ToggleExpandCommand.Execute(browser.Rows.Single(r => r.Name.EndsWith("icreatejobticket", StringComparison.Ordinal)));
        browser.ToggleExpandCommand.Execute(browser.Rows.Single(r => r.Name == "rules.salesorder.change"));

        Assert.Equal(
        [
            "# Topics",
            "- company.messages (4)",
            "  - workqueues.v1.salesorders.jobs (2)",
            "    icanceljobticket",
            "    icreatejobticket",
            "      jobs-service",
            "  proofing.v1/icreatejobproof",
            "  v1/icreatejobproofresult",
            "# Queues",
            "+ productionlog (2)",
            "rules.salesorder.change",
            "  _error",
            "  _skipped",
            "sales_order_submit_workflow",
        ], Shape(browser));
        Assert.Equal(3 * SidebarRow.IndentStep, browser.Rows.Single(r => r.Name == "jobs-service").Indent);
    }

    [Fact]
    public void Closing_a_section_hides_its_rows()
    {
        var browser = Build();

        browser.ToggleGroupCommand.Execute(browser.Items.OfType<GroupRowViewModel>().First(g => g.IsSection));

        Assert.Equal(["# Topics", "# Queues", "+ productionlog (2)", "rules.salesorder.change", "sales_order_submit_workflow"], Shape(browser));
    }

    [Fact]
    public void Closed_groups_and_endpoints_add_up_dead_letters_and_failed_messages()
    {
        var browser = Build();
        var group = Group(browser, "company.messages");
        var section = browser.Items.OfType<GroupRowViewModel>().Single(g => g.IsSection && g.Label == "Topics");

        browser.Find(EntityPath.SubscriptionPath("company.messages.workqueues.v1.salesorders.jobs.icreatejobticket", "jobs-service"))!.Counts =
            new EntityRuntimeCounts(1, 7, 0, 0, T0);

        Assert.Equal(7, group.DeadLetters);
        Assert.Equal("7", group.DeadLetterText);
        Assert.Equal(7, section.DeadLetters);

        var endpoint = browser.Rows.Single(r => r.Name == "rules.salesorder.change");
        browser.Find(EntityPath.Queue("rules.salesorder.change_error"))!.Counts = new EntityRuntimeCounts(3, 0, 0, 0, T0);
        browser.Find(EntityPath.Queue("rules.salesorder.change_skipped"))!.Counts = new EntityRuntimeCounts(1, 0, 0, 0, T0);
        Assert.Equal("4 failed", endpoint.NestedFaultText);

        browser.ToggleExpandCommand.Execute(endpoint);
        Assert.False(endpoint.HasNestedFaults);
    }

    [Fact]
    public void Search_opens_only_groups_with_matches_and_clearing_restores_them()
    {
        var browser = Build();
        browser.ToggleGroupCommand.Execute(Group(browser, "productionlog"));

        browser.SearchText = "icanceljob";
        Assert.Equal(
        [
            "# Topics",
            "company.messages.workqueues.v1.salesorders.jobs.icanceljobticket",
        ], Shape(browser));

        browser.SearchText = "jobs-service";
        Assert.Equal(["# Topics", "company.messages.workqueues.v1.salesorders.jobs.icreatejobticket", "  jobs-service"], Shape(browser));

        browser.SearchText = string.Empty;
        Assert.Equal(
        [
            "# Topics",
            "+ company.messages (4)",
            "# Queues",
            "- productionlog (2)",
            "  start",
            "  stop",
            "rules.salesorder.change",
            "sales_order_submit_workflow",
        ], Shape(browser));
    }

    [Fact]
    public void Only_error_queues_shows_each_under_its_endpoint_greyed()
    {
        var browser = Build();

        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Only });

        Assert.Equal(["# Queues", "rules.salesorder.change", "  _error"], Shape(browser));
        Assert.True(browser.Rows[0].IsContext);
        Assert.Equal(1, browser.ShownCount);
    }

    [Fact]
    public void Reveal_opens_the_groups_around_an_entity_and_selects_it()
    {
        var browser = Build();
        var path = EntityPath.SubscriptionPath("company.messages.workqueues.v1.salesorders.jobs.icreatejobticket", "jobs-service");

        Assert.True(browser.Reveal(path));

        Assert.Equal(path, browser.SelectedRow?.Path);
        Assert.Contains(browser.SelectedRow, browser.Rows);
        Assert.True(Group(browser, "company.messages").IsExpanded);
        Assert.True(Group(browser, "workqueues.v1.salesorders.jobs").IsExpanded);

        Assert.True(browser.Reveal(EntityPath.Queue("rules.salesorder.change_skipped")));
        Assert.Equal("_skipped", browser.SelectedRow?.DisplayName);
    }

    [Fact]
    public void Layout_round_trips_and_flat_view_lists_full_names()
    {
        var browser = Build();
        var changes = 0;
        browser.LayoutChanged += (_, _) => changes++;
        browser.ToggleGroupCommand.Execute(Group(browser, "productionlog"));
        browser.ToggleExpandCommand.Execute(browser.Rows.Single(r => r.Name == "rules.salesorder.change"));
        var layout = browser.Layout;
        var tree = Shape(browser);

        browser.IsTreeView = false;
        Assert.Equal(3, changes);
        Assert.False(browser.Layout.Flat == false);
        Assert.DoesNotContain(browser.Items, r => r is GroupRowViewModel);
        Assert.Contains(browser.Rows, r => r.DisplayName == "productionlog.start");
        Assert.Contains(browser.Rows, r => r.DisplayName == "rules.salesorder.change_error");

        var restored = Build();
        restored.LayoutChanged += (_, _) => changes++;
        restored.SetLayout(layout);
        Assert.Equal(tree, Shape(restored));
        Assert.Equal(3, changes);

        restored.SetLayout(browser.Layout);
        Assert.False(restored.IsTreeView);
    }

    [Fact]
    public void Expand_all_and_collapse_all()
    {
        var browser = Build();

        browser.ExpandAllCommand.Execute(null);
        Assert.All(browser.Items.OfType<GroupRowViewModel>(), g => Assert.True(g.IsExpanded));
        Assert.Contains(browser.Rows, r => r.Name == "productionlog.stop");

        browser.CollapseAllCommand.Execute(null);
        Assert.Equal(["# Topics", "+ company.messages (4)", "# Queues", "+ productionlog (2)", "rules.salesorder.change", "sales_order_submit_workflow"], Shape(browser));
    }

    [Fact]
    public void Excluding_a_group_adds_a_pattern_for_its_prefix()
    {
        var browser = Build();

        browser.ExcludeGroupCommand.Execute(Group(browser, "productionlog"));

        Assert.Equal(["productionlog.*"], browser.ViewFilter.Exclude);
        Assert.DoesNotContain(browser.Items, r => r is GroupRowViewModel { Label: "productionlog" });
    }

    [Fact]
    public void Builds_a_large_namespace_quickly()
    {
        var browser = new EntityBrowserViewModel();
        var entities = Enumerable.Range(0, 5000)
            .Select(i => Queue($"company.messages.area{i % 40}.v{i % 3}.service{i}{(i % 3 == 0 ? "_error" : string.Empty)}"))
            .ToList();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        browser.Load(entities);
        browser.ExpandAllCommand.Execute(null);
        watch.Stop();

        Assert.Equal(5000, browser.Rows.Count);
        Assert.True(watch.ElapsedMilliseconds < 2000, $"Took {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task Main_window_saves_and_restores_the_layout_per_connection()
    {
        var store = new FakeProfileStore(new EmulatorProfile { Name = "Test" }, new EmulatorProfile { Name = "Other" });
        var connections = new FakeConnectionService(E.Queue("billing.eu"), E.Queue("billing.us"), E.Topic("order-events"));
        var layouts = new JsonSidebarLayoutStore(_dir.File("layouts.json"));
        var vm = new MainWindowViewModel(store, new InMemorySecretStore(), connections, new FakeDialogService(),
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), sidebarLayouts: layouts);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        vm.Browser.ToggleGroupCommand.Execute(vm.Browser.Items.OfType<GroupRowViewModel>().Single(g => g.Label == "billing"));
        Assert.Equal(3, vm.Browser.Rows.Count);

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);
        Assert.Single(vm.Browser.Rows); // its billing group is still closed

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[0]);
        Assert.Equal(3, vm.Browser.Rows.Count);
        Assert.Equal(["q:billing"], (await layouts.LoadAsync(vm.Profiles[0].Profile.Id, TestContext.Current.CancellationToken)).Open);
        layouts.Dispose();
    }

    [Fact]
    public void Search_lists_loose_matches_only_when_nothing_contains_the_text()
    {
        var browser = Build();

        // "prodlog" is only in "productionlog.*" as letters in order, so those loose matches are listed.
        browser.SearchText = "prodlog";
        Assert.Equal(["productionlog.start", "productionlog.stop"], browser.Rows.Select(r => r.Name).Order());

        // "stop" is in a name, so long names that merely hold s, t, o, p in order are left out.
        browser.SearchText = "stop";
        Assert.Equal(["productionlog.stop"], browser.Rows.Select(r => r.Name));
    }

    [Fact]
    public void Opening_a_group_inserts_its_rows_without_refilling_the_list()
    {
        var browser = Build();
        var changes = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        browser.Items.CollectionChanged += (_, e) => changes.Add(e.Action);
        var before = browser.Items.ToList();

        browser.ToggleGroupCommand.Execute(Group(browser, "productionlog"));

        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Add, System.Collections.Specialized.NotifyCollectionChangedAction.Add], changes);
        Assert.All(before, row => Assert.Contains(row, browser.Items));

        changes.Clear();
        browser.ToggleGroupCommand.Execute(Group(browser, "productionlog"));
        Assert.Equal(before, browser.Items);
        Assert.Equal([System.Collections.Specialized.NotifyCollectionChangedAction.Remove, System.Collections.Specialized.NotifyCollectionChangedAction.Remove], changes);
    }

    [Theory]
    [InlineData("abcde", "abXde")]
    [InlineData("abc", "abcxyz")]
    [InlineData("abcxyz", "abc")]
    [InlineData("abc", "xyz")]
    [InlineData("", "abc")]
    [InlineData("aab", "ab")]
    public void Sync_makes_a_list_equal_to_another(string from, string to)
    {
        var pool = "abcdefghijklmnopqrstuvwxyzX".ToDictionary(c => c, c => c.ToString());
        var target = new System.Collections.ObjectModel.ObservableCollection<string>(from.Select(c => pool[c]));

        EntityBrowserViewModel.Sync(target, [.. to.Select(c => pool[c])]);

        Assert.Equal(to.Select(c => c.ToString()), target);
    }
}
