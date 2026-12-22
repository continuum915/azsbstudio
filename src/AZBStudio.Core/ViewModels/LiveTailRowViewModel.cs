using System.Globalization;
using AZBStudio.Core.Capture;

namespace AZBStudio.Core.ViewModels;

/// <summary>One message in a live tail, with where it was seen.</summary>
public sealed class LiveTailRowViewModel(MessageRowViewModel row, TailSource source, DateTimeOffset seenAt)
{
    public MessageRowViewModel Row { get; } = row;

    public TailSource Source { get; } = source;

    /// <summary>When it arrived. A scheduled message carries the time it's scheduled for, so that's when it was seen.</summary>
    public DateTimeOffset At { get; } = row.IsScheduled ? seenAt : row.Message.EnqueuedTime;

    public string TimeText => At.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.CurrentCulture);

    public string Title => string.IsNullOrEmpty(Row.Title) ? "(no subject)" : Row.Title;

    public bool IsError => Source.Kind == TailSourceKind.Error;

    public bool IsSkipped => Source.Kind == TailSourceKind.Skipped;

    /// <summary>Where it was seen, when that isn't an outcome: the topic it was published to, or the entity itself.</summary>
    public string? SourceText => IsError || IsSkipped ? null : Source.Kind == TailSourceKind.Copy ? $"via {Source.Path.Name}" : $"in {Source.Path.Name}";

    /// <summary>MassTransit's exception message on an _error message.</summary>
    public string? Fault => IsError && Row.Message.ApplicationProperties.TryGetValue("MT-Fault-Message", out var text)
        ? Convert.ToString(text, CultureInfo.InvariantCulture)?.ReplaceLineEndings(" ")
        : null;

    internal long Size => Row.Message.Body.Length;
}
