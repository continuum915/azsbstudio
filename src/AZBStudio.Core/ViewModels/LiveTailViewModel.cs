using System.Collections.ObjectModel;
using System.Globalization;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>What every live tail of a connection shares.</summary>
public sealed record LiveTailContext(
    ConnectionProfile Profile,
    IEntityManager Entities,
    IMessageService Messages,
    ICaptureStore Store,
    Func<RoutingGraph> Graph,
    MessageTypeCatalog Catalog,
    IDialogService? Dialogs = null,
    Action<EntityPath, ServiceBusMessageView>? EditAndSend = null,
    CaptureOptions? Options = null,
    TimeProvider? Time = null);

/// <summary>One place a running tail reads, for the line of sources.</summary>
public sealed class LiveTailSourceViewModel : ObservableObject
{
    internal LiveTailSourceViewModel(TailSource source, CaptureSession session)
    {
        Source = source;
        Session = session;
        session.Changed += (_, _) => OnPropertyChanged(string.Empty);
    }

    public TailSource Source { get; }

    internal CaptureSession Session { get; }

    public string Name => Source.Path.Name;

    public string Text => $"{Name} · {Session.Count:N0}";

    public bool IsProblem => Session.State is CaptureState.Failed or CaptureState.Reconnecting;

    public string Tip => Problem ?? Source.Kind switch
    {
        TailSourceKind.Copy => $"Every message, through a temporary subscription{(Source.RulesFrom is { } from ? $" with the rules of {from.Name}" : string.Empty)}",
        _ => "Peeked, without locking anything",
    };

    public string? Problem => Session.State switch
    {
        CaptureState.Failed => Session.Error,
        CaptureState.Reconnecting => $"Reconnecting. {Session.LastProblem}",
        _ => null,
    };
}

/// <summary>
/// The Live tab: messages appear as they arrive, without being taken from their consumers. It reads through the same
/// sessions as a capture but saves nothing, keeps only the newest messages, and runs until it's stopped, also while
/// another entity is open.
/// </summary>
public sealed partial class LiveTailViewModel : ViewModelBase, IAsyncDisposable
{
    public const int MaxRows = 2000;

    private const long MaxBytes = 64L * 1024 * 1024;

    /// <summary>A failed message stays in its _error queue, so checking there less often misses nothing.</summary>
    private static readonly TimeSpan SideQueueInterval = TimeSpan.FromSeconds(1);

    private readonly LiveTailContext _context;
    private readonly TimeProvider _time;

    /// <summary>Everything kept, oldest first. <see cref="Rows"/> is what the filter shows of it.</summary>
    private readonly List<LiveTailRowViewModel> _all = [];

    /// <summary>Messages seen at a topic or in the queue but not yet at the other, by message ID.</summary>
    private readonly Dictionary<(TailSourceKind Kind, string Id), List<LiveTailRowViewModel>> _unpaired = [];

    private MessageFilter _filter = MessageFilter.Empty;
    private CancellationTokenSource? _starting;
    private long _bytes;
    private long _arrived;
    private bool _isCounting;

    public LiveTailViewModel(EntityPath path, LiveTailContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        Path = path;
        _context = context;
        _time = context.Time ?? TimeProvider.System;
        Inspector = new MessageInspectorViewModel(context.EditAndSend is { } send ? row => send(Path, row.Message) : null);
    }

    public EntityPath Path { get; }

    public string Name => Path.Name;

    /// <summary>Running started, stopped or failed.</summary>
    internal event EventHandler? RunningChanged;

    // ---- Before starting ----

    private TailPlan Plan => TailPlan.For(Path, _context.Graph(), _context.Catalog.Topology, _context.Profile, CopyFeeds);

    public string? Problem => Plan.Problem;

    /// <summary>Also read the topics that forward to this queue, through copies of the subscriptions that feed it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Problem), nameof(Note))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial bool CopyFeeds { get; set; } = true;

    public bool HasFeeds => Plan.FeedCount > 0;

    public string FeedsText
    {
        get
        {
            var feeds = Plan.FeedCount;
            return feeds == 1 ? "Include the subscription that forwards here"
                : feeds > TailPlan.MaxFeeds ? $"Include the first {TailPlan.MaxFeeds} of the {feeds} subscriptions that forward here"
                : $"Include the {feeds} subscriptions that forward here";
        }
    }

