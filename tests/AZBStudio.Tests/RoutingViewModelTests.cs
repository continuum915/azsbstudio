using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class RoutingViewModelTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly RoutingGraph _graph = new(SampleTopology.Build());

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Topic_shows_inbound_and_one_card_per_subscription()
    {
        var vm = new RoutingViewModel(EntityPath.TopicPath("orders"), _graph);

        Assert.Equal(["order-commands"], vm.Inbound.Select(i => i.Label));
        Assert.Equal(["audit", "big-orders", "billing", "eu-warehouse", "us-warehouse"], vm.Cards.Select(c => c.Entity.Path.Name));
        var eu = vm.Cards.Single(c => c.Entity.Path.Name == "eu-warehouse");
        Assert.Equal(["warehouse-eu", "shipping-notify", "notifications"], eu.Forward.Select(h => h.Link.Label));
        Assert.Equal([0, 1, 2], eu.Forward.Select(h => h.Depth));
        Assert.Equal("fans out to its subscriptions", eu.Forward[^1].Link.Note);
    }

    [Fact]
    public void Editing_the_test_message_updates_outcomes_live()
    {
        var vm = new RoutingViewModel(EntityPath.TopicPath("orders"), _graph);
        Assert.Equal("Lands in 1 place", vm.ResultSummary); // audit takes everything

        vm.SetFields("OrderPlaced", ("region", "EU"), ("total", "450"));

        Assert.Equal("Lands in 4 places", vm.ResultSummary);
        Assert.Contains(vm.Landings, l => l.Link.Path == EntityPath.SubscriptionPath("notifications", "email"));
        var us = vm.Cards.Single(c => c.Entity.Path.Name == "us-warehouse");
        Assert.True(us.IsNoMatch);
        Assert.Equal("region is 'EU', the rule needs 'US'", us.OutcomeReason);

        vm.Properties[0].Value = "US";
        Assert.True(us.IsMatch);
    }

    [Fact]
    public void Json_mode_reports_errors_and_disables_send()
    {
        var vm = new RoutingViewModel(EntityPath.TopicPath("orders"), _graph, new FakeMessageService(), new EmulatorProfile { Name = "Local" });
        vm.SetFields("OrderPlaced", ("region", "EU"));
        vm.IsJsonMode = true;
        Assert.Contains("\"region\": \"EU\"", vm.Json, StringComparison.Ordinal);
        Assert.True(vm.SendCommand.CanExecute(null));

        vm.Json = "{ broken";
        Assert.True(vm.HasJsonError);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.Json = """{ "ApplicationProperties": { "region": "US" } }""";
        Assert.False(vm.HasJsonError);
        Assert.Contains(vm.Landings, l => l.Link.Path.Name == "us-warehouse");
    }

    [Fact]
    public void Nothing_matches_warning()
    {
        var graph = new RoutingGraph(
        [
            EntityDescriptor.From(EntityPath.TopicPath("t"), new TopicSettings()),
            EntityDescriptor.From(EntityPath.SubscriptionPath("t", "s"), new SubscriptionSettings { Rules = [SampleTopology.Sql("r", "a = 1")] }),
        ]);
        var vm = new RoutingViewModel(EntityPath.TopicPath("t"), graph);
        Assert.True(vm.NothingMatches);
        vm.SetFields(null, ("a", "1"));
        Assert.False(vm.NothingMatches);
    }

    [Fact]
    public async Task Send_goes_to_the_parent_topic_for_a_subscription()
    {
        var messages = new FakeMessageService();
        var vm = new RoutingViewModel(EntityPath.SubscriptionPath("orders", "billing"), _graph, messages, new EmulatorProfile { Name = "Local" });
        vm.SetFields("OrderPlaced", ("total", "12"));
        Assert.Equal("Send to orders", vm.SendLabel);
        Assert.StartsWith("Reaches this subscription", vm.SelfOutcome, StringComparison.Ordinal);

        await vm.SendCommand.ExecuteAsync(null);

        var (path, sent) = Assert.Single(messages.Sent);
        Assert.Equal(EntityPath.TopicPath("orders"), path);
        Assert.Equal("OrderPlaced", sent.Subject);
        Assert.Equal(12L, sent.ApplicationProperties["total"]);
        Assert.StartsWith("Sent to orders", vm.SendStatus, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Send_failure_is_shown_inline()
    {
        var messages = new FakeMessageService { SendError = new InvalidOperationException("boom") };
        var vm = new RoutingViewModel(EntityPath.Queue("payments"), _graph, messages, new EmulatorProfile { Name = "Local" });
        await vm.SendCommand.ExecuteAsync(null);
        Assert.True(vm.SendFailed);
        Assert.StartsWith("Send failed.", vm.SendStatus, StringComparison.Ordinal);
    }

    [Fact]
    public void Read_only_profiles_cannot_send()
    {
        var vm = new RoutingViewModel(EntityPath.Queue("payments"), _graph, new FakeMessageService(), new AzureProfile { Name = "Prod", ReadOnly = true });
        Assert.False(vm.SendCommand.CanExecute(null));
        Assert.Equal("Read-only profile: sending is turned off", vm.SendDisabledReason);
    }

    [Fact]
    public void Queue_cards_show_forward_and_dead_letter_chains()
    {
        var vm = new RoutingViewModel(EntityPath.Queue("warehouse-eu"), _graph);
        var card = Assert.Single(vm.Cards);
        Assert.Equal(["shipping-notify", "notifications"], card.Forward.Select(h => h.Link.Label));
        Assert.Equal(["ops-deadletters"], card.DeadLetter.Select(h => h.Link.Label));
        Assert.Equal(["orders / eu-warehouse"], vm.Inbound.Select(i => i.Label));

        var plain = Assert.Single(new RoutingViewModel(EntityPath.Queue("payments"), _graph).Cards);
        Assert.Equal("Messages stay in this queue until they're received.", plain.EmptyText);
    }

    [Fact]
    public void Missing_forward_target_is_flagged_on_the_hop()
    {
        var graph = new RoutingGraph([EntityDescriptor.From(EntityPath.Queue("a"), new QueueSettings { ForwardTo = "gone" })]);
        var hop = Assert.Single(Assert.Single(new RoutingViewModel(EntityPath.Queue("a"), graph).Cards).Forward);
        Assert.True(hop.Link.IsMissing);
        Assert.Equal("doesn't exist", hop.Problem);
    }

    [Fact]
    public void Routing_map_lists_problems_topics_and_forwarding_queues()
    {
        var entities = SampleTopology.Build();
        entities.Add(EntityDescriptor.From(EntityPath.Queue("bridge"), new QueueSettings { ForwardTo = "gone" }));
        var map = new RoutingMapViewModel(new RoutingGraph(entities), entities);

        Assert.Equal("1 routing problem", map.ProblemsTitle);
        Assert.Equal(["notifications", "orders"], map.Topics.Select(t => t.Head.Label));
        var eu = map.Topics[1].Lines.Single(l => l.Entity.Label == "eu-warehouse");
        Assert.Equal("region = 'EU'", eu.Filter);
        Assert.Equal(["warehouse-eu", "shipping-notify", "notifications"], eu.Chain.Select(c => c.Label));
        Assert.Contains(map.Queues, q => q.Head.Label == "bridge" && q.Lines[0].Problem == "'gone' doesn't exist");
        Assert.Equal(1, map.QuietQueueCount); // payments
    }

    [Fact]
    public async Task Main_window_builds_routing_badges_and_navigates_from_links()
    {
        var entities = SampleTopology.Build();
        entities.Add(EntityDescriptor.From(EntityPath.Queue("bridge"), new QueueSettings { ForwardTo = "gone" }));
        var connections = new FakeConnectionService([.. entities]);
        var vm = new MainWindowViewModel(new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections, new FakeDialogService(), new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.Equal(1, vm.RoutingProblemCount);
        Assert.True(vm.Browser.Find(EntityPath.Queue("bridge"))!.HasProblem);

        vm.OpenRoutingMapCommand.Execute(null);
        Assert.True(vm.IsRoutingMapOpen);
        Assert.False(vm.ShowDetail);

        vm.RoutingMap!.OpenCommand.Execute(vm.RoutingMap.Topics[1].Lines.Single(l => l.Entity.Label == "billing").Entity);
        Assert.False(vm.IsRoutingMapOpen);
        Assert.Equal(EntityPath.SubscriptionPath("orders", "billing"), vm.Detail?.Path);
        Assert.NotNull(vm.Detail?.Routing);

        vm.Detail!.Routing!.OpenCommand.Execute(vm.Detail.Routing.Inbound[0]);
        Assert.Equal(EntityPath.TopicPath("orders"), vm.Detail?.Path);

        await vm.Detail!.Routing!.SendCommand.ExecuteAsync(null);
        Assert.Single(connections.Messages.Sent);
    }
}
