using AZBStudio.Core.Navigation;

namespace AZBStudio.Tests;

public class PrefixTreeTests
{
    private static PrefixGroup<string> Build(params string[] names) => PrefixTree.Build(names, n => n);

    /// <summary>The tree as indented text: "+label (count)" for groups, "label" for leaves.</summary>
    private static List<string> Shape(PrefixGroup<string> group, int depth = 0)
    {
        var lines = new List<string>();
        var pad = new string(' ', depth * 2);
        foreach (var g in group.Groups)
        {
            lines.Add($"{pad}+{g.Label} ({g.Count})");
            lines.AddRange(Shape(g, depth + 1));
        }

        lines.AddRange(group.Leaves.Select(l => pad + l.Label));
        return lines;
    }

    [Fact]
    public void Groups_shared_prefixes_and_merges_single_child_chains()
    {
        var tree = Build(
            "company.messages.workqueues.v1.salesorders.jobs.icreatejobticket",
            "company.messages.workqueues.v1.salesorders.jobs.icanceljobticket",
            "company.messages.lifecycle.v1.salesorders.isubmitworkflow",
            "company.messages.proofing.v1/icreatejobproof",
            "company.messages.v1/icreatejobproofresult",
            "sales_order_submit_workflow",
            "productionlog.start",
            "productionlog.stop",
            "rules.salesorder.change");

        Assert.Equal(
        [
            "+company.messages (5)",
            "  +workqueues.v1.salesorders.jobs (2)",
            "    icanceljobticket",
            "    icreatejobticket",
            "  lifecycle.v1.salesorders.isubmitworkflow",
            "  proofing.v1/icreatejobproof",
            "  v1/icreatejobproofresult",
            "+productionlog (2)",
            "  start",
            "  stop",
            "rules.salesorder.change",
            "sales_order_submit_workflow",
        ], Shape(tree));
        Assert.Equal(9, tree.Count);
        Assert.Equal("company.messages.workqueues.v1.salesorders.jobs", tree.Groups[0].Groups[0].Prefix);
    }

    [Fact]
    public void Never_splits_on_underscores_or_dashes()
    {
        var tree = Build("order-service", "order-service_error", "order_events");

        Assert.Empty(tree.Groups);
        Assert.Equal(["order-service", "order-service_error", "order_events"], tree.Leaves.Select(l => l.Label));
    }

    [Fact]
    public void A_name_that_is_also_a_prefix_sits_first_in_its_group()
    {
        var tree = Build("productionlog", "productionlog.start", "productionlog.stop");

        var group = Assert.Single(tree.Groups);
        Assert.Equal("productionlog", group.Label);
        Assert.Equal(["productionlog", "start", "stop"], group.Leaves.Select(l => l.Label));
    }

    [Fact]
    public void Leading_trailing_and_doubled_separators_never_make_empty_groups()
    {
        Assert.Equal([(0, 4)], PrefixTree.Segments(".abc"));
        Assert.Equal([(0, 4)], PrefixTree.Segments("abc."));
        Assert.Equal([(0, 5)], PrefixTree.Segments("a..bc"));
        Assert.Equal([(0, 1), (2, 3), (4, 5)], PrefixTree.Segments("a.b/c"));

        var tree = Build(".a.x", ".a.y");
        Assert.Equal(".a", Assert.Single(tree.Groups).Label);
    }

    [Fact]
    public void Prefixes_match_ignoring_case()
    {
        var tree = Build("Contoso.Orders", "contoso.billing");

        var group = Assert.Single(tree.Groups);
        Assert.Equal(2, group.Count);
        Assert.Equal(["billing", "Orders"], group.Leaves.Select(l => l.Label));
    }

    [Fact]
    public void Builds_a_large_namespace_quickly()
    {
        var names = Enumerable.Range(0, 5000)
            .Select(i => $"company.messages.area{i % 40}.v{i % 3}.domain{i % 17}.item{i}")
            .ToList();

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var tree = PrefixTree.Build(names, n => n);
        watch.Stop();

        Assert.Equal(5000, tree.Count);
        Assert.True(watch.ElapsedMilliseconds < 500, $"Took {watch.ElapsedMilliseconds} ms");
    }
}
