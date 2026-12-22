using System.Globalization;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Messaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>One capture in the list: running, or saved from earlier. Its messages load when it's first opened.</summary>
public sealed partial class CaptureItemViewModel : ObservableObject
{
    private readonly CaptureSummary? _saved;

    public CaptureItemViewModel(CaptureSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Session = session;
        Info = session.Info;
        IsLoaded = true;
        session.Captured += OnCaptured;
        session.Changed += (_, _) => OnPropertyChanged(string.Empty);
    }

    public CaptureItemViewModel(CaptureSummary saved)
    {
        ArgumentNullException.ThrowIfNull(saved);
        _saved = saved;
        Info = saved.Info;
    }

    public CaptureSession? Session { get; }

    public CaptureInfo Info { get; }

    internal List<MessageRowViewModel> Rows { get; } = [];

    /// <summary>The rows just added to <see cref="Rows"/>.</summary>
    internal event EventHandler<IReadOnlyList<MessageRowViewModel>>? RowsAdded;

    internal bool IsLoaded { get; private set; }

    internal void SetLoaded(IEnumerable<ServiceBusMessageView> messages)
    {
        Rows.AddRange(messages.Select(m => new MessageRowViewModel(m)));
        IsLoaded = true;
    }

    private void OnCaptured(object? sender, IReadOnlyList<ServiceBusMessageView> messages)
    {
        List<MessageRowViewModel> added = [.. messages.Select(m => new MessageRowViewModel(m))];
        Rows.AddRange(added);
        RowsAdded?.Invoke(this, added);
    }

    public bool IsRunning => Session?.IsRunning == true;

    public bool CanStop => IsRunning && Session!.State != CaptureState.Stopping;

    public string Name => Info.Path.Name;

    public string KindLetter => Info.IsTopic ? "T" : "Q";

    public bool IsTopic => Info.IsTopic;

    public bool IsQueue => !Info.IsTopic;

    public int Count => Session?.Count ?? _saved!.Count;

    public long Missed => Session?.Missed ?? _saved!.Missed;

    public bool HasMissed => Missed > 0;

    public bool IsProblem => Session?.State is CaptureState.Failed or CaptureState.Reconnecting;

    public string CountText => $"{Count:N0} {(Count == 1 ? "message" : "messages")}" + (HasMissed ? $", about {Missed:N0} missed" : string.Empty);

    public string? MissedText => HasMissed
        ? $"About {Missed:N0} more {(Missed == 1 ? "message" : "messages")} went through {Name} between two checks and couldn't be captured. Sequence numbers show how many, not what they were."
        : null;

    public string StateText => Session?.State switch
    {
        CaptureState.Starting => "Starting…",
        CaptureState.Recording => $"Recording since {When(Info.StartedAt)}",
        CaptureState.Reconnecting => "Reconnecting…",
        CaptureState.Stopping => "Stopping…",
        CaptureState.Failed => $"Failed at {When(Session.StoppedAt ?? Info.StartedAt)}",
        _ => (Session?.StoppedAt ?? _saved?.StoppedAt) is { } at
            ? $"{When(Info.StartedAt)} to {When(at)}"
            : $"{When(Info.StartedAt)}, ended when the app closed unexpectedly",
    };

    public string? ProblemText => Session?.State switch
    {
        CaptureState.Failed => Session.Error,
        CaptureState.Reconnecting => Session.LastProblem,
        _ => null,
    };

    public string? FilterText => Info.Filter is null ? null : $"Only: {Info.Filter}";

    /// <summary>Everything that affects how complete this capture is.</summary>
    public string? NotesText
    {
        get
        {
            // A failure's reason is also a note in the saved file; while the app is open it's shown as the problem.
            var notes = (Session?.Notes ?? _saved!.Notes).Where(n => n.Text != ProblemText).Select(n => $"{When(n.At)}  {n.Text}").ToList();
            return notes.Count == 0 ? null : string.Join("\n", notes);
        }
    }

    private static string When(DateTimeOffset at)
    {
        var local = at.ToLocalTime();
        return local.ToString(local.Date == DateTime.Today ? "HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    }
}
