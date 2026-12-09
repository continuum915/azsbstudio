using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public class EntityBrowserTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow;

    private static CachedEntity Cached(EntityPath path, EntitySettings? settings = null, DateTimeOffset? removed = null, bool hidden = false) =>
        new(new EntityDescriptor(path, settings?.ToJson() ?? "{}"), T0, T0, removed, hidden);

    private static readonly SubscriptionSettings EuSub = new()
    {
        ForwardTo = "warehouse-eu",
        Rules = [new RuleSettings("eu-only", FilterSettings.Sql("region = 'EU'"))],
    };

    /// <summary>A browser showing the flat list; the tree has its own tests (SidebarTreeTests).</summary>
    private static EntityBrowserViewModel Build()
    {
        var browser = new EntityBrowserViewModel { IsTreeView = false };
        browser.Load(
        [
            Cached(EntityPath.TopicPath("orders"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("orders", "eu-warehouse"), EuSub),
            Cached(EntityPath.SubscriptionPath("orders", "audit"), new SubscriptionSettings { Rules = [new RuleSettings("$Default", FilterSettings.True)] }),
            Cached(EntityPath.Queue("warehouse-eu"), new QueueSettings { ForwardTo = "shipping" }),
            Cached(EntityPath.Queue("shipping"), new QueueSettings()),
            Cached(EntityPath.Queue("legacy"), new QueueSettings(), removed: T0.AddHours(-2)),
            Cached(EntityPath.Queue("ancient"), new QueueSettings(), removed: T0.AddDays(-2), hidden: true),
        ]);
        return browser;
    }

    [Fact]
    public void Tree_lists_topics_then_queues_and_expands_subscriptions()
    {
        var browser = Build();

        Assert.Equal(["orders", "legacy", "shipping", "warehouse-eu"], browser.Rows.Select(r => r.Name));
        Assert.Equal(2, browser.Rows[0].SubscriptionCount);

        browser.ToggleExpandCommand.Execute(browser.Rows[0]);

        Assert.Equal(["orders", "audit", "eu-warehouse", "legacy", "shipping", "warehouse-eu"], browser.Rows.Select(r => r.Name));
        Assert.Equal(SidebarRow.IndentStep, browser.Rows[1].Indent);
    }

    [Fact]
    public void Rows_carry_filter_and_forward_tags()
    {
        var browser = Build();
        browser.ToggleExpandCommand.Execute(browser.Rows[0]);

        var eu = browser.Rows.Single(r => r.Name == "eu-warehouse");
        Assert.Equal("SQL", eu.FilterTag);
        Assert.Equal("→ warehouse-eu", eu.ForwardTag);
        Assert.Equal("All", browser.Rows.Single(r => r.Name == "audit").FilterTag);
    }

    [Fact]
    public void Rows_build_tags_and_optional_parts_only_when_needed()
    {
        var browser = Build();
        browser.ToggleExpandCommand.Execute(browser.Rows[0]);

        var eu = browser.Rows.Single(r => r.Name == "eu-warehouse");
        Assert.Collection(
            eu.Tags,
            t => Assert.Equal(new FilterRowTag("SQL"), t),
            t => Assert.Equal(new ForwardRowTag("→ warehouse-eu"), t));
        Assert.Same(eu, eu.IfTagged);
        Assert.Null(eu.IfTopic);
        Assert.Null(eu.IfRemoved);

        var shipping = new EntityRowViewModel(Cached(EntityPath.Queue("shipping"), new QueueSettings()));
        Assert.Empty(shipping.Tags);
        Assert.Null(shipping.IfTagged);

        var changed = new List<string?>();
        shipping.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        shipping.IsNew = true;
        Assert.Contains(nameof(EntityRowViewModel.Tags), changed);
        Assert.Contains(nameof(EntityRowViewModel.IfTagged), changed);
        Assert.IsType<NewRowTag>(Assert.Single(shipping.Tags));

        var orders = browser.Rows.Single(r => r.Name == "orders");
        Assert.Same(orders, orders.IfTopic);

        var legacy = new EntityRowViewModel(Cached(EntityPath.Queue("legacy"), new QueueSettings(), removed: T0));
        Assert.Same(legacy, legacy.IfRemoved);
        Assert.IsType<RemovedRowTag>(Assert.Single(legacy.Tags));
    }

    [Fact]
    public void Search_finds_rule_expressions_and_forward_targets_with_a_hint()
    {
        var browser = Build();

        browser.SearchText = "region";
        var hit = Assert.Single(browser.Rows);
        Assert.Equal("orders/subscriptions/eu-warehouse", hit.DisplayName);
        Assert.Equal("filter: region = 'EU'", hit.MatchHint);

        browser.SearchText = "shipping";
        Assert.Contains(browser.Rows, r => r.Name == "warehouse-eu" && r.MatchHint == "forwards to shipping");
    }

    [Fact]
    public void Forwarding_chip_lists_entities_that_forward()
    {
        var browser = Build();

        browser.Filter = BrowserFilter.Forwarding;

        Assert.Equal(["orders/subscriptions/eu-warehouse", "warehouse-eu"], browser.Rows.Select(r => r.DisplayName));
    }

    [Fact]
    public void Recently_removed_includes_hidden_rows_newest_first()
    {
        var browser = Build();

        browser.SelectedChip = EntityBrowserViewModel.Chips.Single(c => c.Filter == BrowserFilter.RecentlyRemoved);

        Assert.Equal(["legacy", "ancient"], browser.Rows.Select(r => r.Name));
        Assert.Equal(1, browser.RemovedCount - 1);
    }

    [Fact]
    public void Dead_letter_chip_uses_known_counts()
    {
        var browser = Build();
        browser.Find(EntityPath.Queue("shipping"))!.Counts = new EntityRuntimeCounts(3, 2, 0, 0, T0);

        browser.Filter = BrowserFilter.DeadLetters;

        Assert.Equal("shipping", Assert.Single(browser.Rows).Name);
    }

    [Fact]
    public void Reload_keeps_selection_and_flags_added_rows()
    {
        var browser = Build();
        browser.SelectedRow = browser.Rows.Single(r => r.Name == "shipping");

        browser.Load(
            [Cached(EntityPath.Queue("shipping"), new QueueSettings()), Cached(EntityPath.Queue("fresh"), new QueueSettings())],
            new EntityCacheDiff([EntityPath.Queue("fresh")], [], []));

        Assert.Equal("shipping", browser.SelectedRow?.Name);
        Assert.True(browser.Find(EntityPath.Queue("fresh"))!.IsNew);
    }

    [Fact]
    public void Load_without_a_diff_keeps_new_flags()
    {
        var browser = Build();
        browser.Load(
            [Cached(EntityPath.Queue("shipping"), new QueueSettings()), Cached(EntityPath.Queue("fresh"), new QueueSettings())],
            new EntityCacheDiff([EntityPath.Queue("fresh")], [], []));

        // An edit or recreate reloads the cache without a diff.
        browser.Load([Cached(EntityPath.Queue("shipping"), new QueueSettings { MaxDeliveryCount = 3 }), Cached(EntityPath.Queue("fresh"), new QueueSettings())]);

        Assert.True(browser.Find(EntityPath.Queue("fresh"))!.IsNew);
        Assert.False(browser.Find(EntityPath.Queue("shipping"))!.IsNew);
    }

    [Fact]
    public void A_full_sync_diff_clears_new_flags_it_does_not_repeat()
    {
        var browser = Build();
        browser.Load(
            [Cached(EntityPath.Queue("shipping"), new QueueSettings()), Cached(EntityPath.Queue("fresh"), new QueueSettings())],
            new EntityCacheDiff([EntityPath.Queue("fresh")], [], []));

        browser.Load(
            [Cached(EntityPath.Queue("shipping"), new QueueSettings()), Cached(EntityPath.Queue("fresh"), new QueueSettings())],
            EntityCacheDiff.Empty);

        Assert.False(browser.Find(EntityPath.Queue("fresh"))!.IsNew);
    }

    [Fact]
    public void A_scoped_diff_changes_new_flags_only_inside_its_scope()
    {
        var browser = Build();
        IReadOnlyList<CachedEntity> all =
        [
            Cached(EntityPath.TopicPath("orders"), new TopicSettings()),
            Cached(EntityPath.SubscriptionPath("orders", "audit"), new SubscriptionSettings()),
            Cached(EntityPath.SubscriptionPath("orders", "late"), new SubscriptionSettings()),
            Cached(EntityPath.Queue("fresh"), new QueueSettings()),
        ];
        browser.Load(all, new EntityCacheDiff([EntityPath.Queue("fresh")], [], []));

        // Refreshing topic "orders" finds a new subscription; the queue outside the scope keeps its flag.
        browser.Load(
            all,
            new EntityCacheDiff([EntityPath.SubscriptionPath("orders", "late")], [], []),
            p => p.Name == "orders" || p.Topic == "orders");

        Assert.True(browser.Find(EntityPath.Queue("fresh"))!.IsNew);
        Assert.True(browser.Find(EntityPath.SubscriptionPath("orders", "late"))!.IsNew);
        Assert.False(browser.Find(EntityPath.SubscriptionPath("orders", "audit"))!.IsNew);
    }

    [Fact]
    public void First_load_into_an_empty_browser_flags_nothing_new()
    {
        var browser = new EntityBrowserViewModel();
        browser.Load(
            [Cached(EntityPath.Queue("a"), new QueueSettings()), Cached(EntityPath.Queue("b"), new QueueSettings())],
            new EntityCacheDiff([EntityPath.Queue("a"), EntityPath.Queue("b")], [], []));

        Assert.DoesNotContain(browser.Rows, r => r.IsNew);
    }

    [Fact]
    public void Settings_round_trip_through_json()
    {
        var json = EuSub.ToJson();

        var back = Assert.IsType<SubscriptionSettings>(EntitySettings.FromJson(json));

        Assert.Equal("warehouse-eu", back.ForwardTo);
        Assert.Equal("region = 'EU'", back.Rules.Single().Filter.SqlExpression);
        Assert.Null(EntitySettings.FromJson("{}"));
    }

    [Theory]
    [InlineData("sb://contoso.servicebus.windows.net/warehouse-eu", "warehouse-eu")]
    [InlineData("https://contoso.servicebus.windows.net/a/b", "a/b")]
    [InlineData("plain", "plain")]
    [InlineData("", null)]
    public void Forward_targets_are_normalized(string raw, string? expected)
    {
        Assert.Equal(expected, EntitySettings.NormalizeForwardTarget(raw));
    }
}
