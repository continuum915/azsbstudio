using System.Net;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.ServiceBus;
using AZBStudio.Tests.Fakes;
using Azure;
using Azure.Core.Pipeline;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using E = AZBStudio.Tests.Fakes.Entities;

namespace AZBStudio.Tests;

/// <summary>
/// How the app takes what a real namespace answers. There is no namespace to test against, so HTTP answers are played to
/// the real SDK client, and messaging failures are the SDK's own exceptions with Azure's documented wording.
/// </summary>
public sealed class RealAzureTests : IDisposable
{
    private const string Tracking = "TrackingId:40140429-0503-4401-9404-503401404429_G1, SystemTracker:contoso.servicebus.windows.net:orders, Timestamp:2026-12-22T14:04:01";
    private const string KeyConnection = "Endpoint=sb://contoso.servicebus.windows.net/;SharedAccessKeyName=reader;SharedAccessKey=c2VjcmV0";

    private static readonly AzureProfile Sas = new() { Name = "Prod" };
    private static readonly AzureProfile Entra = new() { Name = "Prod", AuthMode = AzureAuthMode.EntraId };

    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UnauthorizedAccessException NoListen => new($"Unauthorized access. 'Listen' claim(s) are required to perform this operation. Resource: 'sb://contoso.servicebus.windows.net/orders'. {Tracking}");

    // ---- Kinds of failure ----

    [Theory]
    [InlineData(ServiceBusFailureReason.ServiceBusy, ServiceErrorKind.Throttled)]
    [InlineData(ServiceBusFailureReason.MessagingEntityNotFound, ServiceErrorKind.NotFound)]
    [InlineData(ServiceBusFailureReason.MessagingEntityAlreadyExists, ServiceErrorKind.AlreadyExists)]
    [InlineData(ServiceBusFailureReason.MessagingEntityDisabled, ServiceErrorKind.EntityDisabled)]
    [InlineData(ServiceBusFailureReason.MessageSizeExceeded, ServiceErrorKind.MessageTooLarge)]
    [InlineData(ServiceBusFailureReason.QuotaExceeded, ServiceErrorKind.QuotaExceeded)]
    [InlineData(ServiceBusFailureReason.ServiceTimeout, ServiceErrorKind.Timeout)]
    [InlineData(ServiceBusFailureReason.MessageLockLost, ServiceErrorKind.Other)]
    public void Sdk_failure_reasons_are_recognised(ServiceBusFailureReason reason, ServiceErrorKind kind)
    {
        Assert.Equal(kind, ServiceErrors.Classify(new ServiceBusException($"It failed. {Tracking}", reason)));
        Assert.Equal(kind, ServiceErrors.Classify(new ServiceBusException("It failed.", reason, "orders/a")));
        Assert.Equal(kind, ServiceErrors.Classify(new InvalidOperationException("Outer", new ServiceBusException("It failed.", reason))));
    }

    [Fact]
    public void Digits_in_a_tracking_id_are_not_an_error_code()
    {
        var timeout = new ServiceBusException($"The operation did not complete in time. {Tracking}", ServiceBusFailureReason.ServiceTimeout);

        Assert.Equal(ServiceErrorKind.Timeout, ServiceErrors.Classify(timeout));
        Assert.Equal("The operation did not complete in time.", ErrorMessages.Describe(timeout, Sas));
    }

    [Fact]
    public void Missing_rights_name_the_right_or_the_role()
    {
        Assert.Contains("doesn't have the Listen right", ErrorMessages.Describe(NoListen, Sas), StringComparison.Ordinal);
        Assert.Contains("Azure Service Bus Data Receiver role", ErrorMessages.Describe(NoListen, Entra), StringComparison.Ordinal);
        Assert.Equal("Send", ServiceErrors.MissingRight(new UnauthorizedAccessException("401 SubCode=40100: Unauthorized : Unauthorized access for 'Send' operation on endpoint 'sb://contoso.servicebus.windows.net/orders'.")));
        Assert.Equal("Manage", ServiceErrors.MissingRight(new UnauthorizedAccessException("Manage,EntityRead claims required for this operation.")));
    }

