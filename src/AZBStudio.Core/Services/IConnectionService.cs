using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Services;

/// <summary>An open connection to one profile: its entity manager and message service.</summary>
public interface IProfileConnection : IAsyncDisposable
{
    ConnectionProfile Profile { get; }

    IEntityManager Entities { get; }

    IMessageService Messages { get; }
}

/// <summary>Opens and tests connections for any profile kind.</summary>
public interface IConnectionService
{
    /// <summary>
    /// Checks that the profile can reach its namespace. <paramref name="secret"/> overrides the stored
    /// secret, so an unsaved profile can be tested from the editor.
    /// </summary>
    Task<ConnectionTestResult> TestAsync(ConnectionProfile profile, string? secret = null, CancellationToken cancellationToken = default);

    Task<IProfileConnection> ConnectAsync(ConnectionProfile profile, CancellationToken cancellationToken = default);
}

public sealed record ConnectionTestResult(bool Success, string Message, TimeSpan Elapsed)
{
    public static ConnectionTestResult Ok(string message, TimeSpan elapsed) => new(true, message, elapsed);

    public static ConnectionTestResult Failed(string message, TimeSpan elapsed) => new(false, message, elapsed);
}
