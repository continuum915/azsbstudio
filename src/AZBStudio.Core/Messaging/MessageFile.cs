using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Messaging;

/// <summary>
/// Messages read from a file, to import. Each message's sequence number is its place in the file (from 1), since the
/// one it had belongs to the queue it came from.
/// </summary>
public sealed record MessageFile(string Name, IReadOnlyList<ServiceBusMessageView> Messages)
{
    /// <summary>Where the messages were when they were saved, when the file says.</summary>
    public EntityPath? Source { get; init; }

    public SubQueue SubQueue { get; init; }

    /// <summary>When the file was exported, or its capture started.</summary>
    public DateTimeOffset? SavedAt { get; init; }

    public bool IsCapture { get; init; }

    /// <summary>One line for each message that couldn't be read; the others can still be imported.</summary>
    public IReadOnlyList<string> Problems { get; init; } = [];

    /// <summary>Saved before files kept reply-to, To, time to live and (in an export) every property's type.</summary>
    public bool IsOlderFormat { get; init; }

    /// <summary>
    /// The messages a run didn't send: the ones that failed, and everything after the point it stopped. Messages are
    /// tried in order, so what was done and what failed say how far it got.
    /// </summary>
    public MessageFile Without(IReadOnlyList<ServiceBusMessageView> tried, TransferResult result)
    {
        ArgumentNullException.ThrowIfNull(tried);
        ArgumentNullException.ThrowIfNull(result);
        var failed = result.Failures.Select(f => f.SequenceNumber).ToHashSet();
        var reached = result.Done + result.Failures.Count;
        return this with { Messages = [.. tried.Where((m, i) => i >= reached || failed.Contains(m.SequenceNumber))], Problems = [] };
    }
}