    [Theory]
    [InlineData("InvalidSignature: The token has an invalid signature.", ServiceErrorKind.BadKey)]
    [InlineData("ExpiredToken: The token is expired.", ServiceErrorKind.BadKey)]
    [InlineData("Ip has been prevented to connect to the endpoint.", ServiceErrorKind.NetworkBlocked)]
    [InlineData("Access to the path '/tmp/x' is denied.", ServiceErrorKind.Other)]
    public void Other_refusals_are_not_missing_rights(string message, ServiceErrorKind kind) =>
        Assert.Equal(kind, ServiceErrors.Classify(new UnauthorizedAccessException(message)));

    [Fact]
    public void Failed_sign_in_says_so() =>
        Assert.StartsWith("Sign-in failed. ", ErrorMessages.Describe(new Azure.Identity.CredentialUnavailableException("Please run 'az login' to set up account"), Entra), StringComparison.Ordinal);

    // ---- HTTP answers through the real SDK client ----

    [Theory]
    [InlineData(401, "SubCode=40100. Manage,EntityRead claims required for this operation.", ServiceErrorKind.AccessDenied)]
    [InlineData(401, "SubCode=40103. InvalidSignature: The token has an invalid signature.", ServiceErrorKind.BadKey)]
    [InlineData(404, "SubCode=40400. Not Found.", ServiceErrorKind.NotFound)]
    [InlineData(409, "SubCode=40900. Conflict.", ServiceErrorKind.Conflict)]
    [InlineData(429, "SubCode=40901. Another conflicting operation is in progress.", ServiceErrorKind.Conflict)]
    [InlineData(400, "SubCode=40000. The property 'RequiresSession' can't be set when creating a Queue because the namespace 'contoso' is using the 'Basic' Tier.", ServiceErrorKind.TierUnsupported)]
    public async Task Http_failures_are_recognised(int status, string detail, ServiceErrorKind kind)
    {
        var (manager, _) = Manager(new PlayedAzure(_ => PlayedAzure.Error(status, detail)), new RequestPacer(TimeProvider.System), noWaiting: true);

        var failure = await Record.ExceptionAsync(() => manager.DeleteAsync(EntityPath.Queue("orders"), Ct));

        Assert.NotNull(failure);
        Assert.Equal(kind, ServiceErrors.Classify(failure));
    }

    [Theory]
    [InlineData(503)]
    [InlineData(429)]
    public async Task A_throttled_request_waits_and_succeeds(int status)
    {
        var azure = new PlayedAzure(n => n <= 4 ? PlayedAzure.Error(status, "SubCode=50004. The request was terminated because the namespace contoso is being throttled.") : PlayedAzure.Namespace("Standard"));
        var (manager, _) = Manager(azure, new RequestPacer(TimeProvider.System), noWaiting: true);

        var info = await manager.GetNamespaceAsync(Ct);

        Assert.Equal(new NamespaceInfo("contoso", NamespaceTier.Standard), info);
        Assert.Equal(5, azure.Requests); // more than the two retries other failures get
    }

    [Fact]
    public async Task Other_failures_give_up_after_two_retries()
    {
        var azure = new PlayedAzure(_ => PlayedAzure.Error(500, "SubCode=50000. Internal Server Error"));
        var (manager, _) = Manager(azure, new RequestPacer(TimeProvider.System), noWaiting: true);

        await Assert.ThrowsAnyAsync<Exception>(() => manager.GetNamespaceAsync(Ct));

        Assert.Equal(3, azure.Requests);
    }

    [Fact]
    public async Task Premium_lifts_the_pace()
    {
        var pacer = new RequestPacer(TimeProvider.System);
        var (manager, _) = Manager(new PlayedAzure(_ => PlayedAzure.Namespace("Premium")), pacer, noWaiting: true);

        await manager.GetNamespaceAsync(Ct);

        Assert.True(pacer.IsUnlimited);
    }

