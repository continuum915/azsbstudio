using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;

namespace AZBStudio.Tests;

public sealed class JsonProfileStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "azbstudio-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Missing_file_loads_empty()
    {
        var store = new JsonProfileStore(Path.Combine(_dir, "profiles.json"));

        Assert.Empty(await store.LoadAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Round_trips_both_profile_kinds_without_secrets()
    {
        var path = Path.Combine(_dir, "profiles.json");
        var store = new JsonProfileStore(path);
        ConnectionProfile[] profiles =
        [
            new EmulatorProfile { Name = "Local", ConfigJsonPath = "/tmp/Config.json", ContainerName = "sb" },
            new AzureProfile
            {
                Name = "Prod",
                AuthMode = AzureAuthMode.EntraId,
                FullyQualifiedNamespace = "contoso.servicebus.windows.net",
                EntraCredential = EntraCredentialKind.AzureCli,
                ReadOnly = true,
                AutoRefresh = AutoRefreshInterval.FiveMinutes,
            },
        ];

        await store.SaveAsync(profiles, TestContext.Current.CancellationToken);
        var loaded = await store.LoadAsync(TestContext.Current.CancellationToken);

        Assert.Equal(profiles, loaded);
        Assert.True(loaded[1].IsReadOnly);
        var json = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Assert.Contains("\"kind\": \"emulator\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("SharedAccessKey=", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Defaults_seed_an_emulator_profile_and_its_key()
    {
        var store = new JsonProfileStore(Path.Combine(_dir, "profiles.json"));
        var secrets = new InMemorySecretStore();

        await DefaultProfiles.EnsureAsync(store, secrets, TestContext.Current.CancellationToken);

        var profile = Assert.IsType<EmulatorProfile>(Assert.Single(await store.LoadAsync(TestContext.Current.CancellationToken)));
        Assert.Equal(DefaultProfiles.EmulatorDefaultSasKey, await secrets.GetAsync(profile.SecretKey, TestContext.Current.CancellationToken));
    }
}
