using AZBStudio.Core.Entities;
using AZBStudio.Core.Routing;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public class RoutingGraphTests
{
    private static TestMessage Msg(string? subject = null, params (string Key, object? Value)[] props) =>
        new() { Subject = subject, Properties = props.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) };

    [Fact]
    public void Inbound_lists_forwards_and_dead_letter_forwards()
    {
        var graph = new RoutingGraph(SampleTopology.Build());

        Assert.Equal([new InboundEdge(EntityPath.Queue("order-commands"), EdgeKind.Forward)], graph.Inbound("orders"));
        Assert.Equal(
            [new InboundEdge(EntityPath.Queue("warehouse-eu"), EdgeKind.DeadLetter), new InboundEdge(EntityPath.Queue("warehouse-us"), EdgeKind.DeadLetter)],
            graph.Inbound("ops-deadletters"));
        Assert.Empty(graph.Inbound("payments"));
    }

    [Fact]
    public void Follow_walks_the_chain()
    {
        var graph = new RoutingGraph(SampleTopology.Build());
        var chain = graph.Follow(EntityPath.SubscriptionPath("orders", "eu-warehouse"));
        Assert.Equal(["warehouse-eu", "shipping-notify", "notifications"], chain.Hops);
        Assert.Equal(ChainEnd.Holds, chain.End);

        Assert.True(graph.Follow(EntityPath.Queue("payments")).IsEmpty);
        Assert.Equal(["ops-deadletters"], graph.Follow(EntityPath.Queue("warehouse-us"), EdgeKind.DeadLetter).Hops);
    }

    [Fact]
    public void Follow_flags_loops_missing_targets_and_long_chains()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.Queue("a"), new QueueSettings { ForwardTo = "b" }),
            EntityDescriptor.From(EntityPath.Queue("b"), new QueueSettings { ForwardTo = "a" }),
            EntityDescriptor.From(EntityPath.Queue("c"), new QueueSettings { ForwardTo = "sb://host.servicebus.windows.net/gone" }),
            EntityDescriptor.From(EntityPath.Queue("q1"), new QueueSettings { ForwardTo = "q2" }),
            EntityDescriptor.From(EntityPath.Queue("q2"), new QueueSettings { ForwardTo = "q3" }),
            EntityDescriptor.From(EntityPath.Queue("q3"), new QueueSettings { ForwardTo = "q4" }),
            EntityDescriptor.From(EntityPath.Queue("q4"), new QueueSettings { ForwardTo = "q5" }),
            EntityDescriptor.From(EntityPath.Queue("q5"), new QueueSettings { ForwardTo = "q6" }),
            EntityDescriptor.From(EntityPath.Queue("q6"), new QueueSettings()),
        ]);

        Assert.Equal(ChainEnd.Loop, graph.Follow(EntityPath.Queue("a")).End);
        var missing = graph.Follow(EntityPath.Queue("c"));
        Assert.Equal(ChainEnd.Missing, missing.End);
        Assert.Equal("gone", missing.MissingTarget);
        Assert.Equal(ChainEnd.TooManyHops, graph.Follow(EntityPath.Queue("q1")).End);
        Assert.Equal(ChainEnd.Holds, graph.Follow(EntityPath.Queue("q2")).End);
    }

    [Fact]
    public void Route_test_fans_out_and_follows_forwards()
    {
        var graph = new RoutingGraph(SampleTopology.Build());
        var result = graph.Test(EntityPath.TopicPath("orders"), Msg("OrderPlaced", ("region", "EU"), ("total", 450L)));

        var landed = result.Landings.Select(l => l.Destination.ToString()).Order(StringComparer.Ordinal).ToList();
        Assert.Equal(
            ["notifications/subscriptions/email", "orders/subscriptions/audit", "orders/subscriptions/big-orders", "orders/subscriptions/billing"],
            landed);
        Assert.Equal("Lands in 4 places", result.Summary);

        var email = result.Landings.Single(l => l.Destination.Name == "email");
        Assert.Equal(["orders", "orders/subscriptions/eu-warehouse", "warehouse-eu", "shipping-notify", "notifications"], email.Via.Select(v => v.ToString()));

        var us = result.Evaluations.Single(e => e.Subscription.Name == "us-warehouse");
        Assert.Equal(FilterOutcome.NoMatch, us.Outcome);
        Assert.Equal("Region is 'EU', the rule needs 'US'", us.Reason);
    }

    [Fact]
    public void Route_test_applies_rule_actions_before_forwarding()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("t"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("t", "tag"), new SubscriptionSettings { ForwardTo = "t2", Rules = [SampleTopology.Sql("r", "1=1", "SET tier = 'gold'")] }),
            EntityDescriptor.From(EntityPath.TopicPath("t2"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("t2", "gold"), new SubscriptionSettings { Rules = [SampleTopology.Sql("g", "tier = 'gold'")] }),
        ]);

        var result = graph.Test(EntityPath.TopicPath("t"), Msg());
        Assert.Equal("t2/subscriptions/gold", Assert.Single(result.Landings).Destination.ToString());
    }

    [Fact]
    public void Route_test_reports_nothing_matches()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("t"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("t", "s"), new SubscriptionSettings { Rules = [SampleTopology.Sql("r", "a = 1")] }),
        ]);

        var result = graph.Test(EntityPath.TopicPath("t"), Msg());
        Assert.Equal(0, result.LandsCount);
        Assert.Equal("Nothing matches, so this message would be dropped", result.Summary);
    }

    [Fact]
    public void Route_test_to_a_queue_follows_its_forward()
    {
        var graph = new RoutingGraph(SampleTopology.Build());
        var result = graph.Test(EntityPath.Queue("order-commands"), Msg(null, ("region", "US")));
        Assert.Contains(result.Landings, l => l.Destination == EntityPath.SubscriptionPath("orders", "us-warehouse"));
        Assert.All(result.Landings, l => Assert.Equal(EntityPath.Queue("order-commands"), l.Via[0]));
    }

    [Fact]
    public void Route_test_marks_lost_copies()
    {
        var graph = new RoutingGraph([EntityDescriptor.From(EntityPath.Queue("a"), new QueueSettings { ForwardTo = "gone" })]);
        var result = graph.Test(EntityPath.Queue("a"), Msg());
        var landing = Assert.Single(result.Landings);
        Assert.True(landing.IsLost);
        Assert.Equal("Lost on the way", result.Summary);
    }

    [Fact]
    public void Problems_cover_broken_forwards_dead_subscriptions_and_dead_letters()
    {
        var entities = SampleTopology.Build();
        entities.Add(EntityDescriptor.From(EntityPath.Queue("broken"), new QueueSettings { ForwardTo = "deleted-queue", ForwardDeadLetteredMessagesTo = "nowhere" }));
        entities.Add(EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "muted"), new SubscriptionSettings { Rules = [new RuleSettings("off", FilterSettings.False)] }));
        entities.Add(EntityDescriptor.From(EntityPath.SubscriptionPath("orders", "empty"), new SubscriptionSettings()));
        entities.Add(EntityDescriptor.From(EntityPath.TopicPath("lonely"), new TopicSettings()));
        var graph = new RoutingGraph(entities);

        var counts = new Dictionary<EntityPath, EntityRuntimeCounts>
        {
            [EntityPath.Queue("warehouse-us")] = new(0, 12, 0, 0, DateTimeOffset.UtcNow),
        };
        var problems = graph.Problems(p => counts.GetValueOrDefault(p));

        Assert.Equal(
            [
                "broken: Dead letters go to 'nowhere', which doesn't exist",
                "broken: Forwards to 'deleted-queue', which doesn't exist",
                "lonely: Has no subscriptions, so messages sent here are dropped",
                "orders/subscriptions/empty: Has no rules, so it never receives messages",
                "orders/subscriptions/muted: Only has FALSE filters, so it never receives messages",
                "warehouse-us: 12 dead-lettered messages",
            ],
            problems.Select(p => $"{p.Entity}: {p.Message}").ToList());
        Assert.Equal(ProblemSeverity.Error, problems[0].Severity);
    }
}
