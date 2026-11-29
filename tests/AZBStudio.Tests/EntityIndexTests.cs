using System.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Search;

namespace AZBStudio.Tests;

public class EntityIndexTests
{
    private static EntityIndex Build(params EntityPath[] paths)
    {
        var index = new EntityIndex();
        index.Replace(paths);
        return index;
    }

    [Fact]
    public void Empty_query_returns_all_sorted()
    {
        var index = Build(EntityPath.Queue("b"), EntityPath.Queue("a"));

        Assert.Equal(["a", "b"], index.Search("").Select(p => p.ToString()));
    }

    [Fact]
    public void Substring_matches_rank_before_fuzzy_matches()
    {
        var index = Build(
            EntityPath.Queue("orders-retry"),
            EntityPath.Queue("o-r-d-e-r-s"),
            EntityPath.SubscriptionPath("events", "orders"));

        var results = index.Search("orders").Select(p => p.ToString()).ToList();

        Assert.Equal(["orders-retry", "events/subscriptions/orders", "o-r-d-e-r-s"], results);
    }

    [Fact]
    public void Search_is_case_insensitive()
    {
        var index = Build(EntityPath.Queue("Billing"));

        Assert.Single(index.Search("BILL"));
    }

    [Fact]
    public void Search_over_1000_entities_is_fast()
    {
        var paths = Enumerable.Range(0, 1000).Select(i => EntityPath.Queue($"service-{i:D4}-queue")).ToArray();
        var index = Build(paths);

        index.Search("svc9"); // warm up
        var stopwatch = Stopwatch.StartNew();
        var results = index.Search("svc9");
        stopwatch.Stop();

        Assert.NotEmpty(results);
        Assert.True(stopwatch.ElapsedMilliseconds < 50, $"Search took {stopwatch.ElapsedMilliseconds} ms");
    }
}
