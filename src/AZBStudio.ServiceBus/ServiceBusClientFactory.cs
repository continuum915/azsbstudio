using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Builds the messaging and administration clients for a profile.</summary>
public sealed class ServiceBusClientFactory(ISecretStore secrets)
{
    public async Task<(ServiceBusClient Messaging, ServiceBusAdministrationClient Administration)> CreateAsync(
        ConnectionProfile profile,
        string? secretOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);

        switch (profile)
        {
            case EmulatorProfile emulator:
                {
                    var key = await RequireSecretAsync(profile, secretOverride, cancellationToken).ConfigureAwait(false);
                    return (
                        new ServiceBusClient(EmulatorConnectionStrings.ForMessaging(emulator, key)),
                        new ServiceBusAdministrationClient(EmulatorConnectionStrings.ForAdministration(emulator, key), AdminOptions()));
                }

            case AzureProfile { AuthMode: AzureAuthMode.ConnectionString }:
                {
                    var connectionString = await RequireSecretAsync(profile, secretOverride, cancellationToken).ConfigureAwait(false);
                    return (new ServiceBusClient(connectionString), new ServiceBusAdministrationClient(connectionString, AdminOptions()));
                }

            case AzureProfile { AuthMode: AzureAuthMode.EntraId } azure:
                {
                    if (string.IsNullOrWhiteSpace(azure.FullyQualifiedNamespace))
                    {
                        throw new InvalidOperationException($"Profile '{azure.Name}' needs a namespace host name for Entra ID sign-in.");
                    }

                    var credential = CreateCredential(azure);
                    return (
                        new ServiceBusClient(azure.FullyQualifiedNamespace, credential),
                        new ServiceBusAdministrationClient(azure.FullyQualifiedNamespace, credential, AdminOptions()));
                }

            default:
                throw new NotSupportedException($"Unsupported profile type {profile.GetType().Name}.");
        }
    }

    /// <summary>Fail fast enough for an interactive app: two retries, short delays.</summary>
    internal static ServiceBusAdministrationClientOptions AdminOptions()
    {
        var options = new ServiceBusAdministrationClientOptions();
        options.Retry.MaxRetries = 2;
        options.Retry.Delay = TimeSpan.FromMilliseconds(400);
        options.Retry.MaxDelay = TimeSpan.FromSeconds(3);
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(30);
        return options;
    }

    internal static TokenCredential CreateCredential(AzureProfile profile) => profile.EntraCredential switch
    {
        EntraCredentialKind.AzureCli => new AzureCliCredential(new AzureCliCredentialOptions { TenantId = profile.TenantId }),
        _ => new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions { TenantId = profile.TenantId }),
    };

    private async Task<string> RequireSecretAsync(ConnectionProfile profile, string? secretOverride, CancellationToken cancellationToken) =>
        (string.IsNullOrEmpty(secretOverride) ? null : secretOverride)
        ?? await secrets.GetAsync(profile.SecretKey, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"No secret saved for profile '{profile.Name}'.");
}
