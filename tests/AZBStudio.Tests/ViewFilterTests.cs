using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class ViewFilterTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CachedEntity Cached(EntityPath path, EntitySettings? settings = null) =>
        new(new EntityDescriptor(path, settings?.ToJson() ?? "{}"), T0, T0, null);

    /// <summary>A browser showing the flat list; the tree has its own tests (SidebarTreeTests).</summary>
    private static EntityBrowserViewModel Build()
    {
        var browser = new EntityBrowserViewModel { IsTreeView = false };
        browser.Load(
        [
            Cached(EntityPath.TopicPath("orders"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("orders", "billing"), new SubscriptionSettings { ForwardTo = "billing" }),
            Cached(EntityPath.TopicPath("test-events"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("test-events", "audit"), new SubscriptionSettings()),
            Cached(EntityPath.Queue("billing"), new QueueSettings()),
            Cached(EntityPath.Queue("billing_error"), new QueueSettings()),
            Cached(EntityPath.Queue("billing_skipped"), new QueueSettings()),
            Cached(EntityPath.Queue("shipping_error"), new QueueSettings()),
        ]);
        return browser;
    }

    private static List<string> Names(EntityBrowserViewModel browser) => [.. browser.Rows.Select(r => r.Name)];

    [Theory]
    [InlineData("*_error", "billing_error", true)]
    [InlineData("*_error", "billing", false)]
    [InlineData("*_ERROR", "billing_error", true)]
    [InlineData("bill?ng", "billing", true)]
    [InlineData("bill", "billing", false)]
    [InlineData("re:_(error|skipped)$", "billing_skipped", true)]
    [InlineData("re:^test", "billing", false)]
    [InlineData("# *_error", "billing_error", false)]
    public void Exclude_patterns_match_whole_names_ignoring_case(string pattern, string queue, bool excluded)
    {
        var eval = new EntityFilterEvaluator(new EntityViewFilter { Exclude = [pattern] });

        Assert.Equal(excluded, !eval.Passes(EntityPath.Queue(queue), null, null));
    }

    [Theory]
    [InlineData("orders_error", QueueRole.Error)]
    [InlineData("orders_SKIPPED", QueueRole.Skipped)]
    [InlineData("_error", QueueRole.Endpoint)]
    [InlineData("orders", QueueRole.Endpoint)]
    public void Queue_role_comes_from_the_name(string name, QueueRole role) => Assert.Equal(role, EntityViewFilter.RoleOf(name));

    [Fact]
    public void Invalid_regex_matches_nothing_and_is_reported()
    {
        var eval = new EntityFilterEvaluator(new EntityViewFilter { Exclude = ["re:([", "*_error"] });

        Assert.Equal(["re:(["], eval.InvalidPatterns);
        Assert.False(eval.Passes(EntityPath.Queue("billing_error"), null, null));
        Assert.True(eval.Passes(EntityPath.Queue("billing"), null, null));
    }

    [Theory]
    [InlineData("orders_error", "*_error")]
    [InlineData("orders-test", "*-test")]
    [InlineData("contoso.orders.ordersubmitted", "contoso.orders.*")]
    [InlineData("orders", "orders")]
    public void Suggested_pattern_keeps_the_shared_part(string name, string expected) =>
        Assert.Equal(expected, EntityViewFilter.SuggestPattern(name));

    [Fact]
    public void Hiding_error_queues_keeps_everything_else()
    {
        var browser = Build();

        browser.ErrorsMode = EntityBrowserViewModel.RoleModes.Single(m => m.Mode == RoleMode.Hide);

        Assert.Equal(["orders", "test-events", "billing", "billing_skipped"], Names(browser));
        Assert.Equal("Showing 6 of 8", browser.ShowingText);
        Assert.Equal("Error queues: hidden", Assert.Single(browser.Pills).Text);
    }

    [Fact]
    public void Only_error_queues_drops_topics_and_subscriptions()
    {
        var browser = Build();

        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Only });

        Assert.Equal(["billing_error", "shipping_error"], Names(browser));
    }

    [Fact]
    public void Only_two_roles_lists_both()
    {
        var browser = Build();

        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Only, Skipped = RoleMode.Only });

        Assert.Equal(["billing_error", "billing_skipped", "shipping_error"], Names(browser));
    }

    [Fact]
    public void Topic_filtered_out_stays_as_context_for_its_subscriptions()
    {
        var browser = Build();
        browser.ShowTopics = false;
        browser.ShowQueues = false;

        var orders = browser.Rows.Single(r => r.Name == "orders");
        Assert.True(orders.IsContext);
        browser.ToggleExpandCommand.Execute(orders);

        Assert.Equal(["orders", "billing", "test-events"], Names(browser));
        Assert.False(browser.Rows[1].IsContext);
        Assert.Equal("Only subscriptions", Assert.Single(browser.Pills).Text);
    }

    [Fact]
    public void Chips_set_type_and_state_and_keep_roles()
    {
        var browser = Build();
        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide });

        browser.Filter = BrowserFilter.Queues;

        Assert.Equal(["billing", "billing_skipped"], Names(browser));
        Assert.Equal(BrowserFilter.Queues, browser.SelectedChip?.Filter);
        Assert.Equal(RoleMode.Hide, browser.ViewFilter.Errors);

        browser.ShowTopics = true;
        Assert.Null(browser.SelectedChip);

        browser.Filter = BrowserFilter.Forwarding;
        Assert.Equal(["orders/subscriptions/billing"], browser.Rows.Select(r => r.DisplayName));
    }

    [Fact]
    public void Removing_a_pill_undoes_that_filter_only()
    {
        var browser = Build();
        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide, Exclude = ["test-*"] });
        Assert.Equal(2, browser.Pills.Count);

        browser.RemovePillCommand.Execute(browser.Pills.Single(p => p.Key == "exclude"));

        Assert.Equal(RoleMode.Hide, browser.ViewFilter.Errors);
        Assert.Empty(browser.ViewFilter.Exclude);
        Assert.Contains("test-events", Names(browser));
    }

    [Fact]
    public void Patterns_apply_only_when_asked_and_reset_clears_everything()
    {
        var browser = Build();
        browser.IncludeText = "bill*";
        Assert.True(browser.PatternsChanged);
        Assert.Equal(6, browser.Rows.Count);

        browser.ApplyPatternsCommand.Execute(null);

        // The "billing" subscription matches too, so its topic stays as greyed context.
        Assert.Equal(["orders", "billing", "billing_error", "billing_skipped"], Names(browser));
        Assert.True(browser.Rows[0].IsContext);
        Assert.False(browser.PatternsChanged);

        browser.ResetFilterCommand.Execute(null);
        Assert.True(browser.ViewFilter.IsDefault);
        Assert.Equal(string.Empty, browser.IncludeText);
    }

    [Fact]
    public void Search_stays_inside_the_filter_and_offers_the_rest()
    {
        var browser = Build();
        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide });

        browser.SearchText = "billing";

        Assert.DoesNotContain(browser.Rows, r => r.Name == "billing_error");
        Assert.Equal(1, browser.FilteredOutMatches);

        browser.ShowFilteredMatchesCommand.Execute(null);
        Assert.Contains(browser.Rows, r => r.Name == "billing_error");

        browser.SearchText = "billin";
        Assert.DoesNotContain(browser.Rows, r => r.Name == "billing_error");
    }

    [Fact]
    public void Revealing_a_filtered_out_entity_lists_it_tagged_without_changing_the_filter()
    {
        var browser = Build();
        browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide });

        Assert.True(browser.Reveal(EntityPath.Queue("billing_error")));

        Assert.Equal("billing_error", browser.SelectedRow?.Name);
        Assert.Equal("filtered out", browser.SelectedRow?.FilterNote);
        Assert.Equal(RoleMode.Hide, browser.ViewFilter.Errors);
    }

    [Fact]
    public void Hidden_entities_leave_until_show_hidden_and_a_topic_takes_its_subscriptions()
    {
        var browser = Build();
        browser.UpdateViewFilter(f => f.WithHidden(EntityPath.TopicPath("test-events"), hidden: true).WithHidden(EntityPath.Queue("billing_skipped"), hidden: true));

        Assert.DoesNotContain("test-events", Names(browser));
        Assert.DoesNotContain("billing_skipped", Names(browser));
        Assert.Equal(3, browser.HiddenCount);
        Assert.Equal(["billing_skipped", "test-events"], browser.HiddenPaths);

        browser.ShowHidden = true;
        var skipped = browser.Rows.Single(r => r.Name == "billing_skipped");
        Assert.True(skipped.IsUserHidden);
        Assert.Contains(skipped.Tags, t => t is HiddenRowTag { Text: "hidden" });

        browser.UnhidePathCommand.Execute("test-events");
        Assert.Single(browser.ViewFilter.Hidden);
    }

    [Fact]
    public async Task Json_store_keeps_filters_per_profile()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        using (var store = new JsonViewFilterStore(_dir.File("filters.json")))
        {
            await store.SaveAsync(a, new EntityViewFilter { Errors = RoleMode.Hide, ShowQueues = false, Exclude = ["test-*"], Hidden = ["orders"] }, ct);
            await store.SaveAsync(b, new EntityViewFilter { Skipped = RoleMode.Only }, ct);
            await store.DeleteProfileAsync(b, ct);
        }

        Assert.Contains("\"hide\"", await File.ReadAllTextAsync(_dir.File("filters.json"), ct), StringComparison.Ordinal);
        using var reopened = new JsonViewFilterStore(_dir.File("filters.json"));
        var filter = await reopened.LoadAsync(a, ct);
        Assert.Equal(RoleMode.Hide, filter.Errors);
        Assert.False(filter.ShowQueues);
        Assert.True(filter.ShowTopics);
        Assert.Equal(["test-*"], filter.Exclude);
        Assert.Equal(["orders"], filter.Hidden);
        Assert.True((await reopened.LoadAsync(b, ct)).IsDefault);
    }

    [Fact]
    public async Task Main_window_saves_and_restores_the_filter_per_connection()
    {
        var store = new FakeProfileStore(new EmulatorProfile { Name = "Test" }, new EmulatorProfile { Name = "Other" });
        var connections = new FakeConnectionService(E.Queue("billing"), E.Queue("billing_error"), E.Topic("order-events"));
        var filters = new InMemoryViewFilterStore();
        var dialogs = new FakeDialogService();
        var vm = new MainWindowViewModel(store, new InMemorySecretStore(), connections, dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), viewFilters: filters);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        vm.Browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide });
        vm.HideEntityCommand.Execute(vm.Browser.Rows.Single(r => r.Name == "order-events"));
        Assert.Equal(["billing"], Names(vm.Browser));

        dialogs.PromptAnswer = "bill*";
        await vm.ExcludeLikeCommand.ExecuteAsync(vm.Browser.Rows[0]);
        Assert.Empty(vm.Browser.Rows);
        Assert.Equal("bill*", vm.Browser.ExcludeText);

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);
        Assert.Equal(3, vm.Browser.ShownCount);
        Assert.True(vm.Browser.ViewFilter.IsDefault);

        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[0]);
        Assert.Empty(vm.Browser.Rows);
        Assert.Equal(RoleMode.Hide, vm.Browser.ViewFilter.Errors);
        Assert.Equal(["order-events"], vm.Browser.ViewFilter.Hidden);
        Assert.Equal(RoleMode.Hide, (await filters.LoadAsync(vm.Profiles[0].Profile.Id, TestContext.Current.CancellationToken)).Errors);
    }

    [Fact]
    public async Task Live_counts_follow_the_filter_and_the_routing_map_does_not()
    {
        var connections = new FakeConnectionService(E.Queue("billing"), E.Queue("billing_error"), E.Topic("order-events"));
        var vm = new MainWindowViewModel(new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections,
            new FakeDialogService(), new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.Browser.UpdateViewFilter(f => f with { Errors = RoleMode.Hide });

        vm.OpenDashboardCommand.Execute(null);
        Assert.DoesNotContain(vm.Dashboard!.AllRows, r => r.Path.Name == "billing_error");
        Assert.Equal(1, vm.Dashboard.HiddenCount);

        vm.Browser.UpdateViewFilter(f => f with { Errors = RoleMode.Only });
        Assert.Equal(["billing_error"], vm.Dashboard!.AllRows.Select(r => r.Path.Name));

        vm.OpenRoutingMapCommand.Execute(null);
        Assert.Contains(vm.RoutingMap!.Queues.Concat(vm.RoutingMap.Topics), s => s.Head.Path.Name == "order-events");
    }
}
