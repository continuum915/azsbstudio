using AZBStudio.Core.Entities;
using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public class RuntimeCountsLoaderTests
{
    [Fact]
    public async Task Fetches_only_visible_rows_with_limited_concurrency()
    {
        var inFlight = 0;
        var maxInFlight = 0;
        var fetched = new List<EntityPath>();
        using var loader = new RuntimeCountsLoader(
            async (path, ct) =>
            {
                var now = Interlocked.Increment(ref inFlight);
                maxInFlight = Math.Max(maxInFlight, now);
                await Task.Delay(20, ct);
                Interlocked.Decrement(ref inFlight);
                lock (fetched)
                {
                    fetched.Add(path);
                }

                return new EntityRuntimeCounts(1, 0, 0, 0, DateTimeOffset.UtcNow);
            },
            maxInFlight: 3,
            debounce: TimeSpan.FromMilliseconds(10));

        var rows = Enumerable.Range(0, 10).Select(i => new EntityRowViewModel(EntityPath.Queue($"q{i}"))).ToList();
        var topic = new EntityRowViewModel(EntityPath.TopicPath("t"));
        foreach (var row in rows)
        {
            loader.RowShown(row);
        }

        loader.RowShown(topic);
        loader.RowHidden(rows[9]);
        await loader.RefreshVisibleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(9, fetched.Distinct().Count());
        Assert.DoesNotContain(EntityPath.TopicPath("t"), fetched);
        Assert.True(maxInFlight <= 3);
        Assert.All(rows.Take(9), r => Assert.Equal("1", r.ActiveCountText));
    }

    [Fact]
    public async Task Not_found_raises_an_event()
    {
        using var loader = new RuntimeCountsLoader(
            (_, _) => throw new InvalidOperationException("The messaging entity could not be found. (404)"),
            debounce: TimeSpan.FromHours(1)); // only the explicit refresh below fetches
        EntityPath? missing = null;
        loader.EntityNotFound += (_, p) => missing = p;

        loader.RowShown(new EntityRowViewModel(EntityPath.Queue("gone")));
        await loader.RefreshVisibleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(EntityPath.Queue("gone"), missing);
    }
}