    [Fact]
    public void Requests_beyond_the_burst_are_spaced_out()
    {
        var clock = new SetClock();
        var pacer = new RequestPacer(clock);

        var waits = Enumerable.Range(0, RequestPacer.Burst + RequestPacer.RequestsPerSecond).Select(_ => pacer.Reserve()).ToList();

        Assert.All(waits.Take(RequestPacer.Burst), w => Assert.Equal(TimeSpan.Zero, w));
        Assert.InRange(waits[^1].TotalSeconds, 0.99, 1.01);

        clock.Now += TimeSpan.FromMinutes(1);
        Assert.Equal(TimeSpan.Zero, pacer.Reserve());
    }

    [Fact]
    public void Throttling_holds_every_request_back_and_they_resume_one_by_one()
    {
        var clock = new SetClock();
        var pacer = new RequestPacer(clock);
        pacer.Pause(TimeSpan.FromSeconds(2));

        var first = pacer.Reserve();
        var second = pacer.Reserve();

        Assert.InRange(first.TotalSeconds, 2, 2.02);
        Assert.True(second > first);
    }

    private static (AzureEntityManager Manager, PlayedAzure Azure) Manager(PlayedAzure azure, RequestPacer pacer, bool noWaiting)
    {
        var options = ServiceBusClientFactory.AzureAdminOptions(pacer, noWaiting ? new InstantClock() : null);
        options.Transport = new HttpClientTransport(new HttpClient(azure));
        if (noWaiting)
        {
            options.RetryPolicy = new ManagementRetryPolicy(new NoDelay());
        }

        return (new AzureEntityManager(new ServiceBusAdministrationClient(KeyConnection, options), pacer), azure);
    }

    // ---- A key that can't list ----

    private readonly FakeConnectionService _connections = new(E.Queue("orders"));
    private readonly FakeDialogService _dialogs = new();

    private MainWindowViewModel App(AzureProfile profile) =>
        new(new FakeProfileStore(profile), new InMemorySecretStore(), _connections, _dialogs, new SqliteEntityCache(id => _dir.File($"{id:N}.db")));

    private static UnauthorizedAccessException NoManage => new("Manage,EntityRead claims required for this operation.");

    [Fact]
    public async Task A_listen_only_key_connects_and_entities_are_added_by_name()
    {
        _connections.Entities.Namespace = new NamespaceInfo("contoso", NamespaceTier.Standard);
        _connections.Entities.ListError = NoManage;
        var vm = App(Sas);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.True(vm.IsLimitedAccess);
        Assert.Null(vm.ErrorText);
        Assert.Contains("Manage right", vm.LimitedAccessText, StringComparison.Ordinal);
        Assert.False(vm.CanModifyEntities);
        Assert.False(vm.OpenDashboardCommand.CanExecute(null));
        Assert.False(vm.ClearCacheCommand.CanExecute(null));

        _dialogs.OnAddEntity = async dialog =>
        {
            dialog.IsSubscription = true;
            dialog.Topic = "events";
            dialog.Name = "audit";
            await dialog.AddCommand.ExecuteAsync(null);
        };
        await vm.AddEntityByNameCommand.ExecuteAsync(null);

        var path = EntityPath.SubscriptionPath("events", "audit");
        Assert.Equal(path, vm.Detail?.Path);
        Assert.NotNull(vm.Browser.Find(EntityPath.TopicPath("events")));
        Assert.True(vm.PurgeMessagesCommand.CanExecute(vm.Browser.Find(path)));
        Assert.Equal(0, vm.RoutingProblemCount); // no rules known isn't "never receives"

        // It's still there after reconnecting, and can be taken off again.
        await vm.RetryCommand.ExecuteAsync(null);
        await vm.ForgetEntityCommand.ExecuteAsync(vm.Browser.Find(EntityPath.TopicPath("events")));
        Assert.Equal(0, vm.Browser.EntityCount);
    }

    [Fact]
    public async Task Granting_manage_later_replaces_the_names_with_the_real_list()
    {
        _connections.Entities.Namespace = new NamespaceInfo("contoso", NamespaceTier.Standard);
        _connections.Entities.ListError = NoManage;
        var vm = App(Sas);
        await vm.LoadProfilesCommand.ExecuteAsync(null);

        _connections.Entities.ListError = null;
        await vm.RefreshCommand.ExecuteAsync(null);

        Assert.False(vm.IsLimitedAccess);
        Assert.True(vm.CanModifyEntities);
        Assert.NotNull(vm.Browser.Find(EntityPath.Queue("orders")));
    }

