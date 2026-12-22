using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Templates;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class TemplatePlaceholdersTests : IDisposable
{
    private static readonly Guid ProfileId = Guid.Parse("7d3c1a52-0d0e-4a4b-9f7e-111111111111");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private static RoutingViewModel Routing(EntityPath path, ISendTemplateStore store, FakeMessageService? messages = null) =>
        new(path, new RoutingGraph(SampleTopology.Build()), messages ?? new FakeMessageService(), new EmulatorProfile { Id = ProfileId, Name = "Local" },
            dialogs: new FakeDialogService(), templates: store);

    // ---- Parsing and filling ----

    [Fact]
    public void Finds_each_name_once_in_order_with_its_first_default()
    {
        var found = TemplatePlaceholders.Find(["""{"id":"{{orderId}}","qty":{{ qty : 1 }},"again":"{{orderId:9}}"}""", null, "{{$guid}} {{region:EU}}"]);

        Assert.Equal(["orderId", "qty", "$guid", "region"], found.Select(p => p.Name));
        Assert.Equal("9", found[0].Default); // a later default fills in a name that had none
        Assert.Equal(" 1 ", found[1].Default);
        Assert.True(found[2].IsBuiltIn);
        Assert.Equal("EU", found[3].Default);
    }

    [Fact]
    public void Fill_replaces_known_names_and_leaves_the_rest()
    {
        var text = TemplatePlaceholders.Fill("""{"id":"{{orderId}}","qty":{{qty:1}},"x":"{{other}}","raw":"{ {notone} }"}""",
            new Dictionary<string, string> { ["orderId"] = "A-1", ["qty"] = "3" });

        Assert.Equal("""{"id":"A-1","qty":3,"x":"{{other}}","raw":"{ {notone} }"}""", text);
        Assert.Equal(string.Empty, TemplatePlaceholders.Fill(null, new Dictionary<string, string>()));
    }

    [Fact]
    public void Built_ins_use_the_local_zone_and_one_guid()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
        var id = Guid.NewGuid();
        var values = TemplatePlaceholders.BuiltInValues(new DateTimeOffset(2026, 12, 15, 23, 30, 0, TimeSpan.Zero), zone, id);

        Assert.Equal(id.ToString(), values["$guid"]);
        Assert.Equal("2026-12-16T01:30:00.000+02:00", values["$now"]);
        Assert.Equal("2026-12-15T23:30:00.000Z", values["$utcNow"]);
        Assert.Equal("2026-12-16", values["$today"]);
        Assert.Equal("1797377400", values["$unix"]);
        Assert.Equal(TemplatePlaceholders.BuiltIns.Order(), values.Keys.Order());
    }

    // ---- The send panel ----

    [Fact]
    public async Task Placeholders_get_boxes_block_send_until_filled_and_are_filled_on_send()
    {
        var messages = new FakeMessageService();
        var vm = Routing(EntityPath.Queue("payments"), new InMemorySendTemplateStore(), messages);
        await vm.TemplatesLoaded;

        vm.SetFields("Pay {{orderId}}", ("amount", "{{amount}}"));
        vm.Body = """{"orderId":"{{orderId}}","amount":{{amount}},"currency":"{{currency:EUR}}","id":"{{$guid}}","again":"{{$guid}}"}""";

        Assert.Equal(["orderId", "amount", "currency"], vm.PlaceholderFields.Select(f => f.Name)); // body first, then fields
        Assert.Equal("EUR", vm.PlaceholderFields[2].Value);
        Assert.Equal("Fill in orderId, amount to send.", vm.PlaceholderError);
        Assert.Contains("{{$guid}}", vm.BuiltInsNote, StringComparison.Ordinal);
        Assert.False(vm.SendCommand.CanExecute(null));

        vm.PlaceholderFields[0].Value = "A-1";
        vm.PlaceholderFields[1].Value = "12.5";
        Assert.Null(vm.PlaceholderError);
        Assert.True(vm.SendCommand.CanExecute(null));
        Assert.StartsWith("""{"orderId":"A-1","amount":12.5,"currency":"EUR","id":""", vm.ResolvedBody, StringComparison.Ordinal);

        await vm.SendCommand.ExecuteAsync(null);

        var (_, sent) = Assert.Single(messages.Sent);
        Assert.Equal("Pay A-1", sent.Subject);
        Assert.Equal(12.5, sent.ApplicationProperties["amount"]); // filled before the number is parsed
        var body = Encoding.UTF8.GetString(sent.Body.Span);
        Assert.DoesNotContain("{{", body, StringComparison.Ordinal);
        using var json = System.Text.Json.JsonDocument.Parse(body);
        var guid = json.RootElement.GetProperty("id").GetString();
        Assert.True(Guid.TryParse(guid, out _));
        Assert.Equal(guid, json.RootElement.GetProperty("again").GetString()); // the same in one message

        // The panel keeps the tokens, so the next send can use new values.
        Assert.Contains("{{orderId}}", vm.Body, StringComparison.Ordinal);
        await vm.SendCommand.ExecuteAsync(null);
        var second = Encoding.UTF8.GetString(messages.Sent[1].Message.Body.Span);
        using var json2 = System.Text.Json.JsonDocument.Parse(second);
        Assert.NotEqual(guid, json2.RootElement.GetProperty("id").GetString()); // new on each send
    }

    [Fact]
    public async Task Typed_values_survive_editing_the_template_and_unknown_built_ins_block_send()
    {
        var vm = Routing(EntityPath.Queue("payments"), new InMemorySendTemplateStore());
        await vm.TemplatesLoaded;
        vm.Body = """{"a":"{{a}}"}""";
        vm.PlaceholderFields[0].Value = "kept";

        vm.Body = """{"b":"{{b:}}"}""";
        Assert.Null(vm.PlaceholderError); // an empty default is a value
        vm.Body = """{"a":"{{a}}","b":"{{b:}}"}""";
        Assert.Equal("kept", vm.PlaceholderFields[0].Value);

        vm.Body = """{"t":"{{$tomorrow}}"}""";
        Assert.StartsWith("Unknown built-in {{$tomorrow}}", vm.PlaceholderError, StringComparison.Ordinal);
        Assert.False(vm.SendCommand.CanExecute(null));
    }

    [Fact]
    public async Task Json_mode_fills_placeholders_and_routing_sees_the_values()
    {
        var vm = Routing(EntityPath.TopicPath("orders"), new InMemorySendTemplateStore());
        await vm.TemplatesLoaded;
        vm.UseJsonCommand.Execute(null);
        vm.Json = """{ "Subject": "{{subject:OrderPlaced}}", "ApplicationProperties": { "region": "{{region}}", "total": {{total:500}} } }""";
        Assert.Equal(["subject", "region", "total"], vm.PlaceholderFields.Select(f => f.Name));
        Assert.Null(vm.JsonError); // the defaults make it valid JSON

        vm.PlaceholderFields[1].Value = "EU";
        var message = vm.CurrentMessage();
        Assert.Equal("OrderPlaced", message?.Subject);
        Assert.Equal("EU", message?.Properties["region"]);
        Assert.Equal(500L, message?.Properties["total"]);
        Assert.Contains("big-orders", vm.Landings.Select(l => l.Link.Path.Name));
    }

    [Fact]
    public async Task Masstransit_payload_is_checked_after_filling()
    {
        var vm = Routing(EntityPath.Queue("payments"), new InMemorySendTemplateStore());
        await vm.TemplatesLoaded;
        vm.ApplyTemplate("urn:message:Sample.Contracts:PaymentCaptured", """{"amount":{{amount}}}""");

        Assert.Null(vm.MassTransitError); // the missing value is the problem, not the JSON
        Assert.Equal("Fill in amount to send.", vm.PlaceholderError);

        vm.PlaceholderFields[0].Value = "5";
        Assert.Null(vm.MassTransitError);
        Assert.Contains("\"amount\": 5", vm.EnvelopePreview, StringComparison.Ordinal);

        vm.PlaceholderFields[0].Value = "five";
        Assert.NotNull(vm.MassTransitError);
    }

    // ---- Default templates ----

    [Fact]
    public async Task The_default_template_loads_when_the_panel_opens()
    {
        var store = new InMemorySendTemplateStore();
        var ct = TestContext.Current.CancellationToken;
        await store.SaveAsync(ProfileId, "payments", new SendTemplate { Name = "Plain", Body = """{"x":1}""" }, ct);
        await store.SaveAsync(ProfileId, "payments", new SendTemplate { Name = "Payment", Body = """{"orderId":"{{orderId}}"}""", Subject = "Pay" }, ct);

        var none = Routing(EntityPath.Queue("payments"), store);
        await none.TemplatesLoaded;
        Assert.Equal("{ }", none.Body); // no default, no change

        none.SelectedTemplate = none.Templates.Single(t => t.Name == "Payment");
        Assert.Equal("Make default", none.DefaultButtonLabel);
        await none.ToggleDefaultTemplateCommand.ExecuteAsync(null);
        Assert.Equal("Payment (default)", none.SelectedTemplate?.DisplayName);
        Assert.Equal("Unset default", none.DefaultButtonLabel);

        var vm = Routing(EntityPath.Queue("payments"), store);
        await vm.TemplatesLoaded;
        Assert.Equal("""{"orderId":"{{orderId}}"}""", vm.Body);
        Assert.Equal("Pay", vm.Subject);
        Assert.Equal("Payment", vm.SelectedTemplate?.Name);
        Assert.Equal("Loaded default template “Payment”.", vm.TemplateStatus);
        Assert.Equal("orderId", Assert.Single(vm.PlaceholderFields).Name);

        // Only one default per target.
        vm.SelectedTemplate = vm.Templates.Single(t => t.Name == "Plain");
        await vm.ToggleDefaultTemplateCommand.ExecuteAsync(null);
        var saved = await store.LoadAsync(ProfileId, "payments", ct);
        Assert.Equal(["Plain"], saved.Where(t => t.IsDefault).Select(t => t.Name));

        // Unset: the panel opens empty again.
        await vm.ToggleDefaultTemplateCommand.ExecuteAsync(null);
        Assert.DoesNotContain(await store.LoadAsync(ProfileId, "payments", ct), t => t.IsDefault);
        var empty = Routing(EntityPath.Queue("payments"), store);
        await empty.TemplatesLoaded;
        Assert.Equal("{ }", empty.Body);
    }

    [Fact]
    public async Task Saving_over_the_default_keeps_it_default_and_the_flag_survives_the_file()
    {
        var ct = TestContext.Current.CancellationToken;
        using var store = new JsonSendTemplateStore(_dir.File("templates.json"));
        await store.SaveAsync(ProfileId, "payments", new SendTemplate { Name = "Payment", Body = "{}" }, ct);
        await store.SaveAsync(ProfileId, "orders", new SendTemplate { Name = "Payment", Body = "{}" }, ct);
        await store.SetDefaultAsync(ProfileId, "payments", "payment", ct);

        var dialogs = new FakeDialogService { PromptAnswer = "Payment" };
        var vm = new RoutingViewModel(EntityPath.Queue("payments"), new RoutingGraph(SampleTopology.Build()), new FakeMessageService(),
            new EmulatorProfile { Id = ProfileId, Name = "Local" }, dialogs: dialogs, templates: store);
        await vm.TemplatesLoaded;
        vm.Body = """{"changed":true}""";
        await vm.SaveTemplateCommand.ExecuteAsync(null);

        using var reopened = new JsonSendTemplateStore(store.FilePath);
        var payments = Assert.Single(await reopened.LoadAsync(ProfileId, "payments", ct));
        Assert.True(payments.IsDefault);
        Assert.Equal("""{"changed":true}""", payments.Body);
        Assert.False(Assert.Single(await reopened.LoadAsync(ProfileId, "orders", ct)).IsDefault); // other targets untouched
    }

    [Fact]
    public async Task A_message_loaded_before_the_templates_arrive_is_not_replaced()
    {
        var inner = new InMemorySendTemplateStore();
        await inner.SaveAsync(ProfileId, "payments", new SendTemplate { Name = "Payment", Body = """{"default":true}""", IsDefault = true }, TestContext.Current.CancellationToken);
        var gate = new TaskCompletionSource();
        var vm = Routing(EntityPath.Queue("payments"), new GatedStore(inner, gate.Task));

        vm.ApplyTemplate("urn:message:Sample.Contracts:PaymentCaptured", """{"amount":5}"""); // "Use as template" from a peeked message
        gate.SetResult();
        await vm.TemplatesLoaded;

        Assert.Equal("""{"amount":5}""", vm.Body);
        Assert.Null(vm.SelectedTemplate);
        Assert.Single(vm.Templates);
    }

    private sealed class GatedStore(ISendTemplateStore inner, Task gate) : ISendTemplateStore
    {
        public async Task<IReadOnlyList<SendTemplate>> LoadAsync(Guid profileId, string target, CancellationToken cancellationToken = default)
        {
            await gate.ConfigureAwait(true);
            return await inner.LoadAsync(profileId, target, cancellationToken).ConfigureAwait(true);
        }

        public Task SaveAsync(Guid profileId, string target, SendTemplate saved, CancellationToken cancellationToken = default) => inner.SaveAsync(profileId, target, saved, cancellationToken);

        public Task DeleteAsync(Guid profileId, string target, string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(profileId, target, name, cancellationToken);

        public Task SetDefaultAsync(Guid profileId, string target, string? name, CancellationToken cancellationToken = default) => inner.SetDefaultAsync(profileId, target, name, cancellationToken);

        public Task DeleteProfileAsync(Guid profileId, CancellationToken cancellationToken = default) => inner.DeleteProfileAsync(profileId, cancellationToken);
    }
}
