using System.Diagnostics;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Opens and tests connections for Azure and emulator profiles.</summary>
public sealed class ServiceBusConnectionService(ServiceBusClientFactory clientFactory) : IConnectionService
{
    public async Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var (messaging, admin) = await clientFactory.CreateAsync(profile, cancellationToken).ConfigureAwait(false);
            await using (messaging.ConfigureAwait(false))
            {
                var properties = await admin.GetNamespacePropertiesAsync(cancellationToken).ConfigureAwait(false);
                return ConnectionTestResult.Ok($"Connected to {properties.Value.Name}", stopwatch.Elapsed);
            }
        }
#pragma warning disable CA1031 // A failed test is a result to show, not an exception to throw.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ConnectionTestResult.Failed(ex.Message, stopwatch.Elapsed);
        }
#pragma warning restore CA1031
    }

    public async Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
    {
        var (messaging, admin) = await clientFactory.CreateAsync(profile, cancellationToken).ConfigureAwait(false);
        return new ServiceBusProfileConnection(profile, messaging, admin);
    }

    private sealed class ServiceBusProfileConnection(
        ConnectionProfile profile,
        ServiceBusClient messaging,
        ServiceBusAdministrationClient admin) : IProfileConnection
    {
        public ConnectionProfile Profile { get; } = profile;

        public IEntityManager Entities { get; } = new AzureEntityManager(admin);

        public IMessageService Messages { get; } = new ServiceBusMessageService(messaging);

        public async ValueTask DisposeAsync()
        {
            await Messages.DisposeAsync().ConfigureAwait(false);
        }
    }
}
