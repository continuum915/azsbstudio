using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Core.Visibility;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class HiddenEntitiesTests : IDisposable
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CachedEntity Cached(EntityPath path, EntitySettings? settings = null) =>
        new(new EntityDescriptor(path, settings?.ToJson() ?? "{}"), T0, T0, null);

    private static EntityBrowserViewModel Build()
    {
        var browser = new EntityBrowserViewModel();
        browser.Load(
        [
            Cached(EntityPath.TopicPath("orders"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("orders", "billing"), new SubscriptionSettings()),
            Cached(EntityPath.TopicPath("test-events"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("test-events", "audit"), new SubscriptionSettings()),
            Cached(EntityPath.Queue("billing"), new QueueSettings()),
            Cached(EntityPath.Queue("billing_error"), new QueueSettings()),
            Cached(EntityPath.Queue("billing_skipped"), new QueueSettings()),
            Cached(EntityPath.Queue("shipping_error"), new QueueSettings()),
        ]);
        return browser;
    }

    [Theory]
    [InlineData("*_error", "billing_error", true)]
    [InlineData("*_error", "billing", false)]
    [InlineData("*_ERROR", "billing_error", true)]
    [InlineData("bill?ng", "billing", true)]
    [InlineData("bill", "billing", false)]
    [InlineData("re:_(error|skipped)$", "billing_skipped", true)]
    [InlineData("re:^test", "billing", false)]
    [InlineData("# *_error", "billing_error", false)]
    public void Patterns_match_whole_names_ignoring_case(string pattern, string queue, bool hidden)
    {
        var filter = new HiddenEntityFilter(new HiddenEntityRules { Patterns = [pattern] });

        Assert.Equal(hidden, filter.IsHidden(EntityPath.Queue(queue)));
    }

    [Fact]
    public void MassTransit_box_hides_error_and_skipped_queues_only()
    {
        var filter = new HiddenEntityFilter(new HiddenEntityRules { HideMassTransitSideQueues = true });

        Assert.Equal("MassTransit error queue", filter.Reason(EntityPath.Queue("billing_error")));
        Assert.Equal("MassTransit skipped queue", filter.Reason(EntityPath.Queue("billing_skipped")));
        Assert.False(filter.IsHidden(EntityPath.Queue("billing")));
        Assert.False(filter.IsHidden(EntityPath.Queue("_error")));
        Assert.False(filter.IsHidden(EntityPath.TopicPath("billing_error")));
    }

    [Fact]
    public void Hiding_a_topic_hides_its_subscriptions()
    {
        var filter = new HiddenEntityFilter(HiddenEntityRules.None.WithPath(EntityPath.TopicPath("test-events"), hidden: true));

        Assert.True(filter.IsHiddenDirectly(EntityPath.TopicPath("test-events")));
        Assert.Equal("Topic test-events is hidden", filter.Reason(EntityPath.SubscriptionPath("test-events", "audit")));
        Assert.False(filter.IsHiddenDirectly(EntityPath.SubscriptionPath("test-events", "audit")));
    }

    [Fact]
    public void Invalid_regex_hides_nothing_and_is_reported()
    {
        var filter = new HiddenEntityFilter(new HiddenEntityRules { Patterns = ["re:([", "*_error"] });

        Assert.Equal(["re:(["], filter.InvalidPatterns);
        Assert.True(filter.IsHidden(EntityPath.Queue("billing_error")));
    }

    [Theory]
    [InlineData("orders_error", "*_error")]
    [InlineData("orders-test", "*-test")]
    [InlineData("contoso.orders.ordersubmitted", "contoso.orders.*")]
    [InlineData("orders", "orders")]
    public void Suggested_pattern_keeps_the_shared_part(string name, string expected) =>
        Assert.Equal(expected, HiddenEntityRules.SuggestPattern(name));

    [Fact]
    public void Browser_leaves_hidden_entities_out_until_show_hidden()
    {
        var browser = Build();
        browser.SetHideRules(new HiddenEntityRules { HideMassTransitSideQueues = true, Paths = ["test-events"] });

        Assert.Equal(["orders", "billing"], browser.Rows.Select(r => r.Name));
        Assert.Equal(5, browser.HiddenCount);
        Assert.Equal("5 hidden", browser.HiddenSummary);

        browser.ShowHidden = true;

        Assert.Equal(["orders", "test-events", "billing", "billing_error", "billing_skipped", "shipping_error"], browser.Rows.Select(r => r.Name));
        var error = browser.Rows.Single(r => r.Name == "billing_error");
        Assert.True(error.IsUserHidden);
        Assert.Contains(error.Tags, t => t is HiddenRowTag);
    }

    [Fact]
    public void Search_skips_hidden_entities()
    {
        var browser = Build();
        browser.SetHideRules(new HiddenEntityRules { Patterns = ["*_error"] });

        browser.SearchText = "billing";

        Assert.DoesNotContain(browser.Rows, r => r.Name == "billing_error");
        Assert.Contains(browser.Rows, r => r.Name == "billing_skipped");
    }

    [Fact]
    public void Revealing_a_hidden_entity_turns_on_show_hidden()
    {
        var browser = Build();
        browser.SetHideRules(new HiddenEntityRules { HideMassTransitSideQueues = true });

        Assert.True(browser.Reveal(EntityPath.Queue("billing_error")));

        Assert.True(browser.ShowHidden);
        Assert.Equal("billing_error", browser.SelectedRow?.Name);
    }

    [Fact]
    public void Hidden_subscriptions_dont_count_towards_a_topic()
    {
        var browser = Build();
        Assert.Equal(1, browser.Rows.Single(r => r.Name == "orders").SubscriptionCount);

        browser.SetHideRules(new HiddenEntityRules { Patterns = ["orders/subscriptions/*"] });

        Assert.Equal(0, browser.Rows.Single(r => r.Name == "orders").SubscriptionCount);
    }

    [Fact]
    public async Task Json_store_keeps_rules_per_profile()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        using (var store = new JsonHiddenEntityStore(_dir.File("hidden.json")))
        {
            await store.SaveAsync(a, new HiddenEntityRules { HideMassTransitSideQueues = true, Patterns = ["test-*"], Paths = ["orders"] }, TestContext.Current.CancellationToken);
            await store.SaveAsync(b, new HiddenEntityRules { Paths = ["billing"] }, TestContext.Current.CancellationToken);
            await store.DeleteProfileAsync(b, TestContext.Current.CancellationToken);
        }

        using var reopened = new JsonHiddenEntityStore(_dir.File("hidden.json"));
        var rules = await reopened.LoadAsync(a, TestContext.Current.CancellationToken);
        Assert.True(rules.HideMassTransitSideQueues);
        Assert.Equal(["test-*"], rules.Patterns);
        Assert.Equal(["orders"], rules.Paths);
        Assert.True((await reopened.LoadAsync(b, TestContext.Current.CancellationToken)).IsEmpty);
    }

    [Fact]
    public async Task Main_window_hides_saves_and_restores_per_profile()
    {
        var store = new FakeProfileStore(new EmulatorProfile { Name = "Local" }, new EmulatorProfile { Name = "Other" });
        var connections = new FakeConnectionService(E.Queue("billing"), E.Queue("billing_error"), E.Topic("order-events"));
        var hidden = new InMemoryHiddenEntityStore();
        var dialogs = new FakeDialogService();
        var vm = new MainWindowViewModel(store, new InMemorySecretStore(), connections, dialogs,
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), hiddenEntities: hidden);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        vm.HideMassTransitSideQueues = true;
        Assert.DoesNotContain(vm.Browser.Rows, r => r.Name == "billing_error");

        var topic = vm.Browser.Rows.Single(r => r.Name == "order-events");
        await vm.HideEntityCommand.ExecuteAsync(topic);
        Assert.Equal(["billing"], vm.Browser.Rows.Select(r => r.Name));
        Assert.Equal(["order-events"], vm.HiddenPaths);

        dialogs.PromptAnswer = "bill*";
        await vm.HideLikeCommand.ExecuteAsync(vm.Browser.Rows[0]);
        Assert.Empty(vm.Browser.Rows);
        Assert.Equal("bill*", vm.HidePatternsText);

        // Other profiles start with nothing hidden; switching back restores the rules.
        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[1]);
        Assert.Equal(3, vm.Browser.Rows.Count);
        Assert.False(vm.HideMassTransitSideQueues);
        await vm.SelectProfileCommand.ExecuteAsync(vm.Profiles[0]);
        Assert.Empty(vm.Browser.Rows);
        Assert.True(vm.HideMassTransitSideQueues);

        vm.HidePatternsText = string.Empty;
        Assert.True(vm.HidePatternsChanged);
        await vm.ApplyHidePatternsCommand.ExecuteAsync(null);
        await vm.UnhidePathCommand.ExecuteAsync("order-events");
        Assert.Equal(["order-events", "billing"], vm.Browser.Rows.Select(r => r.Name));
        Assert.True((await hidden.LoadAsync(vm.Profiles[0].Profile.Id, TestContext.Current.CancellationToken)).HideMassTransitSideQueues);
    }

    [Fact]
    public async Task Routing_map_and_live_counts_leave_hidden_entities_out()
    {
        var connections = new FakeConnectionService(E.Queue("billing"), E.Queue("billing_error"), E.Topic("order-events"));
        var vm = new MainWindowViewModel(new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections,
            new FakeDialogService(), new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.HideMassTransitSideQueues = true;

        vm.OpenDashboardCommand.Execute(null);
        Assert.DoesNotContain(vm.Dashboard!.AllRows, r => r.Path.Name == "billing_error");
        Assert.Equal(1, vm.Dashboard.HiddenCount);

        vm.Browser.ShowHidden = true;
        Assert.Contains(vm.Dashboard!.AllRows, r => r.Path.Name == "billing_error");

        vm.Browser.ShowHidden = false;
        vm.OpenRoutingMapCommand.Execute(null);
        Assert.Equal(1, vm.RoutingMap!.HiddenCount);
        vm.Dashboard?.Dispose();
    }
}
