namespace AZBStudio.Core.Messaging;

/// <summary>How a message to be moved or copied is changed on the way.</summary>
public sealed record TransferOptions
{
    /// <summary>Changes applied to each copy, or null to send it as it was.</summary>
    public MessageEdit? Edit { get; init; }

    /// <summary>
    /// Drops MassTransit's fault headers (<c>MT-Fault-*</c>, <c>MT-Reason</c>, <c>MT-Redelivery-Count</c>), so a message
    /// taken out of an error queue starts its retries afresh and a later fault isn't mixed up with the old one.
    /// </summary>
    public bool DropMassTransitFaultHeaders { get; init; }

    public static TransferOptions Default { get; } = new();

    public static TransferOptions WithEdit(MessageEdit? edit) => new() { Edit = edit };

    /// <summary>Application properties dropped from every copy: what dead-lettering added.</summary>
    public static IReadOnlyList<string> DeadLetterProperties { get; } = ["DeadLetterReason", "DeadLetterErrorDescription"];

    /// <summary>True for the headers MassTransit adds when a message faults or is redelivered.</summary>
    public static bool IsMassTransitFaultHeader(string name) =>
        name.StartsWith("MT-Fault-", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "MT-Reason", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "MT-Redelivery-Count", StringComparison.OrdinalIgnoreCase);

    /// <summary>The names in <paramref name="properties"/> that these options drop.</summary>
    public IEnumerable<string> PropertiesToDrop(IEnumerable<string> properties) =>
        properties.Where(name => DeadLetterProperties.Contains(name, StringComparer.Ordinal)
            || (DropMassTransitFaultHeaders && IsMassTransitFaultHeader(name))).ToList();
}

/// <summary>What happened to one message that couldn't simply be moved or copied.</summary>
public enum TransferProblem
{
    /// <summary>It was no longer there, or another receiver held it.</summary>
    NotFound,

    /// <summary>Its copy wasn't accepted; the original is untouched.</summary>
    SendFailed,

    /// <summary>Its copy was sent but the original couldn't be removed, so it's in both places.</summary>
    CopiedNotRemoved,
}

public sealed record TransferFailure(long SequenceNumber, TransferProblem Problem, string Reason);

/// <summary>The outcome of a move or copy: how many arrived, and what went wrong with the rest.</summary>
public sealed record TransferResult(int Done, IReadOnlyList<TransferFailure> Failures, string? StoppedReason = null)
{
    public static TransferResult Empty { get; } = new(0, []);

    /// <summary>Stopped part-way by the user; <see cref="Done"/> still counts what was moved before that.</summary>
    public bool Cancelled { get; init; }

    public int Count(TransferProblem problem) => Failures.Count(f => f.Problem == problem);

    public bool Succeeded => Failures.Count == 0 && StoppedReason is null && !Cancelled;
}

/// <summary>Whether a failed send is about the target as a whole or about particular messages.</summary>
public enum TransferErrorKind
{
    /// <summary>The target can't take anything (missing, disabled, no rights, full): stop the run.</summary>
    Target,

    /// <summary>Something about the messages themselves (too big, missing a session ID): skip them and go on.</summary>
    Message,
}

/// <summary>
/// A send that went out in several broker batches failed after the first <see cref="SentCount"/> messages were
/// accepted. Those are in the target; the rest aren't.
/// </summary>
public sealed class PartialSendException : Exception
{
    public PartialSendException()
    {
    }

    public PartialSendException(string message)
        : base(message)
    {
    }

    public PartialSendException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public PartialSendException(int sentCount, Exception innerException)
        : base(innerException?.Message, innerException) => SentCount = sentCount;

    public int SentCount { get; }
}
