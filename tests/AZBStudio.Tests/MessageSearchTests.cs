using System.Text;
using System.Text.Json;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public sealed class MessageSearchTests
{
    private const string OrderSubmitted = "urn:message:Sample.Contracts:OrderSubmitted";

    private static ServiceBusMessageView Msg(
        long seq,
        string body = "{}",
        string? subject = null,
        string? reason = null,
        int deliveries = 1,
        string? contentType = "application/json",
        params (string Key, object? Value)[] props) =>
        new(seq, $"m{seq}", $"c{seq}", null, subject, contentType, DateTimeOffset.Parse("2026-11-29T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture).AddMinutes(seq), null, deliveries, reason, null,
            props.ToDictionary(p => p.Key, p => p.Value), Encoding.UTF8.GetBytes(body));

    private static SearchableMessage S(ServiceBusMessageView m) => new(m, MassTransitEnvelope.TryRead(m.Body, m.ContentType));

    private static bool Match(string filter, ServiceBusMessageView m) => MessageFilter.Parse(filter).Matches(S(m));

    private static ServiceBusMessageView Envelope(long seq, string type, string payload) =>
        Msg(seq, $$"""{"messageId":"x","messageType":["{{type}}"],"message":{{payload}}}""", contentType: MassTransitEnvelope.ContentType);

    [Fact]
    public void Empty_filter_matches_everything()
    {
        Assert.True(MessageFilter.Parse("  ").IsEmpty);
        Assert.True(Match("", Msg(1)));
    }

    [Fact]
    public void Free_text_searches_body_subject_ids_and_properties()
    {
        var m = Msg(7, """{"sku":"ABC-123"}""", subject: "OrderPlaced", props: ("region", "EU"));
        Assert.True(Match("abc-123", m));
        Assert.True(Match("orderplaced", m));
        Assert.True(Match("m7", m));
        Assert.True(Match("eu", m));
        Assert.True(Match("region", m));
        Assert.False(Match("XYZ", m));
    }

    [Fact]
    public void Every_term_must_match_and_dash_excludes()
    {
        var m = Msg(1, """{"sku":"ABC"}""", subject: "OrderPlaced");
        Assert.True(Match("abc orderplaced", m));
        Assert.False(Match("abc shipped", m));
        Assert.False(Match("-abc", m));
        Assert.True(Match("-shipped", m));
    }

    [Fact]
    public void Quoted_phrases_keep_spaces_and_operators_as_text()
    {
        var m = Msg(1, """{"note":"out of stock: retry later"}""");
        Assert.True(Match("\"out of stock\"", m));
        Assert.True(Match("\"stock: retry\"", m));
        Assert.False(Match("\"in stock\"", m));
        Assert.True(Match("-\"in stock\"", m));
    }

    [Fact]
    public void Fields_contain_and_equal()
    {
        var m = Msg(3, subject: "OrderPlaced", reason: "MaxDeliveryCountExceeded");
        Assert.True(Match("subject:order", m));
        Assert.False(Match("subject=order", m));
        Assert.True(Match("subject=orderplaced", m));
        Assert.True(Match("reason:maxdelivery", m));
        Assert.True(Match("-reason:TTL", m));
        Assert.True(Match("id=m3", m));
        Assert.True(Match("correlation=c3", m));
        Assert.False(Match("session:x", m));
        Assert.True(Match("session!=x", m));
    }

    [Fact]
    public void Application_properties_by_name_with_presence_and_comparisons()
    {
        var m = Msg(1, props: [("region", "EU"), ("total", 450L), ("express", true)]);
        Assert.True(Match("region=eu", m));
        Assert.True(Match("Region:E", m));
        Assert.True(Match("total>300", m));
        Assert.False(Match("total<300", m));
        Assert.True(Match("total>=450", m));
        Assert.True(Match("total=450.0", m));
        Assert.True(Match("express=true", m));
        Assert.True(Match("region:", m));
        Assert.False(Match("customer:", m));
        Assert.True(Match("customer!=vip", m));
        Assert.True(Match("-customer:", m));
    }

    [Fact]
    public void Deliveries_sequence_and_enqueued_compare_as_numbers_and_dates()
    {
        var m = Msg(12, deliveries: 5);
        Assert.True(Match("deliveries>3", m));
        Assert.False(Match("deliveries>5", m));
        Assert.True(Match("seq>=10", m));
        Assert.True(Match("enqueued>2026-11-29T10:05:00Z", m));
        Assert.False(Match("enqueued<2026-11-29", m));
    }

    [Fact]
    public void Type_matches_masstransit_short_full_and_urn_names()
    {
        var m = Envelope(1, OrderSubmitted, """{"orderId":"x1"}""");
        Assert.True(Match("type=OrderSubmitted", m));
        Assert.True(Match("type=Sample.Contracts.OrderSubmitted", m));
        Assert.True(Match($"type={OrderSubmitted}", m));
        Assert.True(Match("type:submitted", m));
        Assert.False(Match("type=PaymentCaptured", m));
        Assert.True(Match("type!=PaymentCaptured", m));
        Assert.False(Match("type:anything", Msg(2)));
        Assert.True(Match("x1", m)); // the payload is in the body
    }

    [Fact]
    public void Binary_bodies_are_skipped_without_failing()
    {
        var m = Msg(1, contentType: null) with { Body = new byte[] { 0xff, 0xfe } };
        Assert.False(Match("body:abc", m));
        Assert.True(Match("m1", m));
    }

    [Fact]
    public void Export_embeds_json_bodies_and_keeps_text_and_binary()
    {
        var json = Msg(1, """{"total":450}""", subject: "OrderPlaced", reason: "Bad", props: [("region", "EU"), ("total", 450L)]);
        var text = Msg(2, "plain text", contentType: "text/plain");
        var binary = Msg(3, contentType: null) with { Body = new byte[] { 0xff, 0x00 } };
        var mt = Envelope(4, OrderSubmitted, "{}");

        var output = MessageExport.ToJson(EntityPath.SubscriptionPath("orders", "billing"), SubQueue.DeadLetter, [json, text, binary, mt], "region=EU", DateTimeOffset.UnixEpoch);
        using var doc = JsonDocument.Parse(output);
        var root = doc.RootElement;

        Assert.Equal("orders/subscriptions/billing", root.GetProperty("entity").GetString());
        Assert.Equal("deadLetter", root.GetProperty("subQueue").GetString());
        Assert.Equal("region=EU", root.GetProperty("filter").GetString());
        Assert.Equal(4, root.GetProperty("count").GetInt32());
        var messages = root.GetProperty("messages");
        Assert.Equal(450, messages[0].GetProperty("body").GetProperty("total").GetInt32());
        Assert.Equal("OrderPlaced", messages[0].GetProperty("subject").GetString());
        Assert.Equal("Bad", messages[0].GetProperty("deadLetterReason").GetString());
        Assert.Equal(450, messages[0].GetProperty("applicationProperties").GetProperty("total").GetInt64());
        Assert.False(messages[0].TryGetProperty("sessionId", out _)); // empty system properties are left out
        Assert.Equal("plain text", messages[1].GetProperty("body").GetString());
        Assert.Equal("/wA=", messages[2].GetProperty("bodyBase64").GetString());
        Assert.Equal(OrderSubmitted, messages[3].GetProperty("messageType").GetString());
    }

    [Fact]
    public void Export_file_names_are_safe()
    {
        var at = new DateTimeOffset(2026, 11, 29, 20, 40, 0, TimeSpan.Zero);
        var name = MessageExport.SuggestedFileName(EntityPath.SubscriptionPath("Sample.Contracts/OrderSubmitted", "order-service"), SubQueue.DeadLetter, at);
        Assert.StartsWith("Sample.Contracts_OrderSubmitted-order-service-deadletter-", name, StringComparison.Ordinal);
        Assert.EndsWith(".json", name, StringComparison.Ordinal);
    }

    [Fact]
    public void Resend_copy_drops_the_dead_letter_reason_and_applies_edits()
    {
        var m = Msg(1, "{}", subject: "Old", props: [("DeadLetterReason", "x"), ("DeadLetterErrorDescription", "y"), ("keep", 1L), ("drop", 2L)]);

        var plain = MessageEdit.ToOutgoing(m);
        Assert.Equal("m1", plain.MessageId);
        Assert.Equal(["drop", "keep"], plain.ApplicationProperties.Keys.Order(StringComparer.Ordinal));

        var edited = MessageEdit.ToOutgoing(m, new MessageEdit
        {
            Body = "{\"a\":1}"u8.ToArray(),
            Subject = "New",
            CorrelationId = string.Empty,
            NewMessageId = true,
            SetProperties = new Dictionary<string, object?> { ["added"] = true },
            RemoveProperties = ["drop"],
        });
        Assert.Equal("New", edited.Subject);
        Assert.Null(edited.CorrelationId);
        Assert.NotEqual("m1", edited.MessageId);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(edited.Body.Span));
        Assert.Equal(["added", "keep"], edited.ApplicationProperties.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Editor_for_one_message_only_reports_what_changed()
    {
        var m = Msg(9, """{"a":1}""", subject: "S", props: [("count", 3L), ("label", "x"), ("gone", "y"), ("DeadLetterReason", "r")]);
        var editor = new MessageEditorViewModel(m, "orders", "Local", newMessageId: false);
        Assert.True(editor.IsSingle);
        Assert.Equal(3, editor.Properties.Count); // the dead-letter reason isn't editable
        Assert.True(editor.Build().IsEmpty);

        editor.Body = """{"a":2}""";
        editor.Subject = string.Empty;
        editor.Properties.Single(p => p.Name == "count").Value = "4";
        editor.Properties.Single(p => p.Name == "label").Value = "42";
        editor.Properties.Remove(editor.Properties.Single(p => p.Name == "gone"));
        editor.Properties.Add(new EditPropertyRow { Name = "new", Value = "true" });

        var edit = editor.Build();
        Assert.Equal("""{"a":2}""", Encoding.UTF8.GetString(edit.Body!.Value.Span));
        Assert.Equal(string.Empty, edit.Subject); // cleared
        Assert.Null(edit.CorrelationId); // unchanged
        Assert.Equal(4L, edit.SetProperties["count"]); // stays a number
        Assert.Equal("42", edit.SetProperties["label"]); // stays a string
        Assert.Equal(true, edit.SetProperties["new"]);
        Assert.Equal(["gone"], edit.RemoveProperties);
    }

    [Fact]
    public void Editor_warns_when_a_json_body_does_not_parse()
    {
        var editor = new MessageEditorViewModel(Msg(1), "orders", "Local", newMessageId: true);
        Assert.True(editor.NewMessageId);
        Assert.False(editor.HasBodyWarning);
        editor.Body = "{ broken";
        Assert.True(editor.HasBodyWarning);
    }

    [Fact]
    public void Bulk_editor_sets_and_removes_properties_and_keeps_blank_fields()
    {
        var editor = new MessageEditorViewModel(5, "orders", "Local", newMessageId: false);
        Assert.True(editor.IsBulk);
        Assert.Equal("Resubmit 5", editor.ConfirmLabel);
        editor.Subject = "  ";
        editor.ContentType = "application/json";
        editor.Properties[0].Name = "retry";
        editor.Properties[0].Value = "2";
        editor.RemoveProperties = "MT-Fault-Message, MT-Reason ;x";

        var edit = editor.Build();
        Assert.Null(edit.Subject);
        Assert.Equal("application/json", edit.ContentType);
        Assert.Null(edit.Body);
        Assert.Equal(2L, edit.SetProperties["retry"]);
        Assert.Equal(["MT-Fault-Message", "MT-Reason", "x"], edit.RemoveProperties);
    }
}