    public string Note
    {
        get
        {
            const string Safe = "Your subscriptions and consumers aren't affected.";
            var plan = Plan;
            var copies = plan.Sources.Count(s => s.Kind == TailSourceKind.Copy);
            var sides = string.Join(" and ", plan.Sources.Where(s => s.Kind is TailSourceKind.Error or TailSourceKind.Skipped).Select(s => s.Path.Name));
            var also = sides.Length == 0 ? string.Empty : $" Failed and skipped messages show too, from {sides}.";
            return Path.Kind switch
            {
                EntityKind.Topic => $"Shows every new message, through a temporary subscription that gets its own copy. {Safe} It's removed when you stop. Needs Manage permission.",
                EntityKind.Subscription when copies > 0 => $"Shows every new message this subscription's rules let in, through a temporary subscription with the same rules. {Safe} It's removed when you stop. Needs Manage permission.",
                EntityKind.Queue when copies > 0 => $"Shows everything {(copies == 1 ? "it sends" : "they send")} here, however fast it's consumed, through {(copies == 1 ? "a temporary subscription that's" : $"{copies} temporary subscriptions that are")} removed when you stop. "
                    + $"Messages sent straight to the queue are found by peeking, so one consumed between two checks is missed.{also} {Safe}",
                _ => $"Peeks again and again without locking anything, so a message that's consumed between two checks is missed.{also} {Safe}",
            };
        }
    }

    [ObservableProperty]
    public partial PollChoice Poll { get; set; } = CapturesViewModel.DefaultPoll;

    public bool CanChoosePoll => Plan.Sources.Any(s => s.Kind == TailSourceKind.Peek);

    /// <summary>The entity list changed, so what can be watched may have too.</summary>
    internal void RefreshPlan()
    {
        OnPropertyChanged(nameof(Problem));
        OnPropertyChanged(nameof(Note));
        OnPropertyChanged(nameof(HasFeeds));
        OnPropertyChanged(nameof(FeedsText));
        OnPropertyChanged(nameof(CanChoosePoll));
        StartCommand.NotifyCanExecuteChanged();
    }

    // ---- Running ----

    [ObservableProperty]
    public partial IReadOnlyList<LiveTailSourceViewModel> Sources { get; private set; } = [];

    public bool HasSources => Sources.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle), nameof(EmptyText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand), nameof(StopCommand))]
    public partial bool IsRunning { get; private set; }

    public bool IsIdle => !IsRunning;

    [ObservableProperty]
    public partial DateTimeOffset? StartedAt { get; private set; }

    public string? StateText
    {
        get
        {
            if (!IsRunning)
            {
                return StartedAt is null ? null : "Stopped";
            }

            List<CaptureState> states = [.. Sources.Select(s => s.Session.State)];
            return _starting is not null || states.Contains(CaptureState.Starting) ? "Starting…"
                : states.Contains(CaptureState.Stopping) ? "Stopping…"
                : states.Contains(CaptureState.Reconnecting) ? "Reconnecting…"
                : $"since {Clock(StartedAt)}";
        }
    }

    public bool IsLive => IsRunning && _starting is null && Sources.All(s => s.Session.State is CaptureState.Recording);

    /// <summary>What went wrong, and gaps: one line each.</summary>
    public string? ProblemText
    {
        get
        {
            List<string> lines = [.. Sources.Where(s => s.Problem is not null).Select(s => $"{s.Name}: {s.Problem}")];
            lines.AddRange(Sources.SelectMany(s => s.Session.Notes.Select(n => $"{s.Name}, {Clock(n.At)}: {n.Text}")));
            return lines.Count == 0 ? null : string.Join("\n", lines);
        }
    }

    /// <summary>
    /// Messages that went through the queue unseen. Sequence numbers count everything that went through it; the ones a
    /// topic's copy showed were seen, whether or not a peek caught them too.
    /// </summary>
    internal long Unseen => Path.Kind == EntityKind.Queue && Sources.FirstOrDefault(s => s.Source.Kind == TailSourceKind.Peek)?.Session is { } peek
        ? Math.Max(0, peek.Count + peek.Missed - _arrived)
        : 0;

    public string? UnseenText => Unseen is var n and > 0
        ? $"About {n:N0} more {(n == 1 ? "message" : "messages")} went through {Name} between two checks and couldn't be shown."
            + (Sources.Any(s => s.Source.Kind == TailSourceKind.Copy) ? " They were sent straight to the queue, or delivered again." : string.Empty)
        : null;

    private bool CanStart() => !IsRunning && Problem is null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!CanStart())
        {
            return;
        }

        var plan = Plan;
        using var starting = new CancellationTokenSource();
        _starting = starting;
        _arrived = 0;
        _isCounting = false;
        _unpaired.Clear();
        Sources = [];
        Status = null;
        StartedAt = _time.GetUtcNow();
        IsRunning = true;
        OnStateChanged();
        RunningChanged?.Invoke(this, EventArgs.Empty);
        try
        {
            var rules = await Task.WhenAll(plan.Sources.Select(s => RulesForAsync(s, starting.Token))).ConfigureAwait(true);
            if (!starting.IsCancellationRequested)
            {
                Sources = [.. plan.Sources.Zip(rules, CreateSource)];
            }
        }
        catch (OperationCanceledException) when (starting.IsCancellationRequested)
        {
        }
