using AZBStudio.Core.Diagnostics;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public sealed class DiagnosticLogTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    [InlineData("Endpoint=sb://a.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=TOPSECRET=;EntityPath=q")]
    [InlineData("Authorization: SharedAccessSignature sr=https%3a%2f%2fa&sig=TOPSECRET%3d&se=1&skn=Root")]
    [InlineData("SharedAccessSignature=SharedAccessSignature sr=a&sig=TOPSECRET&se=1")]
    [InlineData("Authorization: Bearer TOPSECRET.abc")]
    [InlineData("token eyJTOPSECRET.eyJzdWIiOiIx.sig-part was refused")]
    [InlineData("\"access_token\": \"TOPSECRET\"")]
    [InlineData("key abcdefghijklmnopqrstuvwxyzTOPSECRET01234567= was refused")]
    public void Secrets_never_reach_the_log(string text)
    {
        var clean = LogRedactor.Redact(text);

        Assert.DoesNotContain("TOPSECRET", clean, StringComparison.Ordinal);
        Assert.Contains("[redacted]", clean, StringComparison.Ordinal);
    }

    [Fact]
    public void Names_and_tracking_ids_stay()
    {
        const string text = "SharedAccessKeyName=Root; orders/subscriptions/audit; TrackingId:0f8fad5b-d9cb-469f-a165-70867728950e_G1";
        Assert.Equal(text, LogRedactor.Redact(text));
    }

    [Fact]
    public void The_file_rolls_at_its_limit_and_old_ones_are_dropped()
    {
        var path = _dir.File("logs/azbstudio.log");
        var log = new RollingLogFile(path, maxBytes: 200, keep: 2);

        for (var i = 0; i < 20; i++)
        {
            log.Write(LogLevel.Info, $"entry {i} {new string('x', 60)}\nsecond line");
        }

        var files = Directory.GetFiles(Path.GetDirectoryName(path)!).Select(Path.GetFileName).Order();
        Assert.Equal(["azbstudio.1.log", "azbstudio.2.log", "azbstudio.log"], files);
        Assert.All(Directory.GetFiles(Path.GetDirectoryName(path)!), f => Assert.True(new FileInfo(f).Length <= 200));
        Assert.Contains("entry 19", File.ReadAllText(path), StringComparison.Ordinal);
        Assert.Contains($"{Environment.NewLine}    second line", File.ReadAllText(path), StringComparison.Ordinal);
    }

    [Fact]
    public void A_folder_that_cannot_be_written_is_ignored()
    {
        Directory.CreateDirectory(_dir.Path);
        File.WriteAllText(_dir.File("in-the-way"), string.Empty);
        new RollingLogFile(_dir.File("in-the-way/azbstudio.log")).Write(LogLevel.Error, "lost");
    }
}
