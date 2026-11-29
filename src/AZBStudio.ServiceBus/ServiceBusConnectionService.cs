using System.Diagnostics;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Opens and tests connections for Azure and emulator profiles.</summary>
public sealed class ServiceBusConnectionService(ServiceBusClientFactory clientFactory) : IConnectionService
{
    public async Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, string? secret = null, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var (messaging, admin) = await clientFactory.CreateAsync(profile, secret, cancellationToken).ConfigureAwait(false);
            await using (messaging.ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var properties = await admin.GetNamespacePropertiesAsync(timeout.Token).ConfigureAwait(false);
                return ConnectionTestResult.Ok($"Connected to {properties.Value.Name} in {stopwatch.ElapsedMilliseconds} ms", stopwatch.Elapsed);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ConnectionTestResult.Failed(TimeoutMessage(profile), stopwatch.Elapsed);
        }
#pragma warning disable CA1031 // A failed test is a result to show, not an exception to throw.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ConnectionTestResult.Failed(ErrorMessages.Describe(ex, profile), stopwatch.Elapsed);
        }
#pragma warning restore CA1031
    }

    private static string TimeoutMessage(ConnectionProfile profile) => profile is EmulatorProfile e
        ? $"No answer from the emulator admin API at {e.Host}:{e.ManagementPort} within 15 s. Is the emulator (2.0 or later) running?"
        : "No answer within 15 s.";

    public async Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
    {
        var (messaging, admin) = await clientFactory.CreateAsync(profile, null, cancellationToken).ConfigureAwait(false);
        return new ServiceBusProfileConnection(profile, messaging, admin);
    }

    private sealed class ServiceBusProfileConnection(
        ConnectionProfile profile,
        ServiceBusClient messaging,
        ServiceBusAdministrationClient admin) : IProfileConnection
    {
        public ConnectionProfile Profile { get; } = profile;

        public IMessageService Messages { get; } = new ServiceBusMessageService(messaging);

        // The emulator's runtime properties always report zero, so count by peeking there instead.
        public IEntityManager Entities { get; } = profile is EmulatorProfile
            ? new EmulatorCountingEntityManager(new AzureEntityManager(admin), messaging)
            : new AzureEntityManager(admin);

        public async ValueTask DisposeAsync()
        {
            await Messages.DisposeAsync().ConfigureAwait(false);
        }
    }
}
