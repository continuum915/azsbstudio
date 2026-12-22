using System.Collections.Concurrent;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;

namespace AZBStudio.ServiceBus;

/// <summary>Session listing, locking, state and purge over the profile's <see cref="ServiceBusClient"/>.</summary>
internal sealed class ServiceBusSessionService(ServiceBusClient client) : ISessionService
{
    private const int PurgeParallelism = 8;

    public async Task<IReadOnlyList<string>> ListAsync(EntityPath path, int max, CancellationToken cancellationToken = default)
    {
        var ids = new List<string>();
        var sessions = path.Kind switch
        {
            EntityKind.Queue => client.GetMessageSessionsAsync(path.Name, cancellationToken),
            EntityKind.Subscription => client.GetMessageSessionsAsync(path.Topic!, path.Name, cancellationToken),
            _ => throw NotReceivable(path),
        };
        await foreach (var id in sessions.ConfigureAwait(false))
        {
            if (ids.Count >= max)
            {
                break;
            }

            ids.Add(id);
        }

        return ids;
    }

    public async Task<ISessionLock?> AcceptAsync(EntityPath path, string? sessionId, TimeSpan maxWait, CancellationToken cancellationToken = default)
    {
        if (sessionId is not null)
        {
            return new SessionLock(await AcceptAsync(path, sessionId, ServiceBusReceiveMode.PeekLock, cancellationToken).ConfigureAwait(false));
        }

        // The broker answers only once a session is available, up to the client's own timeout of a minute.
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        wait.CancelAfter(maxWait);
        try
        {
            var receiver = path.Kind switch
            {
                EntityKind.Queue => await client.AcceptNextSessionAsync(path.Name, cancellationToken: wait.Token).ConfigureAwait(false),
                EntityKind.Subscription => await client.AcceptNextSessionAsync(path.Topic, path.Name, cancellationToken: wait.Token).ConfigureAwait(false),
                _ => throw NotReceivable(path),
            };
            return new SessionLock(receiver);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.ServiceTimeout)
        {
            return null;
        }
    }

    public async Task<SessionPurgeResult> PurgeAsync(EntityPath path, string? sessionId, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var ids = sessionId is not null ? [sessionId] : await ListAsync(path, int.MaxValue, cancellationToken).ConfigureAwait(false);
        long deleted = 0;
        var inUse = 0;
        await Parallel.ForEachAsync(
            ids,
            new ParallelOptions { MaxDegreeOfParallelism = PurgeParallelism, CancellationToken = cancellationToken },
            async (id, token) =>
            {
                ServiceBusSessionReceiver receiver;
                try
                {
                    receiver = await AcceptAsync(path, id, ServiceBusReceiveMode.ReceiveAndDelete, token).ConfigureAwait(false);
                }
                catch (SessionException)
                {
                    Interlocked.Increment(ref inUse);
                    return;
                }

                await using (receiver.ConfigureAwait(false))
                {
                    // Peeking answers at once, so a session with only state (or a drained one) costs no waiting.
                    while ((await receiver.PeekMessagesAsync(1, 0, token).ConfigureAwait(false)).Count > 0)
                    {
                        var taken = await receiver.ReceiveMessagesAsync(500, TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                        if (taken.Count == 0)
                        {
                            break; // What's left is deferred or scheduled, which receiving never returns.
                        }

                        progress?.Report(Interlocked.Add(ref deleted, taken.Count));
                    }
                }
            }).ConfigureAwait(false);
        return new SessionPurgeResult(deleted, inUse);
    }

    internal async Task<ServiceBusSessionReceiver> AcceptAsync(EntityPath path, string sessionId, ServiceBusReceiveMode mode, CancellationToken cancellationToken)
    {
        var options = new ServiceBusSessionReceiverOptions { ReceiveMode = mode };
        try
        {
            return path.Kind switch
            {
                EntityKind.Queue => await client.AcceptSessionAsync(path.Name, sessionId, options, cancellationToken).ConfigureAwait(false),
                EntityKind.Subscription => await client.AcceptSessionAsync(path.Topic, path.Name, sessionId, options, cancellationToken).ConfigureAwait(false),
                _ => throw NotReceivable(path),
            };
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.SessionCannotBeLocked)
        {
            throw SessionException.InUse(sessionId, ex);
        }
    }

    private static NotSupportedException NotReceivable(EntityPath path) => new($"Cannot receive from a {path.Kind}.");

    private sealed class SessionLock(ServiceBusSessionReceiver receiver) : ISessionLock
    {
        private readonly ConcurrentDictionary<string, ServiceBusReceivedMessage> _locked = new(StringComparer.Ordinal);

        public string SessionId => receiver.SessionId;

        public DateTimeOffset LockedUntil => receiver.SessionLockedUntil;

        public Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default) =>
            GuardAsync<IReadOnlyList<ServiceBusMessageView>>(async () =>
            {
                var messages = await receiver.ReceiveMessagesAsync(maxMessages, maxWait, cancellationToken).ConfigureAwait(false);
                foreach (var m in messages)
                {
                    _locked[m.LockToken] = m;
                }

                return [.. messages.Select(m => ServiceBusMessageService.ToView(m) with { LockToken = m.LockToken })];
            });

        public Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(message);
            if (message.LockToken is null || !_locked.TryGetValue(message.LockToken, out var received))
            {
                throw SessionException.LockLost(SessionId);
            }

            return GuardAsync(async () =>
            {
                await ServiceBusMessageService.SettleAsync(receiver, received, action, cancellationToken).ConfigureAwait(false);
                _locked.TryRemove(message.LockToken, out _);
                return true;
            });
        }

        public Task<ReadOnlyMemory<byte>?> GetStateAsync(CancellationToken cancellationToken = default) =>
            GuardAsync<ReadOnlyMemory<byte>?>(async () =>
                (await receiver.GetSessionStateAsync(cancellationToken).ConfigureAwait(false))?.ToMemory());

        public Task SetStateAsync(ReadOnlyMemory<byte>? state, CancellationToken cancellationToken = default) =>
            GuardAsync(async () =>
            {
                await receiver.SetSessionStateAsync(state is { } bytes ? new BinaryData(bytes) : null, cancellationToken).ConfigureAwait(false);
                return true;
            });

        public Task RenewAsync(CancellationToken cancellationToken = default) =>
            GuardAsync(async () =>
            {
                await receiver.RenewSessionLockAsync(cancellationToken).ConfigureAwait(false);
                return true;
            });

        public ValueTask DisposeAsync() => receiver.DisposeAsync();

        private async Task<T> GuardAsync<T>(Func<Task<T>> action)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (ServiceBusException ex) when (ex.Reason is ServiceBusFailureReason.SessionLockLost or ServiceBusFailureReason.MessageLockLost)
            {
                throw SessionException.LockLost(SessionId, ex);
            }
        }
    }
}
