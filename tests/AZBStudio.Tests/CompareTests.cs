using AZBStudio.Core.Cache;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Comparison;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class CompareTests : IDisposable
{
    private static readonly AzureProfile Dev = new() { Name = "Dev" };
    private static readonly AzureProfile Prod = new() { Name = "Prod", ReadOnly = true };
    private static readonly EmulatorProfile Local = new() { Name = "Local" };

    private readonly TempDir _dir = new();
    private readonly SqliteEntityCache _cache;
    private readonly FakeDialogService _dialogs = new();
    private readonly TwoNamespaces _connections = new();

    public CompareTests() => _cache = new SqliteEntityCache(id => _dir.File($"{id:N}.db"));

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EntityDescriptor Queue(string name, QueueSettings? settings = null) => EntityDescriptor.From(EntityPath.Queue(name), settings ?? new());

    private static EntityDescriptor Topic(string name, TopicSettings? settings = null) => EntityDescriptor.From(EntityPath.TopicPath(name), settings ?? new());

    private static EntityDescriptor Sub(string topic, string name, params RuleSettings[] rules) =>
        EntityDescriptor.From(EntityPath.SubscriptionPath(topic, name), new SubscriptionSettings { Rules = rules });

    private static RuleSettings Sql(string name, string sql, string? action = null) => new(name, FilterSettings.Sql(sql), action);

    private static RuleSettings Correlation(string name, params CorrelationProperty[] properties) =>
        new(name, new FilterSettings(FilterKind.Correlation) { Correlation = new CorrelationFilterSettings { Properties = properties } });

    private static NamespaceSnapshot Side(ConnectionProfile profile, params EntityDescriptor[] entities) => new(profile, entities, DateTimeOffset.UnixEpoch);

    private static NamespaceComparison Compare(EntityDescriptor[] left, EntityDescriptor[] right) => NamespaceComparison.Compare(Side(Dev, left), Side(Prod, right));

    private static IReadOnlyList<SettingDifference> RuleDifferences(RuleSettings[] left, RuleSettings[] right) =>
        Assert.Single(Compare([Sub("t", "s", left)], [Sub("t", "s", right)]).Entities).Differences;

    // ---- What differs ----

    [Fact]
    public void Entities_on_one_side_are_listed_in_name_order()
    {
        var result = Compare([Queue("b"), Queue("shared")], [Queue("a"), Queue("shared")]);

        Assert.Equal(
            [("a", ComparisonState.OnlyRight), ("b", ComparisonState.OnlyLeft), ("shared", ComparisonState.Same)],
            result.Entities.Select(e => (e.Path.Name, e.State)));
    }

    [Fact]
    public void Names_and_forward_targets_match_whatever_their_case()
    {
        // The emulator lowercases names.
        var result = Compare(
            [Queue("Contracts/OrderPlaced", new QueueSettings { ForwardTo = "Orders" })],
            [Queue("contracts/orderplaced", new QueueSettings { ForwardTo = "sb://prod.servicebus.windows.net/orders" })]);

        var entity = Assert.Single(result.Entities);
        Assert.Equal(ComparisonState.Same, entity.State);
        Assert.Equal("Contracts/OrderPlaced", entity.Left?.Name);
        Assert.Equal("contracts/orderplaced", entity.Right?.Name);
    }

    [Fact]
    public void Settings_that_differ_show_both_values()
    {
        var result = Compare(
            [Queue("q", new QueueSettings { MaxDeliveryCount = 5, LockDuration = TimeSpan.FromSeconds(30), ForwardDeadLetteredMessagesTo = "ops" })],
            [Queue("q", new QueueSettings { MaxDeliveryCount = 10, LockDuration = TimeSpan.FromMinutes(1) })]);

        Assert.Equal(
            [("Forward dead-letters to", "ops", "None"), ("Max delivery count", "5", "10"), ("Lock duration", "30 s", "1 min")],
            Assert.Single(result.Entities).Differences.Select(d => (d.Label, d.Left, d.Right)));
    }

    [Fact]
    public void Different_ways_to_say_the_same_setting_are_not_differences()
    {
        var result = Compare(
            [Queue("q", new QueueSettings { DefaultMessageTimeToLive = TimeSpan.MaxValue, UserMetadata = "", Status = "Active", DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(1) })],
            [Queue("q", new QueueSettings { DuplicateDetectionHistoryTimeWindow = TimeSpan.FromMinutes(10) })]);

        Assert.Equal(ComparisonState.Same, Assert.Single(result.Entities).State);
    }

    [Fact]
    public void A_missing_topic_counts_its_subscriptions_instead_of_listing_them()
    {
        var result = Compare([Topic("t"), Sub("t", "a"), Sub("t", "b"), Topic("u"), Sub("u", "extra")], [Topic("u")]);

        Assert.Equal(["t", "u", "u/subscriptions/extra"], result.Entities.Select(e => e.Path.ToString()));
        Assert.Equal(2, result.Entities[0].Subscriptions);
        Assert.Equal(ComparisonState.OnlyLeft, result.Entities[2].State);
    }

    [Fact]
    public void A_name_that_is_a_queue_here_and_a_topic_there_says_so()
    {
        var result = Compare([Queue("orders")], [Topic("orders")]);

        Assert.Equal([EntityKind.Topic, EntityKind.Queue], result.Entities.OrderBy(e => e.State).Select(e => e.OtherKind!.Value));
    }

    [Fact]
    public void Temporary_capture_subscriptions_are_left_out() =>
        Assert.Equal("t", Assert.Single(Compare([Topic("t"), Sub("t", CaptureSubscription.NewName())], [Topic("t")]).Entities).Path.ToString());

    // ---- Rules ----

    [Fact]
    public void A_changed_filter_or_action_is_a_difference()
    {
        var d = Assert.Single(RuleDifferences([Sql("eu", "region = 'EU'")], [Sql("eu", "region = 'EU'", "SET x = 1")]));

        Assert.Equal("Rule eu", d.Label);
        Assert.Equal("region = 'EU'", d.Left);
        Assert.Equal("region = 'EU'\nAction: SET x = 1", d.Right);
    }

    [Fact]
    public void Rules_on_one_side_are_named()
    {
        var differences = RuleDifferences([Sql("eu", "region = 'EU'")], [Sql("us", "region = 'US'")]);

        Assert.Equal([("Rule eu", "region = 'EU'", "No such rule"), ("Rule us", "No such rule", "region = 'US'")], differences.Select(d => (d.Label, d.Left, d.Right)));
    }

    [Fact]
    public void A_renamed_rule_is_one_difference()
    {
        var d = Assert.Single(RuleDifferences([new("$Default", FilterSettings.True)], [Sql("all", "1 = 1")]));

        Assert.Equal(("$Default", "all"), (d.Left, d.Right));
    }

    [Theory]
    [InlineData("region='EU'", "region  =  'EU'", true)]
    [InlineData("( a > -1 ) AND b = 2", "(a>-1)AND b=2", true)]
    [InlineData("region = 'New  York'", "region = 'New York'", false)]
    [InlineData("[my  prop] = 1", "[my prop] = 1", false)]
    [InlineData("a = 'it''s  x'", "a = 'it''s x'", false)]
    [InlineData("region = 'EU'", "region = 'eu'", false)]
    public void Only_spacing_that_cannot_matter_is_ignored(string left, string right, bool same) =>
        Assert.Equal(same, RuleDifferences([Sql("r", left)], [Sql("r", right)]).Count == 0);

    [Fact]
    public void Correlation_conditions_match_in_any_order_but_not_with_another_type()
    {
        Assert.Empty(RuleDifferences(
            [Correlation("r", new("a", "1"), new("b", "2"))],
            [Correlation("r", new("b", "2"), new("a", "1"))]));

        var d = Assert.Single(RuleDifferences([Correlation("r", new CorrelationProperty("a", "1"))], [Correlation("r", new CorrelationProperty("a", "1", "Int32"))]));
        Assert.Equal(("a = 1 (String)", "a = 1 (Int32)"), (d.Left, d.Right));
    }

    // ---- What can't be known ----

    [Fact]
    public void Nothing_is_called_missing_from_a_list_that_may_be_incomplete()
    {
        var result = NamespaceComparison.Compare(Side(Dev, Queue("a"), Queue("b")), Side(Prod, Queue("b"), Queue("c")) with { IsComplete = false });

        Assert.Equal(["b", "c"], result.Entities.Select(e => e.Path.Name));
        Assert.Equal(1, result.NotKnownOnRight);
        Assert.Equal(0, result.NotKnownOnLeft);
    }

    [Fact]
    public void Unread_subscriptions_are_left_out_on_both_sides()
    {
        var result = NamespaceComparison.Compare(Side(Dev, Topic("t"), Sub("t", "s")), Side(Prod, Topic("t")) with { UnreadTopics = ["t"] });

        Assert.Equal("t", Assert.Single(result.Entities).Path.ToString());
    }

    [Fact]
    public void Settings_of_entities_added_by_name_are_not_compared()
    {
        var result = Compare([Queue("q", new QueueSettings { MaxDeliveryCount = 5 })], [Queue("q", new QueueSettings { AddedByName = true })]);

        Assert.Empty(result.Entities);
        Assert.Equal(1, result.SettingsNotKnown);
    }

    // ---- Reading ----

    private NamespaceReader Reader(IProfileConnection? open = null) => new(_connections, _cache, id => open?.Profile.Id == id ? open : null);

    [Fact]
    public async Task Reading_lists_rules_leaves_the_cache_alone_and_closes_its_connection()
    {
        _connections.Of(Prod).All.AddRange([Queue("q"), Topic("t"), Sub("t", "s", Sql("eu", "region = 'EU'"))]);

        var side = await Reader().ReadAsync(Prod, cancellationToken: Ct);

        Assert.Equal(3, side.Entities.Count);
        Assert.Single(Assert.IsType<SubscriptionSettings>(side.Entities.Single(e => e.Path.Kind == EntityKind.Subscription).Settings).Rules);
        Assert.Empty(await _cache.LoadAsync(Prod.Id, Ct));
        Assert.Equal((1, 1), (_connections.Opened, _connections.Closed));
    }

    [Fact]
    public async Task The_connected_profile_is_read_over_its_own_connection()
    {
        await using var open = await _connections.ConnectAsync(Dev, Ct);

        await Reader(open).ReadAsync(Dev, cancellationToken: Ct);

        Assert.Equal((1, 0), (_connections.Opened, _connections.Closed));
    }

    [Fact]
    public async Task An_unreachable_namespace_uses_its_saved_list_without_the_removed_entities()
    {
        var seen = new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
        await _cache.UpsertAsync(Prod.Id, Queue("q"), seen, Ct);
        await _cache.UpsertAsync(Prod.Id, Queue("gone"), seen, Ct);
        await _cache.MarkRemovedAsync(Prod.Id, EntityPath.Queue("gone"), seen, Ct);
        _connections.Of(Prod).ListError = new TimeoutException("No answer.");

        var side = await Reader().ReadAsync(Prod, cancellationToken: Ct);

        Assert.True(side is { IsSaved: true, IsComplete: true, HasData: true });
        Assert.Equal(seen, side.ReadAt);
        Assert.Equal("q", Assert.Single(side.Entities).Path.Name);
        Assert.Contains("Couldn't read Prod", side.Problem, StringComparison.Ordinal);
        Assert.Equal(_connections.Opened, _connections.Closed);
    }

    [Fact]
    public async Task A_key_that_cannot_list_gives_an_incomplete_list()
    {
        await _cache.UpsertAsync(Prod.Id, Queue("q", new QueueSettings { AddedByName = true }), DateTimeOffset.UnixEpoch, Ct);
        _connections.Of(Prod).Namespace = new NamespaceInfo("prod", NamespaceTier.Standard);
        _connections.Of(Prod).ListError = new UnauthorizedAccessException("Manage,EntityRead claims required for this operation. Status: 401");

        var side = await Reader().ReadAsync(Prod, cancellationToken: Ct);

        Assert.True(side is { IsSaved: true, IsComplete: false });
    }

    [Fact]
    public async Task A_topic_that_fails_is_reported_and_the_rest_is_read()
    {
        _connections.Of(Prod).All.AddRange([Topic("bad"), Sub("bad", "s"), Topic("good"), Sub("good", "s")]);
        _connections.Of(Prod).FailingTopics.Add("bad");

        var side = await Reader().ReadAsync(Prod, cancellationToken: Ct);

        Assert.Equal(["bad"], side.UnreadTopics);
        Assert.Equal(3, side.Entities.Count);
        Assert.Contains("bad", side.Problem, StringComparison.Ordinal);
    }

    // ---- The page ----

    private async Task<(MainWindowViewModel Main, CompareViewModel Page)> OpenAsync(params ConnectionProfile[] profiles)
    {
        var main = new MainWindowViewModel(new FakeProfileStore(profiles), new InMemorySecretStore(), _connections, _dialogs, _cache);
        await main.LoadProfilesCommand.ExecuteAsync(null);
        main.OpenCompareCommand.Execute(null);
        return (main, main.Compare!);
    }

    [Fact]
    public async Task The_page_starts_with_the_active_profile_and_the_only_other_one()
    {
        var (main, page) = await OpenAsync(Dev, Prod);

        Assert.True(main.IsCompareOpen);
        Assert.False(main.ShowEmptyState);
        Assert.Equal(("Dev", "Prod"), (page.LeftName, page.RightName));
        Assert.True(page.CompareCommand.CanExecute(null));

        page.Right = page.Left;
        Assert.False(page.CompareCommand.CanExecute(null));
    }

    [Fact]
    public async Task One_profile_has_nothing_to_compare_with()
    {
        var (_, page) = await OpenAsync(Dev);

        Assert.True(page.NeedsProfile);
        Assert.False(page.CompareCommand.CanExecute(null));
    }

    [Fact]
    public async Task Comparing_lists_differences_and_opens_them_in_the_connected_namespace()
    {
        _connections.Of(Dev).All.AddRange([Queue("both"), Queue("dev-only"), Queue("changed", new QueueSettings { MaxDeliveryCount = 3 })]);
        _connections.Of(Prod).All.AddRange([Queue("both"), Queue("prod-only"), Queue("changed")]);
        var (main, page) = await OpenAsync(Dev, Prod);

        await page.CompareCommand.ExecuteAsync(null);

        Assert.Equal(["changed", "dev-only", "prod-only"], page.Rows.Select(r => r.Link.Label));
        Assert.Equal([true, true, false], page.Rows.Select(r => r.CanOpen));
        Assert.Contains("1 the same", page.Summary, StringComparison.Ordinal);
        Assert.Equal("Only in Prod 1", page.Chips[2].Label);

        page.SelectedChip = page.Chips[2];
        Assert.Equal("prod-only", Assert.Single(page.Rows).Link.Label);
        page.SwapCommand.Execute(null);
        Assert.Equal("prod-only", Assert.Single(page.Rows).Link.Label);
        Assert.Equal("Only in Prod", page.Rows[0].StateText);

        page.SelectedChip = page.Chips[0];
        page.OpenEntityCommand.Execute(page.Rows[0]);
        Assert.False(main.IsCompareOpen);
        Assert.Equal("changed", main.Detail?.Path.Name);
    }

    [Fact]
    public async Task The_result_is_still_there_after_switching_profile()
    {
        _connections.Of(Prod).All.Add(Queue("prod-only"));
        var (main, page) = await OpenAsync(Dev, Prod);
        await page.CompareCommand.ExecuteAsync(null);
        Assert.False(Assert.Single(page.Rows).CanOpen);

        await main.SelectProfileCommand.ExecuteAsync(main.Profiles[1]);
        Assert.False(main.IsCompareOpen);
        main.OpenCompareCommand.Execute(null);

        Assert.Same(page, main.Compare);
        Assert.True(Assert.Single(page.Rows).CanOpen);
    }

    [Fact]
    public async Task Settings_the_emulator_limits_start_left_out_and_a_choice_is_kept()
    {
        _connections.Of(Local).All.Add(Queue("q", new QueueSettings { MaxSizeInMegabytes = 100, DefaultMessageTimeToLive = TimeSpan.FromHours(1) }));
        _connections.Of(Prod).All.Add(Queue("q", new QueueSettings { MaxSizeInMegabytes = 1024 }));
        var (_, page) = await OpenAsync(Local, Prod);

        await page.CompareCommand.ExecuteAsync(null);
        Assert.Empty(page.Rows);
        Assert.Equal("Settings (2 left out)", page.SettingsLabel);
        Assert.Contains("left out", page.EmptyText, StringComparison.Ordinal);

        page.Settings.Single(s => s.Name == ComparedSettings.MaxSize).IsCompared = true;
        Assert.Equal("Max size", Assert.Single(Assert.Single(page.Rows).Differences).Label);

        await page.CompareCommand.ExecuteAsync(null);
        Assert.Single(page.Rows);
    }

    [Fact]
    public async Task A_side_with_nothing_to_compare_is_an_error_not_an_empty_namespace()
    {
        _connections.Of(Dev).All.Add(Queue("q"));
        _connections.Of(Prod).ListError = new TimeoutException("No answer.");
        var (_, page) = await OpenAsync(Dev, Prod);

        await page.CompareCommand.ExecuteAsync(null);

        Assert.False(page.HasResult);
        Assert.Empty(page.Rows);
        Assert.Contains("Couldn't read Prod", page.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Switching_profile_stops_a_read_before_the_connection_closes()
    {
        var held = new TaskCompletionSource();
        var (main, page) = await OpenAsync(Dev, Prod);
        _connections.BeforeConnect = (profile, token) => profile.Id == Prod.Id && !held.Task.IsCompleted ? held.Task.WaitAsync(token) : Task.CompletedTask;

        var run = page.CompareCommand.ExecuteAsync(null);
        Assert.True(page.IsReading);
        page.StopCommand.Execute(null);
        await run;
        Assert.Equal("Stopped.", page.Status);

        run = page.CompareCommand.ExecuteAsync(null);
        await main.SelectProfileCommand.ExecuteAsync(main.Profiles[0]);
        Assert.True(run.IsCompleted);
        Assert.False(page.IsReading);
        Assert.False(page.HasResult);
    }

    [Fact]
    public async Task Deleting_a_compared_profile_clears_the_result()
    {
        _connections.Of(Prod).All.Add(Queue("prod-only"));
        var (main, page) = await OpenAsync(Dev, Prod);
        await page.CompareCommand.ExecuteAsync(null);

        await main.DeleteProfileCommand.ExecuteAsync(main.Profiles[1]);

        Assert.Null(page.Right);
        Assert.Equal("Dev", page.LeftName);
        Assert.False(page.HasResult);
        Assert.Empty(page.Rows);
    }

    [Fact]
    public async Task Copying_writes_the_listed_differences()
    {
        _connections.Of(Dev).All.Add(Queue("q", new QueueSettings { MaxDeliveryCount = 3 }));
        _connections.Of(Prod).All.Add(Queue("q"));
        var (_, page) = await OpenAsync(Dev, Prod);
        await page.CompareCommand.ExecuteAsync(null);

        await page.CopyCommand.ExecuteAsync(null);

        var text = Assert.Single(_dialogs.Copied);
        Assert.StartsWith("Dev compared with Prod", text, StringComparison.Ordinal);
        Assert.Contains("q (queue): Different", text, StringComparison.Ordinal);
        Assert.Contains("  Max delivery count: 3 | 10", text, StringComparison.Ordinal);
    }

    /// <summary>A namespace per profile, counting the connections opened and closed.</summary>
    private sealed class TwoNamespaces : IConnectionService
    {
        private readonly Dictionary<Guid, FakeEntityManager> _namespaces = [];
        private int _opened;
        private int _closed;

        public int Opened => _opened;

        public int Closed => _closed;

        public Func<ConnectionProfile, CancellationToken, Task>? BeforeConnect { get; set; }

        public FakeEntityManager Of(ConnectionProfile profile)
        {
            lock (_namespaces)
            {
                return _namespaces.TryGetValue(profile.Id, out var found) ? found : _namespaces[profile.Id] = new FakeEntityManager([]);
            }
        }

        public Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, string? secret = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(ConnectionTestResult.Ok("Connected", TimeSpan.Zero));

        public async Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
        {
            if (BeforeConnect is not null)
            {
                await BeforeConnect(profile, cancellationToken);
            }

            Interlocked.Increment(ref _opened);
            return new Connection(this, profile);
        }

        private sealed class Connection(TwoNamespaces owner, ConnectionProfile profile) : IProfileConnection
        {
            public ConnectionProfile Profile { get; } = profile;

            public IEntityManager Entities { get; } = owner.Of(profile);

            public IMessageService Messages { get; } = new FakeMessageService();

            public ValueTask DisposeAsync()
            {
                Interlocked.Increment(ref owner._closed);
                return ValueTask.CompletedTask;
            }
        }
    }
}
