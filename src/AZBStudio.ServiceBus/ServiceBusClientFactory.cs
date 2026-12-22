using AZBStudio.Core.Profiles;
using AZBStudio.Core.Secrets;
using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>The clients for one profile. <paramref name="Pacer"/> spaces out the management requests on Azure; null on the emulator.</summary>
internal sealed record ServiceBusClients(ServiceBusClient Messaging, ServiceBusAdministrationClient Administration, RequestPacer? Pacer);

/// <summary>Builds the messaging and administration clients for a profile.</summary>
public sealed class ServiceBusClientFactory(ISecretStore secrets)
{
    internal async Task<ServiceBusClients> CreateAsync(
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
                    return new ServiceBusClients(
                        new ServiceBusClient(EmulatorConnectionStrings.ForMessaging(emulator, key)),
                        new ServiceBusAdministrationClient(EmulatorConnectionStrings.ForAdministration(emulator, key), AdminOptions()),
                        null);
                }

            case AzureProfile { AuthMode: AzureAuthMode.ConnectionString }:
                {
                    var connectionString = await RequireSecretAsync(profile, secretOverride, cancellationToken).ConfigureAwait(false);
                    var pacer = new RequestPacer(TimeProvider.System);
                    return new ServiceBusClients(
                        new ServiceBusClient(connectionString),
                        new ServiceBusAdministrationClient(connectionString, AzureAdminOptions(pacer)),
                        pacer);
                }

            case AzureProfile { AuthMode: AzureAuthMode.EntraId } azure:
                {
                    if (string.IsNullOrWhiteSpace(azure.FullyQualifiedNamespace))
                    {
                        throw new InvalidOperationException($"Profile '{azure.Name}' needs a namespace host name for Entra ID sign-in.");
                    }

                    var credential = CreateCredential(azure);
                    var pacer = new RequestPacer(TimeProvider.System);
                    return new ServiceBusClients(
                        new ServiceBusClient(azure.FullyQualifiedNamespace, credential),
                        new ServiceBusAdministrationClient(azure.FullyQualifiedNamespace, credential, AzureAdminOptions(pacer)),
                        pacer);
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

    /// <summary>On Azure, requests are also paced and a throttled one gets more time (see <see cref="ManagementRetryPolicy"/>).</summary>
    internal static ServiceBusAdministrationClientOptions AzureAdminOptions(RequestPacer pacer, TimeProvider? time = null)
    {
        var options = AdminOptions();
        options.RetryPolicy = new ManagementRetryPolicy();
        options.AddPolicy(new ManagementRequestPolicy(pacer, time ?? TimeProvider.System), HttpPipelinePosition.PerRetry);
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
