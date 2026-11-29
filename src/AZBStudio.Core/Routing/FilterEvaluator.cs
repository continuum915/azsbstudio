using System.Globalization;
using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Routing;

public enum FilterOutcome
{
    Match,
    NoMatch,

    /// <summary>The filter uses syntax we don't evaluate locally; the broker decides.</summary>
    Unknown,
}

/// <param name="Reason">Plain-language reason, e.g. "region is 'US', the rule needs 'EU'".</param>
public sealed record FilterResult(FilterOutcome Outcome, string Reason)
{
    public bool IsMatch => Outcome == FilterOutcome.Match;
}

/// <summary>Evaluates subscription filters against a test message, locally.</summary>
public static class FilterEvaluator
{
    public static FilterResult Evaluate(FilterSettings filter, TestMessage message)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(message);

        return filter.Kind switch
        {
            FilterKind.True => new FilterResult(FilterOutcome.Match, "Matches every message"),
            FilterKind.False => new FilterResult(FilterOutcome.NoMatch, "This rule never matches (FALSE filter)"),
            FilterKind.Sql => EvaluateSql(filter.SqlExpression ?? string.Empty, message),
            FilterKind.Correlation => EvaluateCorrelation(filter.Correlation ?? new CorrelationFilterSettings(), message),
            _ => new FilterResult(FilterOutcome.Unknown, "Unknown filter type"),
        };
    }

    public static FilterResult EvaluateSql(string expression, TestMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);
        SqlNode node;
        try
        {
            node = SqlFilter.Parse(expression);
        }
        catch (SqlFilterException ex)
        {
            return new FilterResult(FilterOutcome.Unknown, $"Can't evaluate locally: {ex.Message}");
        }

        var evaluator = new SqlFilter.Evaluator(message);
        var result = evaluator.Test(node);
        return result == true
            ? new FilterResult(FilterOutcome.Match, $"Matches {expression.Trim()}")
            : new FilterResult(FilterOutcome.NoMatch, Capitalize(evaluator.FailReason ?? $"Doesn't match {expression.Trim()}"));
    }

    public static FilterResult EvaluateCorrelation(CorrelationFilterSettings filter, TestMessage message)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(message);

        var conditions = filter.Conditions().ToList();
        if (conditions.Count == 0)
        {
            return new FilterResult(FilterOutcome.Match, "Empty correlation filter matches every message");
        }

        foreach (var (name, expected) in conditions)
        {
            string? actual;
            if (TestMessage.IsSystemProperty(name) && !filter.Properties.Any(p => p.Name == name))
            {
                actual = message.SystemProperty(name);
            }
            else
            {
                actual = message.Properties.TryGetValue(name, out var v) ? Format(v) : null;
            }

            if (actual is null)
            {
                return new FilterResult(FilterOutcome.NoMatch, $"{name} is not set, the rule needs '{expected}'");
            }

            if (!string.Equals(actual, expected, StringComparison.Ordinal))
            {
                return new FilterResult(FilterOutcome.NoMatch, $"{name} is '{actual}', the rule needs '{expected}'");
            }
        }

        return new FilterResult(FilterOutcome.Match, $"Matches {filter.Describe()}");
    }

    private static string? Format(object? value) => value switch
    {
        null => null,
        bool b => b ? "True" : "False",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
