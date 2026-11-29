using AZBStudio.Core.Entities;
using AZBStudio.Core.Routing;

namespace AZBStudio.Tests;

public class SqlFilterTests
{
    private static TestMessage Msg(params (string Key, object? Value)[] props) =>
        new() { Properties = props.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal) };

    private static FilterOutcome Eval(string expr, TestMessage msg) => FilterEvaluator.EvaluateSql(expr, msg).Outcome;

    [Theory]
    [InlineData("region = 'EU'", FilterOutcome.Match)]
    [InlineData("region = 'eu'", FilterOutcome.NoMatch)]
    [InlineData("region <> 'US'", FilterOutcome.Match)]
    [InlineData("region != 'EU'", FilterOutcome.NoMatch)]
    [InlineData("total > 300", FilterOutcome.Match)]
    [InlineData("total >= 400.5 AND region = 'EU'", FilterOutcome.NoMatch)]
    [InlineData("total < 1000 OR missing = 1", FilterOutcome.Match)]
    [InlineData("NOT (region = 'US')", FilterOutcome.Match)]
    [InlineData("region IN ('EU', 'UK')", FilterOutcome.Match)]
    [InlineData("region NOT IN ('EU', 'UK')", FilterOutcome.NoMatch)]
    [InlineData("name LIKE 'Ord%'", FilterOutcome.Match)]
    [InlineData("name LIKE 'Ord_r-1'", FilterOutcome.Match)]
    [InlineData("name NOT LIKE '%x%'", FilterOutcome.Match)]
    [InlineData("code LIKE '50!%' ESCAPE '!'", FilterOutcome.Match)]
    [InlineData("missing IS NULL", FilterOutcome.Match)]
    [InlineData("region IS NOT NULL", FilterOutcome.Match)]
    [InlineData("EXISTS(region)", FilterOutcome.Match)]
    [InlineData("EXISTS(missing)", FilterOutcome.NoMatch)]
    [InlineData("user.region = 'EU'", FilterOutcome.Match)]
    [InlineData("sys.Label = 'OrderPlaced'", FilterOutcome.Match)]
    [InlineData("sys.Subject = 'OrderPlaced'", FilterOutcome.Match)]
    [InlineData("total * 2 = 800", FilterOutcome.Match)]
    [InlineData("total - -1 = 401", FilterOutcome.Match)]
    [InlineData("vip", FilterOutcome.Match)]
    [InlineData("vip = TRUE", FilterOutcome.Match)]
    [InlineData("1=1", FilterOutcome.Match)]
    [InlineData("missing = 'x'", FilterOutcome.NoMatch)]
    [InlineData("NOT (missing = 'x')", FilterOutcome.NoMatch)]
    [InlineData("[odd name] = 'yes'", FilterOutcome.Match)]
    [InlineData("o'brien = 1", FilterOutcome.Unknown)]
    [InlineData("newid() = 'x'", FilterOutcome.Unknown)]
    [InlineData("region = ", FilterOutcome.Unknown)]
    public void Evaluates_common_filters(string expr, FilterOutcome expected)
    {
        var msg = Msg(("region", "EU"), ("total", 400L), ("name", "Order-1"), ("code", "50%"), ("vip", true), ("odd name", "yes"))
            with
        { Subject = "OrderPlaced" };

        Assert.Equal(expected, Eval(expr, msg));
    }

    [Fact]
    public void String_literal_with_escaped_quote()
    {
        Assert.Equal(FilterOutcome.Match, Eval("name = 'O''Brien'", Msg(("name", "O'Brien"))));
    }

    [Fact]
    public void Number_and_string_never_equal()
    {
        Assert.Equal(FilterOutcome.NoMatch, Eval("total = '400'", Msg(("total", 400L))));
    }

    [Fact]
    public void Reason_names_the_actual_and_expected_values()
    {
        var result = FilterEvaluator.EvaluateSql("region = 'EU'", Msg(("region", "US")));
        Assert.Equal("region is 'US', the rule needs 'EU'", result.Reason);
    }

    [Fact]
    public void Reason_when_property_missing()
    {
        Assert.Equal("region is not set", FilterEvaluator.EvaluateSql("region = 'EU'", Msg()).Reason);
        Assert.Equal("total is 100, the rule needs more than 300", FilterEvaluator.EvaluateSql("total > 300", Msg(("total", 100L))).Reason);
        Assert.Equal("total is 100, the rule needs more than 300", FilterEvaluator.EvaluateSql("300 < total", Msg(("total", 100L))).Reason);
    }

    [Fact]
    public void Unknown_reason_says_it_cant_evaluate()
    {
        var result = FilterEvaluator.EvaluateSql("newid() = 'x'", Msg());
        Assert.StartsWith("Can't evaluate locally", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Action_sets_and_removes_properties()
    {
        var msg = SqlFilter.ApplyAction("SET priority = 'high', score = total + 1; REMOVE region", Msg(("region", "EU"), ("total", 4L)));
        Assert.Equal("high", msg.Properties["priority"]);
        Assert.Equal("5:Int64", $"{msg.Properties["score"]}:{msg.Properties["score"]?.GetType().Name}");
        Assert.False(msg.Properties.ContainsKey("region"));
    }

    [Fact]
    public void Unparseable_action_leaves_message_alone()
    {
        var msg = Msg(("a", 1L));
        Assert.Same(msg, SqlFilter.ApplyAction("DROP TABLE x", msg));
    }

    [Fact]
    public void Correlation_filter_matches_exactly()
    {
        var filter = new CorrelationFilterSettings { Subject = "OrderPlaced", Properties = [new CorrelationProperty("channel", "sms")] };
        var ok = new TestMessage { Subject = "OrderPlaced", Properties = new Dictionary<string, object?> { ["channel"] = "sms" } };
        Assert.True(FilterEvaluator.EvaluateCorrelation(filter, ok).IsMatch);

        var wrong = ok with { Subject = "orderplaced" };
        var result = FilterEvaluator.EvaluateCorrelation(filter, wrong);
        Assert.Equal(FilterOutcome.NoMatch, result.Outcome);
        Assert.Equal("Subject is 'orderplaced', the rule needs 'OrderPlaced'", result.Reason);
    }

    [Fact]
    public void Correlation_filter_compares_numbers_as_text()
    {
        var filter = new CorrelationFilterSettings { Properties = [new CorrelationProperty("tier", "2", "Int32")] };
        Assert.True(FilterEvaluator.EvaluateCorrelation(filter, Msg(("tier", 2L))).IsMatch);
    }

    [Fact]
    public void Test_message_from_json()
    {
        var msg = TestMessage.FromJson("""{ "Subject": "OrderPlaced", "ApplicationProperties": { "region": "EU", "total": 450, "vip": true } }""", out var error);
        Assert.Null(error);
        Assert.Equal("OrderPlaced", msg!.Subject);
        Assert.Equal(450L, msg.Properties["total"]);
        Assert.Equal(true, msg.Properties["vip"]);

        Assert.Null(TestMessage.FromJson("[1]", out error));
        Assert.NotNull(error);
        Assert.Null(TestMessage.FromJson("{ nope", out error));
        Assert.StartsWith("Not valid JSON", error, StringComparison.Ordinal);
    }
}
