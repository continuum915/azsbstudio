using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Capture;

public enum CaptureState
{
    Starting,
    Recording,

    /// <summary>Reading failed and is being retried.</summary>
    Reconnecting,
    Stopping,
    Stopped,

    /// <summary>Ended by an error. What was captured before it is kept.</summary>
    Failed,
}

/// <summary>What a capture records: a topic (every new message) or a queue (best effort, by peeking).</summary>
public sealed record CaptureInfo
{
    public required Guid Id { get; init; }

    public required Guid ProfileId { get; init; }

    public required EntityPath Path { get; init; }

    /// <summary>A SQL filter for the temporary subscription; null records everything. Topics only.</summary>
    public string? Filter { get; init; }

    /// <summary>
    /// The temporary subscription's rules, copied from another subscription so it gets the same messages. Null uses
    /// <see cref="Filter"/>. An empty list means that subscription gets nothing.
    /// </summary>
    public IReadOnlyList<RuleSettings>? Rules { get; init; }

    /// <summary>
    /// A live tail: messages are only shown, never saved. Just the temporary subscription's name goes to disk while it
    /// exists, so a crash doesn't leave it behind.
    /// </summary>
    public bool IsTail { get; init; }

    public DateTimeOffset StartedAt { get; init; }

    public bool IsTopic => Path.Kind == EntityKind.Topic;
}

/// <summary>Something that happened during a capture that affects how complete it is.</summary>
public sealed record CaptureNote(DateTimeOffset At, string Text);

/// <summary>A saved capture without its messages, for the list.</summary>
public sealed record CaptureSummary(CaptureInfo Info, int Count, long Missed, DateTimeOffset? StoppedAt, IReadOnlyList<CaptureNote> Notes)
{
    /// <summary>A temporary subscription this capture never got to remove, because the app was killed or offline.</summary>
    public EntityPath? LeftoverSubscription { get; init; }
}

public static class CaptureSubscription
{
    public const string Prefix = "azbstudio-capture-";

    public static string NewName() => Prefix + Guid.NewGuid().ToString("N")[..12];

    /// <summary>True for a subscription a capture created (this app's or another copy of it).</summary>
    public static bool Is(EntityPath path) =>
        path.Kind == EntityKind.Subscription && path.Name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);
}