#pragma warning disable CA1031 // Shown on the tab; nothing was started.
        catch (Exception ex)
        {
            Status = $"Couldn't start. {ErrorMessages.Describe(ex, _context.Profile)}";
        }
#pragma warning restore CA1031
        finally
        {
            _starting = null;
        }

        foreach (var source in Sources)
        {
            source.Session.Start();
        }

        OnStateChanged();
    }

    /// <summary>The feeding subscription's rules as they are now; the list in the app can be a while old.</summary>
    private async Task<IReadOnlyList<RuleSettings>?> RulesForAsync(TailSource source, CancellationToken cancellationToken) =>
        source.RulesFrom is { } from
            ? await _context.Entities.GetRulesAsync(from.Topic!, from.Name, cancellationToken).ConfigureAwait(true)
            : null;

    private LiveTailSourceViewModel CreateSource(TailSource source, IReadOnlyList<RuleSettings>? rules)
    {
        var info = new CaptureInfo
        {
            Id = Guid.NewGuid(),
            ProfileId = _context.Profile.Id,
            Path = source.Path,
            Rules = rules,
            IsTail = true,
            StartedAt = _time.GetUtcNow(),
        };
        var options = (_context.Options ?? new CaptureOptions()) with { MaxMessages = int.MaxValue, MaxBytes = long.MaxValue };
        if (_context.Options is null)
        {
            options = options with { PollInterval = source.Kind == TailSourceKind.Peek ? Poll.Interval : SideQueueInterval };
        }

        var session = new CaptureSession(info, _context.Entities, _context.Messages, _context.Store, _context.Profile, options, _time);
        session.Captured += (_, messages) => Add(source, messages);
        session.Changed += (_, _) => OnStateChanged();
        return new LiveTailSourceViewModel(source, session);
    }

    private bool CanStop() => IsRunning && (_starting is not null || Sources.Any(s => s.Session.IsRunning && s.Session.State != CaptureState.Stopping));

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (_starting is { } starting)
        {
            await starting.CancelAsync().ConfigureAwait(true);
        }

        await Task.WhenAll(Sources.Select(s => s.Session.StopAsync())).ConfigureAwait(true);
    }

    private void OnStateChanged()
    {
        var running = _starting is not null || Sources.Any(s => s.Session.IsRunning);
        var changed = running != IsRunning;
        IsRunning = running;
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(IsLive));
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(UnseenText));
        StopCommand.NotifyCanExecuteChanged();
        if (changed)
        {
            RunningChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnSourcesChanged(IReadOnlyList<LiveTailSourceViewModel> value) => OnPropertyChanged(nameof(HasSources));

    // ---- Messages ----

    /// <summary>What the filter shows, newest first. Stands still while paused.</summary>
    public ObservableCollection<LiveTailRowViewModel> Rows { get; } = [];

    public bool HasRows => _all.Count > 0;

    public string? EmptyText => IsRunning && _all.Count == 0 ? "Nothing yet. New messages appear here as they arrive." : null;

    public MessageInspectorViewModel Inspector { get; }

    [ObservableProperty]
    public partial LiveTailRowViewModel? SelectedRow { get; set; }

    partial void OnSelectedRowChanged(LiveTailRowViewModel? value) => Inspector.Message = value?.Row;

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    partial void OnFilterTextChanged(string value)
    {
        _filter = MessageFilter.Parse(value);
        ShowRows();
    }

    [ObservableProperty]
    public partial string? Status { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseText))]
    public partial bool IsPaused { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseText))]
    public partial int NewWhilePaused { get; private set; }

    public string PauseText => !IsPaused ? "Pause" : NewWhilePaused == 0 ? "Resume" : $"Resume ({NewWhilePaused:N0} new)";

    /// <summary>Holds the list still to read it. Messages keep being collected, and show on resume.</summary>
    [RelayCommand]
    private void TogglePause()
    {
        IsPaused = !IsPaused;
        NewWhilePaused = 0;
        if (!IsPaused)
        {
            ShowRows();
        }
    }

    public string? CountText => _all.Count == 0
        ? null
        : (_filter.IsEmpty ? $"{_all.Count:N0} {(_all.Count == 1 ? "message" : "messages")}" : $"{Rows.Count:N0} of {_all.Count:N0} match")
            + (_all.Count >= MaxRows ? ". Older ones have dropped off the list" : string.Empty);

    [RelayCommand]
    private void Clear()
    {
        _all.Clear();
        _bytes = 0;
        NewWhilePaused = 0;
        ShowRows();
    }

    private void Add(TailSource source, IReadOnlyList<ServiceBusMessageView> messages)
    {
        _context.Catalog.Record(source.Path, messages);
        var now = _time.GetUtcNow();

        // Counting what went through a queue that was empty begins at the first message seen in it.
        var isCountStart = source.Kind == TailSourceKind.Peek && !_isCounting
            && Sources.FirstOrDefault(s => s.Source == source)?.Session.StartedEmpty == true;
        _isCounting |= source.Kind == TailSourceKind.Peek;
        _arrived = isCountStart ? 0 : _arrived;
        foreach (var message in messages)
        {
            if (IsAlreadyShown(source, message))
            {
                _arrived += isCountStart ? 1 : 0;
                continue;
            }

            var row = new LiveTailRowViewModel(new MessageRowViewModel(message), source, now);
            if (source.Kind is TailSourceKind.Copy or TailSourceKind.Peek)
            {
                _arrived++;
                Remember(row);
            }

            // Sources are read separately, so a batch can hold messages older than ones already shown.
            var at = _all.Count;
            while (at > 0 && _all[at - 1].At > row.At)
            {
                at--;
            }

            _all.Insert(at, row);
            _bytes += row.Size;
            if (IsPaused)
            {
                NewWhilePaused++;
            }
            else if (_filter.Matches(row.Row.Searchable))
            {
                var top = 0;
                while (top < Rows.Count && Rows[top].At > row.At)
                {
                    top++;
                }

                Rows.Insert(top, row);
            }
        }

        while (_all.Count > MaxRows || (_bytes > MaxBytes && _all.Count > 1))
        {
            var oldest = _all[0];
            _all.RemoveAt(0);
            _bytes -= oldest.Size;
            Forget(oldest);
            if (!IsPaused && Rows.Count > 0 && ReferenceEquals(Rows[^1], oldest))
            {
                Rows.RemoveAt(Rows.Count - 1);
            }
        }

        OnRowsChanged();
    }

    /// <summary>
    /// The same message seen at its topic and in the queue is one row. Each row pairs once, so a message that's
    /// delivered again, or published twice with one ID, gets a row of its own.
    /// </summary>
    private bool IsAlreadyShown(TailSource source, ServiceBusMessageView message)
    {
        TailSourceKind? other = source.Kind switch
        {
            TailSourceKind.Copy => TailSourceKind.Peek,
            TailSourceKind.Peek => TailSourceKind.Copy,
            _ => null,
        };
        if (other is not { } kind || string.IsNullOrEmpty(message.MessageId) || !_unpaired.TryGetValue((kind, message.MessageId), out var rows))
        {
            return false;
        }

        Forget(rows[0]);
        return true;
    }

    private void Remember(LiveTailRowViewModel row)
    {
        if (string.IsNullOrEmpty(row.Row.MessageId))
        {
            return;
        }

        var key = (row.Source.Kind, row.Row.MessageId);
        if (!_unpaired.TryGetValue(key, out var rows))
        {
            _unpaired[key] = rows = [];
        }

        rows.Add(row);
    }

    private void Forget(LiveTailRowViewModel row)
    {
        var key = (row.Source.Kind, row.Row.MessageId);
        if (_unpaired.TryGetValue(key, out var rows) && rows.Remove(row) && rows.Count == 0)
        {
            _unpaired.Remove(key);
        }
    }

    private void ShowRows()
    {
        var keep = SelectedRow;
        Rows.Clear();
        foreach (var row in _all.AsEnumerable().Reverse())
        {
            if (_filter.Matches(row.Row.Searchable))
            {
                Rows.Add(row);
            }
        }

        SelectedRow = keep is not null && Rows.Contains(keep) ? keep : null;
        OnRowsChanged();
    }

    private void OnRowsChanged()
    {
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(UnseenText));
        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool CanExport() => _context.Dialogs is not null && Rows.Count > 0;

    /// <summary>Saves the messages shown, oldest first, in the same format as the Messages tab's export.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        if (_context.Dialogs is not { } dialogs)
        {
            return;
        }

        List<ServiceBusMessageView> rows = [.. Rows.Reverse().Select(r => r.Row.Message)];
        var filter = _filter.IsEmpty ? null : FilterText.Trim();
        var now = _time.GetUtcNow();
        var file = await dialogs.PickSaveFileAsync(
            $"Export {rows.Count:N0} {(rows.Count == 1 ? "message" : "messages")}",
            "live-" + MessageExport.SuggestedFileName(Path, SubQueue.None, now),
            "JSON",
            "*.json").ConfigureAwait(true);
        if (file is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file, MessageExport.ToJson(Path, SubQueue.None, rows, filter, now), cancellationToken).ConfigureAwait(true);
            Status = $"Exported {rows.Count:N0} to {System.IO.Path.GetFileName(file)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't export. {ex.Message}";
        }
    }

    private static string Clock(DateTimeOffset? at) => at?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) ?? string.Empty;

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(true);
}
