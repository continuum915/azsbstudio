using AZBStudio.Core.Profiles;
using AZBStudio.Core.ViewModels;
using AZBStudio.Tests.Fakes;

namespace AZBStudio.Tests;

public class ProfileEditorViewModelTests
{
    private readonly FakeConnectionService _connections = new();

    [Fact]
    public void New_profile_defaults_to_the_local_emulator()
    {
        var editor = new ProfileEditorViewModel(_connections) { Name = "Local" };

        var (profile, secret) = editor.Build();

        var emulator = Assert.IsType<EmulatorProfile>(profile);
        Assert.Equal("localhost", emulator.Host);
        Assert.Equal(5300, emulator.ManagementPort);
        Assert.Equal(DefaultProfiles.EmulatorDefaultSasKey, secret);
        Assert.True(editor.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void Name_is_required()
    {
        var editor = new ProfileEditorViewModel(_connections);

        Assert.Equal("Give the profile a name.", editor.ValidationError);
        Assert.False(editor.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void Entity_scoped_connection_string_keeps_the_entity_it_is_for()
    {
        var editor = new ProfileEditorViewModel(_connections)
        {
            Name = "x",
            IsAzure = true,
            ConnectionString = "Endpoint=sb://a.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=v;EntityPath=orders",
        };

        Assert.Null(editor.ValidationError);
        Assert.Equal("orders", Assert.IsType<AzureProfile>(editor.Build().Profile).EntityPath);
    }

    [Fact]
    public void Entra_profile_needs_a_namespace_and_stores_no_secret()
    {
        var editor = new ProfileEditorViewModel(_connections) { Name = "prod", IsAzure = true, UseEntraId = true };
        Assert.NotNull(editor.ValidationError);

        editor.FullyQualifiedNamespace = "contoso.servicebus.windows.net";
        editor.UseAzureCli = true;
        editor.ReadOnly = true;
        var (profile, secret) = editor.Build();

        var azure = Assert.IsType<AzureProfile>(profile);
        Assert.Equal(AzureAuthMode.EntraId, azure.AuthMode);
        Assert.Equal(EntraCredentialKind.AzureCli, azure.EntraCredential);
        Assert.True(azure.IsReadOnly);
        Assert.Null(secret);
    }

    [Fact]
    public void Editing_keeps_the_id_and_loads_the_secret()
    {
        var existing = new EmulatorProfile { Name = "Local", Host = "devbox", ContainerName = "sb" };

        var editor = new ProfileEditorViewModel(_connections, existing, "secret-key");
        var (profile, secret) = editor.Build();

        Assert.False(editor.IsNew);
        Assert.Equal(existing.Id, profile.Id);
        Assert.Equal("devbox", ((EmulatorProfile)profile).Host);
        Assert.Equal("secret-key", secret);
    }

    [Fact]
    public async Task Test_connection_uses_the_unsaved_secret_and_shows_the_result()
    {
        _connections.TestResult = Core.Services.ConnectionTestResult.Failed("Unauthorized", TimeSpan.Zero);
        var editor = new ProfileEditorViewModel(_connections) { Name = "Local", SasKey = "typed-key" };

        await editor.TestConnectionCommand.ExecuteAsync(null);

        Assert.Equal("typed-key", _connections.Tests.Single().Secret);
        Assert.False(editor.TestSucceeded);
        Assert.Equal("Unauthorized", editor.TestResult);
    }
}
