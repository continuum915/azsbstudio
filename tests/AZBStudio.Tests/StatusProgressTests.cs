using AZBStudio.Core.ViewModels;

namespace AZBStudio.Tests;

public class StatusProgressTests
{
    /// <summary>The report is caught half-way through showing, which used to let it land after the result.</summary>
    [Fact]
    public async Task A_report_being_shown_cannot_replace_the_result()
    {
        var status = string.Empty;
        using var showing = new ManualResetEventSlim();
        var progress = new StatusProgress<int>(n =>
        {
            showing.Set();
            Thread.Sleep(50);
            status = $"{n} so far";
        });
        await Task.Run(() => progress.Report(1), TestContext.Current.CancellationToken);
        showing.Wait(TestContext.Current.CancellationToken);

        progress.Finish();
        status = "Done";
        progress.Report(2);
        await Task.Delay(150, TestContext.Current.CancellationToken);

        Assert.Equal("Done", status);
    }
}
