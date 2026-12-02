using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

public sealed class DashboardAndTemplatesTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly Dictionary<EntityPath, EntityRuntimeCounts> _counts = [];
    private readonly HashSet<EntityPath> _failing = [];

    public void Dispose() => _dir.Dispose();

    private static EntityRowViewModel Row(EntityDescriptor d) => new(new CachedEntity(d, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null));

    private static EntityRuntimeCounts C(long active, long dead, long scheduled = 0) => new(active, dead, scheduled, 0, DateTimeOffset.UtcNow);

    private Task<EntityRuntimeCounts> Fetch(EntityPath path, CancellationToken cancellationToken) =>
        _failing.Contains(path)
            ? Task.FromException<EntityRuntimeCounts>(new InvalidOperationException("boom"))
            : Task.FromResult(_counts.GetValueOrDefault(path) ?? C(0, 0));

    private DashboardViewModel Dashboard(Action<EntityPath>? navigate = null) => new(
        [Row(E.Queue("orders")), Row(E.Queue("payments")), Row(E.Topic("events")), Row(E.Sub("events", "audit"))],
        RuntimeCountsBatch.FromSingle(Fetch),
        navigate);

    [Fact]
    public async Task Lists_queues_subscriptions_and_topics_with_totals()
    {
        _counts[EntityPath.Queue("orders")] = C(5, 2, 1);
        _counts[EntityPath.SubscriptionPath("events", "audit")] = C(3, 0);
        using var vm = Dashboard();

        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.Equal(4, vm.AllRows.Count); // the topic is listed for its scheduled count
        Assert.Equal(8, vm.TotalActive);
        Assert.Equal(2, vm.TotalDeadLetter);
        Assert.Equal(1, vm.TotalScheduled);
        Assert.Equal(1, vm.EntitiesWithDeadLetters);
        Assert.Equal("orders", vm.Rows[0].Name); // most dead letters first
        Assert.Equal("events / audit", vm.Rows[1].Name);
        Assert.NotNull(vm.LastRefreshed);
        Assert.False(vm.HasSpikes); // the first sample has nothing to compare with
    }

    [Fact]
    public async Task New_dead_letters_are_a_spike_until_three_quiet_refreshes()
    {
        var orders = EntityPath.Queue("orders");
        _counts[orders] = C(5, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);

        _counts[orders] = C(5, 3);
        await vm.RefreshCommand.ExecuteAsync(null);
        var row = vm.AllRows.Single(r => r.Path == orders);
        Assert.True(row.IsDeadLetterSpike);
        Assert.Equal("3 new dead letters", row.Spike);
        Assert.Equal("+3", row.DeadLetterDeltaText);
        Assert.Equal(1, vm.SpikeCount);
        Assert.Same(row, vm.Rows[0]);

        for (var i = 0; i < DashboardViewModel.SpikeHoldRefreshes - 1; i++)
        {
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(row.IsSpike);
        }

        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.False(row.IsSpike);
        Assert.False(row.HasDeadLetterDelta);
    }

    [Fact]
    public async Task Active_jumps_count_as_spikes_only_when_big_enough()
    {
        var orders = EntityPath.Queue("orders");
        _counts[orders] = C(100, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);
        var row = vm.AllRows.Single(r => r.Path == orders);

        _counts[orders] = C(140, 0); // +40 is under half of 100
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.False(row.IsSpike);
        Assert.Equal("+40", row.ActiveDeltaText);

        _counts[orders] = C(220, 0); // +80 is over half of 140
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(row.IsActiveSpike);
        Assert.Equal("Active up 80 since the last refresh", row.Spike);

        _counts[orders] = C(10, 0);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.Equal("−210", row.ActiveDeltaText);
    }

    [Fact]
    public async Task Small_queues_need_at_least_ten_more_to_spike()
    {
        var orders = EntityPath.Queue("orders");
        _counts[orders] = C(1, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);
        _counts[orders] = C(9, 0);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.False(vm.AllRows.Single(r => r.Path == orders).IsSpike);
    }

    [Fact]
    public async Task Filter_hide_empty_and_sort()
    {
        _counts[EntityPath.Queue("orders")] = C(1, 0);
        _counts[EntityPath.Queue("payments")] = C(50, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.SelectedSort = DashboardViewModel.Sorts.Single(s => s.Sort == DashboardSort.Active);
        Assert.Equal("payments", vm.Rows[0].Name);
        vm.SelectedSort = DashboardViewModel.Sorts.Single(s => s.Sort == DashboardSort.Name);
        Assert.Equal(["events", "events / audit", "orders", "payments"], vm.Rows.Select(r => r.Name));

        vm.HideEmpty = true;
        Assert.Equal(["orders", "payments"], vm.Rows.Select(r => r.Name));
        Assert.Equal("2 of 4 entities", vm.CountText);

        vm.FilterText = "PAY";
        Assert.Equal(["payments"], vm.Rows.Select(r => r.Name));
    }

    [Fact]
    public async Task One_failing_entity_does_not_stop_the_rest()
    {
        _failing.Add(EntityPath.Queue("payments"));
        _counts[EntityPath.Queue("orders")] = C(4, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.True(vm.AllRows.Single(r => r.Name == "payments").HasError);
        Assert.Equal(4, vm.TotalActive);
        Assert.Equal("Couldn't read counts for 1 entity.", vm.ErrorText);
    }

    [Fact]
    public async Task Sparklines_draw_once_there_are_two_samples()
    {
        var orders = EntityPath.Queue("orders");
        _counts[orders] = C(0, 0);
        using var vm = Dashboard();
        await vm.RefreshCommand.ExecuteAsync(null);
        var row = vm.AllRows.Single(r => r.Path == orders);
        Assert.Empty(row.ActiveSpark);
        _counts[orders] = C(10, 5);
        await vm.RefreshCommand.ExecuteAsync(null);
        Assert.StartsWith("M", row.ActiveSpark, StringComparison.Ordinal);
        Assert.EndsWith("60,1", row.ActiveSpark, StringComparison.Ordinal); // newest at the right, at the top
        Assert.EndsWith("60,9", row.DeadLetterSpark, StringComparison.Ordinal); // half way, same scale
    }

    [Fact]
    public async Task Clicking_a_row_opens_the_entity()
    {
        EntityPath? opened = null;
        using var vm = Dashboard(p => opened = p);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.OpenCommand.Execute(vm.Rows.Single(r => r.Name == "orders"));
        Assert.Equal(EntityPath.Queue("orders"), opened);
    }

    [Fact]
    public async Task Main_window_dashboard_replaces_the_map_and_closes_on_navigate()
    {
        var connections = new FakeConnectionService(E.Queue("orders"), E.Queue("billing"));
        connections.Entities.Counts[EntityPath.Queue("orders")] = C(7, 1);
        var vm = new MainWindowViewModel(new FakeProfileStore(new EmulatorProfile { Name = "Local" }), new InMemorySecretStore(), connections, new FakeDialogService(),
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")));
        await vm.LoadProfilesCommand.ExecuteAsync(null);
        vm.OpenRoutingMapCommand.Execute(null);

        vm.OpenDashboardCommand.Execute(null);
        Assert.True(vm.IsDashboardOpen);
        Assert.False(vm.IsRoutingMapOpen);
        Assert.False(vm.ShowEmptyState);
        await vm.Dashboard!.RefreshCommand.ExecuteAsync(null);
        Assert.Equal(7, vm.Browser.Find(EntityPath.Queue("orders"))!.Counts!.Active); // the sidebar shows the same counts

        vm.Navigate(EntityPath.Queue("orders"));
        Assert.False(vm.IsDashboardOpen);
        Assert.True(vm.ShowDetail);
        await vm.DisposeAsync();
    }

    // ---- Templates ----

    private static readonly Guid ProfileId = Guid.NewGuid();

    [Fact]
    public async Task Json_store_saves_replaces_deletes_and_keeps_profiles_apart()
    {
        using var store = new JsonSendTemplateStore(_dir.File("templates.json"));
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAsync(ProfileId, "orders", new SendTemplate { Name = "Big order", Body = "{\"total\":500}" }, ct);
        await store.SaveAsync(ProfileId, "orders", new SendTemplate { Name = "a small one", Body = "{}" }, ct);
        await store.SaveAsync(ProfileId, "orders", new SendTemplate { Name = "big ORDER", Body = "{\"total\":900}" }, ct);
        await store.SaveAsync(ProfileId, "payments", new SendTemplate { Name = "Other entity" }, ct);
        var other = Guid.NewGuid();
        await store.SaveAsync(other, "orders", new SendTemplate { Name = "Other profile" }, ct);

        using var reopened = new JsonSendTemplateStore(store.FilePath);
        var list = await reopened.LoadAsync(ProfileId, "orders", ct);
        Assert.Equal(["a small one", "big ORDER"], list.Select(t => t.Name));
        Assert.Equal("{\"total\":900}", list[1].Body);

        await reopened.DeleteAsync(ProfileId, "orders", "A SMALL ONE", ct);
        Assert.Single(await reopened.LoadAsync(ProfileId, "orders", ct));

        await reopened.DeleteProfileAsync(ProfileId, ct);
        Assert.Empty(await reopened.LoadAsync(ProfileId, "orders", ct));
        Assert.Single(await reopened.LoadAsync(other, "orders", ct));
    }

    [Fact]
    public async Task A_damaged_template_file_is_set_aside()
    {
        Directory.CreateDirectory(_dir.Path);
        var file = _dir.File("templates.json");
        await File.WriteAllTextAsync(file, "{ not json", TestContext.Current.CancellationToken);
        using var store = new JsonSendTemplateStore(file);
        Assert.Empty(await store.LoadAsync(ProfileId, "orders", TestContext.Current.CancellationToken));
        Assert.True(File.Exists(file + ".bad"));
    }

    private static RoutingViewModel Routing(EntityPath path, ISendTemplateStore store, FakeDialogService dialogs, ConnectionProfile? profile = null) =>
        new(path, new RoutingGraph(SampleTopology.Build()), new FakeMessageService(), profile ?? new EmulatorProfile { Id = ProfileId, Name = "Local" }, dialogs: dialogs, templates: store);

    [Fact]
    public async Task Save_a_template_then_apply_it_later()
    {
        var store = new InMemorySendTemplateStore();
        var dialogs = new FakeDialogService { PromptAnswer = "EU big order" };
        var vm = Routing(EntityPath.TopicPath("orders"), store, dialogs);
        await vm.TemplatesLoaded;
        Assert.False(vm.HasTemplates);
        Assert.True(vm.CanSaveTemplates);

        vm.SetFields("OrderPlaced", ("region", "EU"), ("total", "500"));
        vm.Body = """{"orderId":1}""";
        await vm.SaveTemplateCommand.ExecuteAsync(null);

        Assert.Equal("OrderPlaced", dialogs.Prompts[0]); // suggested from the subject
        Assert.True(vm.HasTemplates);
        Assert.Equal("EU big order", vm.SelectedTemplate?.Name);
        Assert.Equal("Saved template “EU big order”.", vm.TemplateStatus);

        // A fresh panel for the same topic (or one of its subscriptions) sees it.
        var later = Routing(EntityPath.SubscriptionPath("orders", "billing"), store, dialogs);
        await later.TemplatesLoaded;
        var saved = Assert.Single(later.Templates);
        Assert.Equal("{ }", later.Body);

        later.SelectedTemplate = saved;

        Assert.Equal("OrderPlaced", later.Subject);
        Assert.Equal("""{"orderId":1}""", later.Body);
        Assert.Equal(["region", "total"], later.Properties.Select(p => p.Name));
        Assert.Contains("billing", later.Landings.Select(l => l.Link.Path.Name)); // the route test re-ran
        Assert.Contains("big-orders", later.Landings.Select(l => l.Link.Path.Name));
    }

    [Fact]
    public async Task Masstransit_and_json_mode_templates_round_trip()
    {
        var store = new InMemorySendTemplateStore();
        var dialogs = new FakeDialogService { PromptAnswer = "mt" };
        var vm = Routing(EntityPath.Queue("payments"), store, dialogs);
        await vm.TemplatesLoaded;
        vm.ApplyTemplate("urn:message:Sample.Contracts:PaymentCaptured", """{"amount":5}""");
        vm.UseJsonCommand.Execute(null);
        vm.Json = """{ "Subject": "Paid", "ApplicationProperties": { "x": 1 } }""";
        var template = vm.CaptureTemplate("mt");

        var fresh = Routing(EntityPath.Queue("payments"), store, dialogs);
        fresh.ApplySendTemplate(template);

        Assert.True(fresh.IsMassTransitMode);
        Assert.Equal("urn:message:Sample.Contracts:PaymentCaptured", fresh.MessageType);
        Assert.Equal("""{"amount":5}""", fresh.Body);
        Assert.True(fresh.IsJsonMode);
        Assert.Contains("Paid", fresh.Json, StringComparison.Ordinal);
        Assert.Null(fresh.MassTransitError);
    }

    [Fact]
    public async Task Delete_template_confirms_and_cancelled_save_does_nothing()
    {
        var store = new InMemorySendTemplateStore();
        await store.SaveAsync(ProfileId, "orders", new SendTemplate { Name = "old" }, TestContext.Current.CancellationToken);
        var dialogs = new FakeDialogService();
        var vm = Routing(EntityPath.TopicPath("orders"), store, dialogs);
        await vm.TemplatesLoaded;

        await vm.SaveTemplateCommand.ExecuteAsync(null); // prompt cancelled
        Assert.Single(vm.Templates);

        vm.SelectedTemplate = vm.Templates[0];
        await vm.DeleteTemplateCommand.ExecuteAsync(null);
        Assert.Contains("old", dialogs.Confirmations[0], StringComparison.Ordinal);
        Assert.Empty(vm.Templates);
        Assert.Empty(await store.LoadAsync(ProfileId, "orders", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Deleting_a_profile_deletes_its_templates()
    {
        var store = new InMemorySendTemplateStore();
        var profile = new EmulatorProfile { Name = "Local" };
        await store.SaveAsync(profile.Id, "orders", new SendTemplate { Name = "t" }, TestContext.Current.CancellationToken);
        var vm = new MainWindowViewModel(new FakeProfileStore(profile), new InMemorySecretStore(), new FakeConnectionService(), new FakeDialogService(),
            new SqliteEntityCache(id => _dir.File($"{id:N}.db")), templates: store);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        await vm.DeleteProfileCommand.ExecuteAsync(vm.Profiles[0]);

        Assert.Empty(await store.LoadAsync(profile.Id, "orders", TestContext.Current.CancellationToken));
    }

    [Fact]
    public void Loading_a_peeked_message_fills_the_send_panel()
    {
        var vm = Routing(EntityPath.Queue("payments"), new InMemorySendTemplateStore(), new FakeDialogService());
        var message = FakeMessageService.Message(3, "Retry", """{"a":1}""") with
        {
            CorrelationId = "c-1",
            ApplicationProperties = new Dictionary<string, object?> { ["n"] = 2L, ["DeadLetterReason"] = "x" },
        };

        vm.LoadMessage(message);

        Assert.Equal("Retry", vm.Subject);
        Assert.Equal("c-1", vm.CorrelationId);
        Assert.Equal("application/json", vm.ContentType);
        Assert.Equal(("n", "2"), (vm.Properties.Single().Name, vm.Properties.Single().Value));
        Assert.Contains("\"a\": 1", vm.Body, StringComparison.Ordinal);
        Assert.Contains("Loaded message 3", vm.TemplateStatus, StringComparison.Ordinal);
    }
}
