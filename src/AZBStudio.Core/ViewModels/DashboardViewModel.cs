using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>One sample of an entity's counts.</summary>
public sealed record CountSample(DateTimeOffset At, long Active, long DeadLetter, long Scheduled);

/// <summary>
/// A queue, subscription or topic on the dashboard: latest counts, change since the last refresh, and a short history.
/// A topic only has a scheduled count (messages scheduled on it wait there).
/// </summary>
public sealed partial class DashboardRowViewModel(EntityPath path, string kindLetter) : ObservableObject
{
    private readonly List<CountSample> _history = [];

    public EntityPath Path { get; } = path;

    public string KindLetter { get; } = kindLetter;

    public bool IsQueue => Path.Kind == EntityKind.Queue;

    public bool IsSubscription => Path.Kind == EntityKind.Subscription;

    public bool IsTopic => Path.Kind == EntityKind.Topic;

    /// <summary>Queues and topics hold scheduled messages; a subscription only sees them once they're enqueued.</summary>
    public bool CanHaveScheduled => !IsSubscription;

    public bool HasScheduled => CanHaveScheduled && Counts is { Scheduled: > 0 };

    public string Name => Path.Kind == EntityKind.Subscription ? $"{Path.Topic} / {Path.Name}" : Path.Name;

    public IReadOnlyList<CountSample> History => _history;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveText), nameof(DeadLetterText), nameof(ScheduledText), nameof(TransferText), nameof(IsEmpty), nameof(HasDeadLetters), nameof(HasScheduled))]
    public partial EntityRuntimeCounts? Counts { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActiveDeltaText), nameof(HasActiveDelta))]
    public partial long ActiveDelta { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeadLetterDeltaText), nameof(HasDeadLetterDelta))]
    public partial long DeadLetterDelta { get; private set; }

    /// <summary>Why the row is highlighted, or null. Stays for <see cref="DashboardViewModel.SpikeHoldRefreshes"/> refreshes.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSpike), nameof(IsDeadLetterSpike), nameof(IsActiveSpike))]
    public partial string? Spike { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    /// <summary>SVG-style path data for the active-count sparkline (60 × 18).</summary>
    [ObservableProperty]
    public partial string ActiveSpark { get; private set; } = string.Empty;

    /// <summary>Path data for the dead-letter sparkline, on the same scale as <see cref="ActiveSpark"/>.</summary>
    [ObservableProperty]
    public partial string DeadLetterSpark { get; private set; } = string.Empty;

    private int _spikeAge;
    private bool _deadLetterSpike;

    public bool IsSpike => Spike is not null;

    public bool IsDeadLetterSpike => Spike is not null && _deadLetterSpike;

    public bool IsActiveSpike => Spike is not null && !_deadLetterSpike;

    public bool HasError => Error is not null;

    public bool IsEmpty => Counts is { Active: 0, DeadLetter: 0, Scheduled: 0, TransferDeadLetter: 0 };

    public bool HasDeadLetters => Counts is { DeadLetter: > 0 };

    public string ActiveText => Counts is { } c && !IsTopic ? c.Active.ToString("N0", CultureInfo.CurrentCulture) : "–";

    public string DeadLetterText => Counts is { } c && !IsTopic ? c.DeadLetter.ToString("N0", CultureInfo.CurrentCulture) : "–";

    public string ScheduledText => Counts is { } c && CanHaveScheduled ? c.Scheduled.ToString("N0", CultureInfo.CurrentCulture) : "–";

    public string TransferText => Counts is { } c && !IsTopic ? c.TransferDeadLetter.ToString("N0", CultureInfo.CurrentCulture) : "–";

    public bool HasActiveDelta => ActiveDelta != 0;

    public bool HasDeadLetterDelta => DeadLetterDelta != 0;

    public string ActiveDeltaText => Signed(ActiveDelta);

    public string DeadLetterDeltaText => Signed(DeadLetterDelta);

    private static string Signed(long n) => n > 0 ? $"+{n:N0}" : n < 0 ? $"−{-n:N0}" : string.Empty;

    /// <summary>Records a new sample and works out the change and whether it's a spike.</summary>
    internal void Record(EntityRuntimeCounts counts, int historyLength, long spikeMinimum, double spikeRatio, int holdRefreshes)
    {
        var previous = Counts;
        Counts = counts;
        Error = null;
        _history.Add(new CountSample(counts.FetchedAt, counts.Active, counts.DeadLetter, counts.Scheduled));
        if (_history.Count > historyLength)
        {
            _history.RemoveRange(0, _history.Count - historyLength);
        }

        ActiveDelta = previous is null ? 0 : counts.Active - previous.Active;
        DeadLetterDelta = previous is null ? 0 : counts.DeadLetter - previous.DeadLetter;

        string? spike = null;
        var deadLetter = false;
        if (previous is not null && DeadLetterDelta > 0)
        {
            spike = $"{DeadLetterDelta:N0} new dead {(DeadLetterDelta == 1 ? "letter" : "letters")}";
            deadLetter = true;
        }
        else if (previous is not null && ActiveDelta >= Math.Max(spikeMinimum, (long)Math.Ceiling(previous.Active * spikeRatio)))
        {
            spike = $"Active up {ActiveDelta:N0} since the last refresh";
        }

        if (spike is not null)
        {
            _deadLetterSpike = deadLetter;
            _spikeAge = 0;
            Spike = spike;
            OnPropertyChanged(nameof(IsDeadLetterSpike));
            OnPropertyChanged(nameof(IsActiveSpike));
        }
        else if (Spike is not null && ++_spikeAge >= holdRefreshes)
        {
            Spike = null;
        }

        var max = Math.Max(1, _history.Max(h => Math.Max(h.Active, h.DeadLetter)));
        ActiveSpark = Sparkline(_history.Select(h => h.Active), max, historyLength);
        DeadLetterSpark = Sparkline(_history.Select(h => h.DeadLetter), max, historyLength);
    }

    internal void Fail(string error) => Error = error;

    public const double SparkWidth = 60;

    public const double SparkHeight = 18;

    /// <summary>Path data for a line through the values, scaled to <see cref="SparkWidth"/> × <see cref="SparkHeight"/>.</summary>
    internal static string Sparkline(IEnumerable<long> values, long max, int slots)
    {
        var list = values.ToList();
        if (list.Count < 2)
        {
            return string.Empty;
        }

        var step = SparkWidth / Math.Max(1, slots - 1);
        var x0 = SparkWidth - (step * (list.Count - 1));
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            var x = x0 + (step * i);
            var y = SparkHeight - 1 - ((SparkHeight - 2) * list[i] / max);
            sb.Append(i == 0 ? "M" : " L").Append(x.ToString("0.#", CultureInfo.InvariantCulture)).Append(',').Append(y.ToString("0.#", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}

public sealed record RefreshChoice(int Seconds, string Label);

public enum DashboardSort
{
    DeadLetter,
    Active,
    Change,
    Scheduled,
    Name,
}

public sealed record SortChoice(DashboardSort Sort, string Label);

/// <summary>
/// Live counts for every queue, subscription and topic: active, dead-letter, scheduled and transfer dead-letter, refreshed
/// on a timer, with the change since the last refresh, a short history and spikes highlighted. A dead-letter count
/// that rises at all is a spike; so is an active count that jumps by <see cref="SpikeMinimum"/> or more and by
/// <see cref="SpikeRatio"/> of what it was.
/// </summary>
public sealed partial class DashboardViewModel : ViewModelBase, IDisposable
{
    public const int HistoryLength = 30;

    public const long SpikeMinimum = 10;

    public const double SpikeRatio = 0.5;

    /// <summary>A spike stays highlighted for this many refreshes after it happens.</summary>
    public const int SpikeHoldRefreshes = 3;

    private readonly Func<IReadOnlyCollection<EntityPath>, CancellationToken, Task<IReadOnlyList<RuntimeCountsResult>>> _fetch;
    private readonly Action<EntityPath>? _navigate;
    private readonly Action<EntityPath>? _openScheduled;
    private readonly Func<bool> _isActive;
    private readonly ConnectionProfile? _profile;
    private readonly TimeProvider _time;
    private readonly List<DashboardRowViewModel> _all;
    private CancellationTokenSource? _loop;
    private bool _refreshing;
    private int _throttles;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    public DashboardViewModel(
        IEnumerable<EntityRowViewModel> entities,
        Func<IReadOnlyCollection<EntityPath>, CancellationToken, Task<IReadOnlyList<RuntimeCountsResult>>> fetch,
        Action<EntityPath>? navigate = null,
        ConnectionProfile? profile = null,
        Func<bool>? isActive = null,
        TimeProvider? time = null,
        Action<EntityPath>? openScheduled = null,
        Func<EntityPath, bool>? isShown = null)
    {
        ArgumentNullException.ThrowIfNull(entities);
        var shown = isShown ?? (_ => true);
        _fetch = fetch;
        _navigate = navigate;
        _openScheduled = openScheduled;
        _profile = profile;
        _isActive = isActive ?? (() => true);
        _time = time ?? TimeProvider.System;
        // Topics are listed for their scheduled count, which the emulator never reports.
        var listed = entities.Where(r => (r.HasCounts || (r.IsTopic && profile is not EmulatorProfile)) && !r.IsRemoved).ToList();
        _all = [.. listed.Where(r => shown(r.Path)).Select(r => new DashboardRowViewModel(r.Path, r.KindLetter))];
        HiddenCount = listed.Count - _all.Count;
        // The emulator counts by peeking, which is slow, so it refreshes less often by default.
        SelectedInterval = Intervals.First(i => i.Seconds == (profile is EmulatorProfile ? 15 : 10));
        SelectedSort = Sorts[0];
        ApplyView();
    }

    public static IReadOnlyList<RefreshChoice> Intervals { get; } =
    [
        new(5, "Every 5 s"),
        new(10, "Every 10 s"),
        new(15, "Every 15 s"),
        new(30, "Every 30 s"),
        new(60, "Every minute"),
    ];

    public static IReadOnlyList<SortChoice> Sorts { get; } =
    [
        new(DashboardSort.DeadLetter, "Most dead letters"),
        new(DashboardSort.Active, "Most active"),
        new(DashboardSort.Change, "Biggest change"),
        new(DashboardSort.Scheduled, "Most scheduled"),
        new(DashboardSort.Name, "Name"),
    ];

    /// <summary>Queues, subscriptions and topics left out by the sidebar filter.</summary>
    public int HiddenCount { get; }

    public bool HasHidden => HiddenCount > 0;

    public string HiddenText => HiddenCount == 1
        ? "1 entity is left out by the sidebar filter."
        : $"{HiddenCount:N0} entities are left out by the sidebar filter.";

    public string Title => _profile is null ? "Live counts" : $"Live counts · {_profile.Name}";

    public string? EmulatorNote => _profile is EmulatorProfile
        ? "The emulator doesn't report counts, so they're found by peeking (up to 5,000 per entity). Forwarding entities always show 0, and topics aren't listed because their scheduled messages can't be counted."
        : null;

    /// <summary>The rows shown: filtered and sorted.</summary>
    public ObservableCollection<DashboardRowViewModel> Rows { get; } = [];

    public IReadOnlyList<DashboardRowViewModel> AllRows => _all;

    [ObservableProperty]
    public partial RefreshChoice SelectedInterval { get; set; }

    [ObservableProperty]
    public partial SortChoice SelectedSort { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>Hide entities with nothing in them.</summary>
    [ObservableProperty]
    public partial bool HideEmpty { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PauseLabel), nameof(StateText))]
    public partial bool IsPaused { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial bool IsRefreshing { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    public partial DateTimeOffset? LastRefreshed { get; set; }

    public string PauseLabel => IsPaused ? "Resume" : "Pause";

    public string StateText => IsRefreshing
        ? "Refreshing…"
        : IsPaused
            ? "Paused"
            : LastRefreshed is { } at ? $"Updated {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}" : "Not refreshed yet";

    public long TotalActive => _all.Sum(r => r.Counts?.Active ?? 0);

    public long TotalDeadLetter => _all.Sum(r => r.Counts?.DeadLetter ?? 0);

    public long TotalScheduled => _all.Where(r => r.CanHaveScheduled).Sum(r => r.Counts?.Scheduled ?? 0);

    public int EntitiesWithDeadLetters => _all.Count(r => r.HasDeadLetters);

    public bool HasDeadLetterTotal => EntitiesWithDeadLetters > 0;

    public int SpikeCount => _all.Count(r => r.IsSpike);

    public string TotalActiveText => TotalActive.ToString("N0", CultureInfo.CurrentCulture);

    public string TotalDeadLetterText => TotalDeadLetter.ToString("N0", CultureInfo.CurrentCulture);

    public string TotalScheduledText => TotalScheduled.ToString("N0", CultureInfo.CurrentCulture);

    public string DeadLetterEntitiesText => EntitiesWithDeadLetters == 1 ? "1 entity" : $"{EntitiesWithDeadLetters:N0} entities";

    public string SpikeText => SpikeCount == 0 ? "No spikes" : SpikeCount == 1 ? "1 spike" : $"{SpikeCount} spikes";

    public bool HasSpikes => SpikeCount > 0;

    public int ErrorCount => _all.Count(r => r.HasError);

    public string? ErrorText => ErrorCount == 0 ? null : $"Couldn't read counts for {ErrorCount} {(ErrorCount == 1 ? "entity" : "entities")}.";

    public bool IsEmptyNamespace => _all.Count == 0;

    public string CountText => Rows.Count == _all.Count ? $"{_all.Count:N0} entities" : $"{Rows.Count:N0} of {_all.Count:N0} entities";

    partial void OnSelectedIntervalChanged(RefreshChoice value)
    {
        if (_loop is not null)
        {
            Start();
        }
    }

    partial void OnSelectedSortChanged(SortChoice value) => ApplyView();

    partial void OnFilterTextChanged(string value) => ApplyView();

    partial void OnHideEmptyChanged(bool value) => ApplyView();

    /// <summary>Starts (or restarts) the refresh timer, refreshing straight away.</summary>
    public void Start()
    {
        Stop();
        _loop = new CancellationTokenSource();
        _ = LoopAsync(TimeSpan.FromSeconds(SelectedInterval.Seconds), _loop.Token);
    }

    public void Stop()
    {
        _loop?.Cancel();
        _loop?.Dispose();
        _loop = null;
    }

    public void Dispose() => Stop();

    /// <summary>Raised on the caller's context after each refresh, so the sidebar can show the same counts.</summary>
    public event EventHandler? Refreshed;

    [RelayCommand]
    private void TogglePause() => IsPaused = !IsPaused;

    [RelayCommand]
    private void Open(DashboardRowViewModel? row)
    {
        if (row is not null)
        {
            _navigate?.Invoke(row.Path);
        }
    }

    /// <summary>Opens a queue or topic on its Scheduled tab.</summary>
    [RelayCommand]
    private void OpenScheduled(DashboardRowViewModel? row)
    {
        if (row is { CanHaveScheduled: true })
        {
            (_openScheduled ?? _navigate)?.Invoke(row.Path);
        }
    }

    private async Task LoopAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            await RefreshAsync(cancellationToken).ConfigureAwait(true);
            using var timer = new PeriodicTimer(interval, _time);
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(true))
            {
                if (!IsPaused && _isActive() && _time.GetUtcNow() >= _pausedUntil)
                {
                    await RefreshAsync(cancellationToken).ConfigureAwait(true);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Fetches every entity's counts now (in bulk where the namespace allows) and updates the rows together.</summary>
    [RelayCommand]
    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        if (_refreshing)
        {
            return;
        }

        _refreshing = true;
        IsRefreshing = true;
        try
        {
            IReadOnlyList<(DashboardRowViewModel Row, EntityRuntimeCounts? Counts, string? Error)> results;
            var throttled = false;
            try
            {
                var fetched = await _fetch([.. _all.Select(r => r.Path)], cancellationToken).ConfigureAwait(true);
                throttled = fetched.Any(r => r.Error is not null && ServiceErrors.Classify(r.Error) == ServiceErrorKind.Throttled);
                results = [.. _all.Zip(fetched, (row, r) => (row, r.Counts, r.Error is null ? null : ErrorMessages.Describe(r.Error, _profile)))];
            }
#pragma warning disable CA1031 // A failed refresh shows on every row and is retried on the next one.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var error = ErrorMessages.Describe(ex, _profile);
                throttled = ServiceErrors.Classify(ex) == ServiceErrorKind.Throttled;
                results = [.. _all.Select(row => (row, (EntityRuntimeCounts?)null, (string?)error))];
            }
#pragma warning restore CA1031

            foreach (var (row, counts, error) in results)
            {
                if (counts is not null)
                {
                    row.Record(counts, HistoryLength, SpikeMinimum, SpikeRatio, SpikeHoldRefreshes);
                }
                else if (error is not null)
                {
                    row.Fail(error);
                }
            }

            // Refreshing at the usual pace would keep a busy namespace busy: skip ahead 30 s, then 1 min, up to 5.
            _pausedUntil = throttled ? _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, _throttles))) : DateTimeOffset.MinValue;
            _throttles = throttled ? _throttles + 1 : 0;

            LastRefreshed = _time.GetUtcNow();
            ApplyView();
            Refreshed?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _refreshing = false;
            IsRefreshing = false;
        }
    }

    private void ApplyView()
    {
        var filter = FilterText.Trim();
        IEnumerable<DashboardRowViewModel> rows = _all;
        if (filter.Length > 0)
        {
            rows = rows.Where(r => r.Name.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        if (HideEmpty)
        {
            rows = rows.Where(r => !r.IsEmpty || r.IsSpike || r.HasError);
        }

        // Spikes first whatever the sort, so nothing alarming scrolls out of sight.
        var ordered = rows.OrderByDescending(r => r.IsSpike);
        ordered = SelectedSort.Sort switch
        {
            DashboardSort.Active => ordered.ThenByDescending(r => r.Counts?.Active ?? -1),
            DashboardSort.Change => ordered.ThenByDescending(r => Math.Abs(r.DeadLetterDelta) + Math.Abs(r.ActiveDelta)),
            DashboardSort.Scheduled => ordered.ThenByDescending(r => r.CanHaveScheduled ? r.Counts?.Scheduled ?? -1 : -1),
            DashboardSort.Name => ordered,
            _ => ordered.ThenByDescending(r => r.Counts?.DeadLetter ?? -1).ThenByDescending(r => r.Counts?.Active ?? -1),
        };
        var list = ordered.ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

        if (!list.SequenceEqual(Rows))
        {
            Rows.Clear();
            foreach (var r in list)
            {
                Rows.Add(r);
            }
        }

        OnPropertyChanged(nameof(TotalActive));
        OnPropertyChanged(nameof(TotalDeadLetter));
        OnPropertyChanged(nameof(TotalScheduled));
        OnPropertyChanged(nameof(TotalActiveText));
        OnPropertyChanged(nameof(TotalDeadLetterText));
        OnPropertyChanged(nameof(TotalScheduledText));
        OnPropertyChanged(nameof(EntitiesWithDeadLetters));
        OnPropertyChanged(nameof(DeadLetterEntitiesText));
        OnPropertyChanged(nameof(HasDeadLetterTotal));
        OnPropertyChanged(nameof(SpikeCount));
        OnPropertyChanged(nameof(SpikeText));
        OnPropertyChanged(nameof(HasSpikes));
        OnPropertyChanged(nameof(ErrorCount));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(CountText));
    }
}