    [Fact]
    public async Task A_namespace_key_refused_everywhere_is_an_error_but_a_data_role_or_entity_key_is_not()
    {
        _connections.Entities.NamespaceError = NoManage;
        _connections.Entities.ListError = NoManage;

        var key = App(Sas with { Id = Guid.NewGuid() });
        await key.LoadProfilesCommand.ExecuteAsync(null);
        Assert.False(key.IsLimitedAccess);
        Assert.StartsWith("Could not connect to Prod. Access denied.", key.ErrorText, StringComparison.Ordinal);

        var account = App(Entra with { Id = Guid.NewGuid() });
        await account.LoadProfilesCommand.ExecuteAsync(null);
        Assert.True(account.IsLimitedAccess);
        Assert.Contains("Data Owner role", account.LimitedAccessText, StringComparison.Ordinal);

        var entityKey = App(Sas with { Id = Guid.NewGuid(), EntityPath = "orders" });
        string? suggested = null;
        _dialogs.OnAddEntity = dialog =>
        {
            suggested = dialog.Name;
            return Task.CompletedTask;
        };
        await entityKey.LoadProfilesCommand.ExecuteAsync(null);
        await entityKey.AddEntityByNameCommand.ExecuteAsync(null);
        Assert.Equal("orders", suggested);
    }

