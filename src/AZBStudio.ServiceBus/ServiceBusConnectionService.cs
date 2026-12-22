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
            var (messaging, admin, _) = await clientFactory.CreateAsync(profile, secret, cancellationToken).ConfigureAwait(false);
            await using (messaging.ConfigureAwait(false))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                var properties = await admin.GetNamespacePropertiesAsync(timeout.Token).ConfigureAwait(false);
                var connected = $"Connected to {properties.Value.Name} in {stopwatch.ElapsedMilliseconds} ms";
                return profile is AzureProfile && !await CanListAsync(admin, timeout.Token).ConfigureAwait(false)
                    ? ConnectionTestResult.Ok($"{connected}. This key can't list entities (that needs Manage), so you'll add queues and topics by name.", stopwatch.Elapsed)
                    : ConnectionTestResult.Ok(connected, stopwatch.Elapsed);
            }
        }
        catch (UnauthorizedAccessException ex) when (LimitedAccess.CanStillConnect(ex, profile, namespaceKnown: false))
        {
            // Data roles and keys for one entity can't read the namespace, which is no reason to refuse the profile.
            return ConnectionTestResult.Ok(
                "Signed in, but without the rights to look at the namespace, so this can't be checked further. You'll add queues and topics by name.",
                stopwatch.Elapsed);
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

    private static async Task<bool> CanListAsync(ServiceBusAdministrationClient admin, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var _ in admin.GetQueuesAsync(cancellationToken).ConfigureAwait(false))
            {
                break;
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string TimeoutMessage(ConnectionProfile profile) => profile is EmulatorProfile e
        ? $"No answer from the emulator admin API at {e.Host}:{e.ManagementPort} within 15 s. Is the emulator (2.0 or later) running?"
        : "No answer within 15 s.";

    public async Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default)
    {
        var (messaging, admin, pacer) = await clientFactory.CreateAsync(profile, null, cancellationToken).ConfigureAwait(false);
        return new ServiceBusProfileConnection(profile, messaging, admin, pacer);
    }

    private sealed class ServiceBusProfileConnection(
        ConnectionProfile profile,
        ServiceBusClient messaging,
        ServiceBusAdministrationClient admin,
        RequestPacer? pacer) : IProfileConnection
    {
        public ConnectionProfile Profile { get; } = profile;

        public IMessageService Messages { get; } = new ServiceBusMessageService(messaging);

        // The emulator's runtime properties always report zero, so count by peeking there instead.
        public IEntityManager Entities { get; } = profile is EmulatorProfile
            ? new EmulatorCountingEntityManager(new AzureEntityManager(admin), messaging)
            : new AzureEntityManager(admin, pacer);

        public async ValueTask DisposeAsync()
        {
            await Messages.DisposeAsync().ConfigureAwait(false);
        }
    }
}
