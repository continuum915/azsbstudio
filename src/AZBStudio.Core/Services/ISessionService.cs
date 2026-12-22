using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.Services;

/// <summary>
/// Sessions of a session-enabled queue or subscription. Its messages can be peeked like any other's, but receiving
/// them needs a lock on one session at a time, which keeps every other consumer out of that session.
/// </summary>
public interface ISessionService
{
    /// <summary>
    /// Lists the IDs of sessions that hold messages or stored state, without locking any. Stops after
    /// <paramref name="max"/>.
    /// </summary>
    Task<IReadOnlyList<string>> ListAsync(EntityPath path, int max, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks a session, or with no <paramref name="sessionId"/> the next one the broker has messages for. Returns null
    /// when no session became available within <paramref name="maxWait"/> (only without an ID).
    /// </summary>
    /// <exception cref="SessionException">Another consumer holds the session.</exception>
    Task<ISessionLock?> AcceptAsync(EntityPath path, string? sessionId, TimeSpan maxWait, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the messages of one session, or of every session. Sessions other consumers hold are skipped and counted.
    /// Session state is kept. Reports the running count deleted.
    /// </summary>
    Task<SessionPurgeResult> PurgeAsync(EntityPath path, string? sessionId, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>A session locked by this app. Disposing it releases the session and any messages not settled.</summary>
public interface ISessionLock : IAsyncDisposable
{
    string SessionId { get; }

    DateTimeOffset LockedUntil { get; }

    Task<IReadOnlyList<ServiceBusMessageView>> ReceiveAsync(int maxMessages, TimeSpan maxWait, CancellationToken cancellationToken = default);

    Task SettleAsync(ServiceBusMessageView message, SettleAction action, CancellationToken cancellationToken = default);

    /// <summary>The session's stored state, or null when it has none.</summary>
    Task<ReadOnlyMemory<byte>?> GetStateAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the session's state; null clears it.</summary>
    Task SetStateAsync(ReadOnlyMemory<byte>? state, CancellationToken cancellationToken = default);

    Task RenewAsync(CancellationToken cancellationToken = default);
}

/// <summary>What a purge did: messages deleted, and sessions skipped because another consumer holds them.</summary>
public sealed record SessionPurgeResult(long Deleted, int SessionsInUse);

/// <summary>A session can't be used: another consumer holds it, or this app's lock on it ended. The message says which.</summary>
public sealed class SessionException : InvalidOperationException
{
    public SessionException()
    {
    }

    public SessionException(string message)
        : base(message)
    {
    }

    public SessionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public static SessionException InUse(string sessionId, Exception? inner = null) =>
        new($"Session {sessionId} is locked by another consumer. Try again once it's released.", inner!);

    public static SessionException LockLost(string sessionId, Exception? inner = null) =>
        new($"The lock on session {sessionId} has ended, so its messages are available again. Receive again to carry on.", inner!);
}