    [Fact]
    public async Task A_wrong_key_is_never_limited_access()
    {
        _connections.Entities.NamespaceError = new UnauthorizedAccessException("InvalidSignature: The token has an invalid signature.");
        var vm = App(Sas with { EntityPath = "orders" });

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.False(vm.IsLimitedAccess);
        Assert.Contains("didn't accept this key", vm.ErrorText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Adding_by_name_refuses_a_missing_entity_and_allows_a_send_only_key()
    {
        Exception failure = new ServiceBusException("The messaging entity 'x' could not be found.", ServiceBusFailureReason.MessagingEntityNotFound);
        var dialog = new AddEntityViewModel(_ => false, (_, _) => Task.FromException(failure), Sas, "orders");
        await dialog.AddCommand.ExecuteAsync(null);
        Assert.False(dialog.Saved);
        Assert.True(dialog.HasError);

        failure = NoListen;
        dialog.RequiresSession = true;
        await dialog.AddCommand.ExecuteAsync(null);
        Assert.True(dialog.Saved);
        Assert.Contains("Listen", dialog.Note, StringComparison.Ordinal);
        Assert.Equal(new QueueSettings { AddedByName = true, RequiresSession = true }, Assert.Single(dialog.Result).Settings);
    }

    [Fact]
    public void A_test_message_to_a_topic_added_by_name_is_not_called_dropped()
    {
        var topic = EntityDescriptor.From(EntityPath.TopicPath("events"), new TopicSettings { AddedByName = true });
        var graph = new RoutingGraph([topic]);

        Assert.StartsWith("Not known", graph.Test(topic.Path, new TestMessage()).Summary, StringComparison.Ordinal);
    }

    // ---- Tiers ----

    [Fact]
    public async Task Basic_offers_queues_only()
    {
        _connections.Entities.Namespace = new NamespaceInfo("contoso", NamespaceTier.Basic);
        _connections.Entities.All.Add(E.Topic("never-asked-for"));
        var vm = App(Sas);

        await vm.LoadProfilesCommand.ExecuteAsync(null);

        Assert.Equal("Basic tier", vm.TierText);
        Assert.Null(vm.Browser.Find(EntityPath.TopicPath("never-asked-for")));
        Assert.True(vm.NewEntityCommand.CanExecute("queue"));
        Assert.False(vm.NewEntityCommand.CanExecute("topic"));

        var editor = new EntityEditorViewModel(_connections.Entities, new RoutingGraph([]), EntityKind.Queue, null, vm.Namespace);
        Assert.False(editor.CanChooseSessions);
        Assert.False(editor.HasFullTier);
    }

    [Fact]
    public void A_raised_premium_message_limit_survives_a_recreate()
    {
        var settings = new QueueSettings { MaxMessageSizeInKilobytes = 102400 };
        Assert.Equal(102400, EntitySettingsMapper.ToCreateOptions("big", settings).MaxMessageSizeInKilobytes);
        Assert.Null(EntitySettingsMapper.ToCreateOptions("usual", new QueueSettings()).MaxMessageSizeInKilobytes);
    }

    // ---- Counts ----

    [Fact]
    public async Task Counts_pause_after_throttling_and_stop_once_refused()
    {
        var clock = new SetClock();
        var calls = 0;
        Exception failure = new ServiceBusException("Busy.", ServiceBusFailureReason.ServiceBusy);
        using var loader = new RuntimeCountsLoader((_, _) =>
        {
            calls++;
            return Task.FromException<EntityRuntimeCounts>(failure);
        }, maxInFlight: 1, debounce: TimeSpan.FromHours(1), time: clock);
        loader.RowShown(new EntityRowViewModel(EntityPath.Queue("a")));
        loader.RowShown(new EntityRowViewModel(EntityPath.Queue("b")));

        await loader.RefreshVisibleAsync(Ct);
        await loader.RefreshVisibleAsync(Ct);
        Assert.Equal(1, calls); // the second row and the second refresh both wait

        clock.Now += TimeSpan.FromSeconds(31);
        failure = NoManage;
        await loader.RefreshVisibleAsync(Ct);
        clock.Now += TimeSpan.FromHours(1);
        await loader.RefreshVisibleAsync(Ct);
        Assert.Equal(2, calls);

        await loader.ForceRefreshVisibleAsync(Ct);
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task A_timeout_whose_tracking_id_has_404_in_it_does_not_mark_the_entity_removed()
    {
        using var loader = new RuntimeCountsLoader(
            (_, _) => throw new ServiceBusException($"Timed out. {Tracking}", ServiceBusFailureReason.ServiceTimeout),
            debounce: TimeSpan.FromHours(1));
        var missing = false;
        loader.EntityNotFound += (_, _) => missing = true;
        loader.RowShown(new EntityRowViewModel(EntityPath.Queue("orders")));

        await loader.RefreshVisibleAsync(Ct);

        Assert.False(missing);
    }

    private sealed class SetClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Waits end at once.</summary>
    private sealed class InstantClock : TimeProvider
    {
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            System.CreateTimer(callback, state, dueTime == Timeout.InfiniteTimeSpan ? dueTime : TimeSpan.Zero, period);
    }

    private sealed class NoDelay() : Azure.Core.DelayStrategy(TimeSpan.Zero)
    {
        protected override TimeSpan GetNextDelayCore(Response? response, int retryNumber) => TimeSpan.Zero;
    }

    private sealed class PlayedAzure(Func<int, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private int _requests;

        public int Requests => _requests;

        public static HttpResponseMessage Error(int status, string detail) => new((HttpStatusCode)status)
        {
            Content = new StringContent($"<Error><Code>{status}</Code><Detail>{detail} {Tracking}</Detail></Error>", System.Text.Encoding.UTF8, "application/xml"),
        };

        public static HttpResponseMessage Namespace(string tier) => new(HttpStatusCode.OK)
        {
            Content = new StringContent($"""
                <entry xmlns="http://www.w3.org/2005/Atom"><title type="text">contoso</title><content type="application/xml">
                <NamespaceInfo xmlns="http://schemas.microsoft.com/netservices/2010/10/servicebus/connect" xmlns:i="http://www.w3.org/2001/XMLSchema-instance">
                <CreatedTime>2026-01-01T00:00:00Z</CreatedTime><MessagingSKU>{tier}</MessagingSKU><ModifiedTime>2026-01-01T00:00:00Z</ModifiedTime><Name>contoso</Name><NamespaceType>Messaging</NamespaceType>
                </NamespaceInfo></content></entry>
                """, System.Text.Encoding.UTF8, "application/atom+xml"),
        };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(Interlocked.Increment(ref _requests)));
    }
}
