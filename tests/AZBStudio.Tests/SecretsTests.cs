using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;

namespace AZBStudio.Tests;

public class SecretsTests
{
    [Fact]
    public void Keychain_command_quotes_and_escapes_the_secret()
    {
        var command = KeychainCommand.BuildAddCommand("azbstudio/profile/1", "a\"b\\c d;e");

        Assert.Equal("add-generic-password -U -s \"AZBStudio\" -a \"azbstudio/profile/1\" -w \"a\\\"b\\\\c d;e\"\n", command);
    }

    [Fact]
    public void Connection_string_info_reads_host_and_flags()
    {
        var info = ConnectionStringInfo.Parse("Endpoint=sb://contoso.servicebus.windows.net/;SharedAccessKeyName=Root;SharedAccessKey=abc==");

        Assert.Equal("contoso.servicebus.windows.net", info.Host);
        Assert.True(info.HasKey);
        Assert.Null(info.Validate());
    }

    [Theory]
    [InlineData("", "Endpoint")]
    [InlineData("Endpoint=sb://a.servicebus.windows.net/", "SharedAccessKey")]
    public void Connection_string_info_explains_problems(string connectionString, string expected)
    {
        Assert.Contains(expected, ConnectionStringInfo.Parse(connectionString).Validate(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Linux_secret_tool_round_trip_when_available()
    {
        if (!OperatingSystem.IsLinux() || !LibSecretStore.IsAvailable)
        {
            Assert.Skip("secret-tool is not installed.");
            return;
        }

        var store = new LibSecretStore();
        var key = "azbstudio/test/" + Guid.NewGuid().ToString("N");
        try
        {
            await store.SetAsync(key, "s3cret", TestContext.Current.CancellationToken);
            Assert.Equal("s3cret", await store.GetAsync(key, TestContext.Current.CancellationToken));
        }
        finally
        {
            await store.DeleteAsync(key, TestContext.Current.CancellationToken);
        }
    }
}
