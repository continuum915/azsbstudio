using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using AZBStudio.Core.Comparison;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>Which differences to list. A null state lists them all.</summary>
public sealed partial class CompareChip(ComparisonState? state) : ObservableObject
{
    public ComparisonState? State { get; } = state;

    [ObservableProperty]
    public partial string Label { get; set; } = string.Empty;
}

/// <summary>A setting that differs somewhere, and whether it counts.</summary>
public sealed partial class ComparedSettingViewModel(string name, int count, bool isCompared, Action<ComparedSettingViewModel> changed) : ObservableObject
{
    public string Name { get; } = name;

    public string Label { get; } = $"{name} ({count:N0})";

    [ObservableProperty]
    public partial bool IsCompared { get; set; } = isCompared;

    partial void OnIsComparedChanged(bool value) => changed(this);
}

/// <summary>An entity that differs.</summary>
/// <param name="Open">Its path in the connected namespace, or null when it isn't there.</param>
public sealed record CompareRow(EntityComparison Entity, string StateText, IReadOnlyList<SettingDifference> Differences, string? Note, EntityPath? Open, string OpenTip)
{
    public EntityLink Link { get; } = new(Entity.Path, Entity.Path.Kind == EntityKind.Subscription ? $"{Entity.Path.Topic} / {Entity.Path.Name}" : Entity.Path.Name, string.Empty);

    public bool IsDifferent => Entity.State == ComparisonState.Different;

    public bool IsOnlyLeft => Entity.State == ComparisonState.OnlyLeft;

    public bool IsOnlyRight => Entity.State == ComparisonState.OnlyRight;

    public bool HasNote => Note is not null;

    public bool CanOpen => Open is not null;
}

/// <summary>
/// The Compare page: picks two profiles, reads both namespaces and lists what differs. It only ever reads.
/// </summary>
public sealed partial class CompareViewModel : ViewModelBase
{
    private readonly ObservableCollection<ProfileItemViewModel> _profiles;
    private readonly NamespaceReader _reader;
    private readonly Func<Guid?> _connectedId;
    private readonly Action<EntityPath> _navigate;
    private readonly IDialogService _dialogs;
    private NamespaceSnapshot? _left;
    private NamespaceSnapshot? _right;
    private NamespaceComparison? _result;
    private CancellationTokenSource? _stop;
    private Task _run = Task.CompletedTask;
    private bool _keepResult;

    /// <summary>The settings ticked or unticked by hand, kept while the same profiles are compared again.</summary>
    private readonly Dictionary<string, bool> _chosen = [];

    public CompareViewModel(
        ObservableCollection<ProfileItemViewModel> profiles, NamespaceReader reader, Func<Guid?> connectedId, Action<EntityPath> navigate, IDialogService dialogs)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        _profiles = profiles;
        _reader = reader;
        _connectedId = connectedId;
        _navigate = navigate;
        _dialogs = dialogs;
        SelectedChip = Chips[0];
        Choices = [.. profiles];
        profiles.CollectionChanged += (_, _) => ProfilesChanged();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsProfile))]
    public partial IReadOnlyList<ProfileItemViewModel> Choices { get; private set; }

    /// <summary>There's nothing to compare with yet.</summary>
    public bool NeedsProfile => Choices.Count < 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LeftName), nameof(HintText))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand))]
    public partial ProfileItemViewModel? Left { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RightName), nameof(HintText))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand))]
    public partial ProfileItemViewModel? Right { get; set; }

    public string LeftName => Left?.Name ?? string.Empty;

    public string RightName => Right?.Name ?? string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HintText))]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(SwapCommand), nameof(StopCommand))]
    public partial bool IsReading { get; private set; }

    /// <summary>How far reading has got, or that it was stopped.</summary>
    [ObservableProperty]
    public partial string? Status { get; private set; }

    [ObservableProperty]
    public partial string? ErrorText { get; private set; }

    /// <summary>What the result leaves out or can't be sure of.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> Notes { get; private set; } = [];

    public bool HasResult => _result is not null;

    public string CompareLabel => HasResult ? "Compare again" : "Compare";

    public string? HintText => IsReading || HasResult || NeedsProfile ? null
        : Left is not null && Left == Right ? "Pick two different profiles."
        : "Nothing in either namespace is changed.";

    public IReadOnlyList<CompareChip> Chips { get; } =
        [new(null), new(ComparisonState.OnlyLeft), new(ComparisonState.OnlyRight), new(ComparisonState.Different)];

    [ObservableProperty]
    public partial CompareChip? SelectedChip { get; set; }

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>The settings that differ anywhere, most often first.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<ComparedSettingViewModel> Settings { get; private set; } = [];

    public bool HasSettings => Settings.Count > 0;

    public string SettingsLabel => Settings.Count(s => !s.IsCompared) is var n and > 0 ? $"Settings ({n} left out)" : "Settings";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRows), nameof(EmptyText))]
    [NotifyCanExecuteChangedFor(nameof(CopyCommand))]
    public partial IReadOnlyList<CompareRow> Rows { get; private set; } = [];

    public bool HasRows => Rows.Count > 0;

    /// <summary>Said in place of rows.</summary>
    public string? EmptyText { get; private set; }

    /// <summary>What was read, and how much of it is the same.</summary>
    public string? Summary { get; private set; }

    /// <summary>Called whenever the page is shown: the connected profile may have changed since.</summary>
    public void Open(ProfileItemViewModel? active)
    {
        if (Left is null && Right is null)
        {
            Left = active ?? (Choices.Count > 0 ? Choices[0] : null);
        }

        // With two profiles there's only one other to pick.
        if (Right is null && Choices.Count == 2)
        {
            Right = Choices.FirstOrDefault(p => p != Left);
        }

        Rebuild();
    }

    /// <summary>Stops reading and waits until it has.</summary>
    public async Task StopAsync()
    {
        _stop?.Cancel();
        await _run.ConfigureAwait(true);
    }

    partial void OnLeftChanged(ProfileItemViewModel? value) => SideChanged();

    partial void OnRightChanged(ProfileItemViewModel? value) => SideChanged();

    private void SideChanged()
    {
        if (!_keepResult)
        {
            _chosen.Clear();
            Clear();
        }
    }

    partial void OnSelectedChipChanged(CompareChip? value) => Rebuild();

    partial void OnFilterTextChanged(string value) => Rebuild();

    /// <summary>A result is only for the profiles as they were read.</summary>
    private void ProfilesChanged()
    {
        ProfileItemViewModel? Find(ProfileItemViewModel? old) => old is null ? null : _profiles.FirstOrDefault(p => p.Profile.Id == old.Profile.Id);
        var (left, right) = (Find(Left), Find(Right));
        var same = left?.Profile == Left?.Profile && right?.Profile == Right?.Profile;

        // Replacing the list makes a picker let go of its choice, so put both back afterwards.
        _keepResult = true;
        Choices = [.. _profiles];
        Left = left;
        Right = right;
        _keepResult = false;
        if (!same)
        {
            Clear();
        }
    }

    private bool CanCompare() => !IsReading && Left is not null && Right is not null && Left.Profile.Id != Right.Profile.Id;

    [RelayCommand(CanExecute = nameof(CanCompare))]
    private Task CompareAsync() => _run = ReadAsync(Left!.Profile, Right!.Profile);

    private bool CanStop() => IsReading;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private void Stop() => _stop?.Cancel();

    private bool CanSwap() => !IsReading && (Left is not null || Right is not null);

    /// <summary>Trades the sides, keeping the result.</summary>
    [RelayCommand(CanExecute = nameof(CanSwap))]
    private void Swap()
    {
        _keepResult = true;
        (Left, Right) = (Right, Left);
        _keepResult = false;
        (_left, _right) = (_right, _left);
        if (SelectedChip?.State is ComparisonState.OnlyLeft or ComparisonState.OnlyRight)
        {
            SelectedChip = Chips.First(c => c != SelectedChip && c.State is ComparisonState.OnlyLeft or ComparisonState.OnlyRight);
        }

        if (HasResult)
        {
            Show(_left!, _right!);
        }
    }

    private async Task ReadAsync(ConnectionProfile left, ConnectionProfile right)
    {
        Clear();
        using var stop = new CancellationTokenSource();
        _stop = stop;
        IsReading = true;
        int l = 0, r = 0;
        void ShowProgress() => Status = $"Reading… {left.Name}: {l:N0}, {right.Name}: {r:N0} queues, topics and subscriptions";
        ShowProgress();
        var leftProgress = new StatusProgress<int>(n =>
        {
            l = n;
            ShowProgress();
        });
        var rightProgress = new StatusProgress<int>(n =>
        {
            r = n;
            ShowProgress();
        });
        string? status = null;
        try
        {
            var sides = await Task.WhenAll(_reader.ReadAsync(left, leftProgress, stop.Token), _reader.ReadAsync(right, rightProgress, stop.Token)).ConfigureAwait(true);
            if (Left?.Profile != left || Right?.Profile != right)
            {
                return; // Another profile was picked meanwhile.
            }

            var failed = sides.Where(s => !s.HasData).Select(s => s.Problem).ToList();
            if (failed.Count > 0)
            {
                ErrorText = string.Join("\n", failed);
            }
            else
            {
                Show(sides[0], sides[1]);
            }
        }
        catch (OperationCanceledException)
        {
            status = "Stopped.";
        }
#pragma warning disable CA1031 // Nothing awaits a comparison, so show what went wrong.
        catch (Exception ex)
        {
            ErrorText = $"Couldn't compare them. {ErrorMessages.Describe(ex, null)}";
        }
#pragma warning restore CA1031
        finally
        {
            leftProgress.Finish();
            rightProgress.Finish();
            Status = status;
            _stop = null;
            IsReading = false;
        }
    }

    private void Clear()
    {
        _stop?.Cancel();
        _left = _right = null;
        _result = null;
        Settings = [];
        Notes = [];
        ErrorText = null;
        Status = null;
        Rebuild();
    }

    private void Show(NamespaceSnapshot left, NamespaceSnapshot right)
    {
        (_left, _right) = (left, right);
        _result = NamespaceComparison.Compare(left, right);
        var withEmulator = left.Profile is EmulatorProfile != right.Profile is EmulatorProfile;
        Settings =
        [
            .. _result.Entities.SelectMany(e => e.Differences.Select(d => d.Setting).Distinct())
                .GroupBy(name => name)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new ComparedSettingViewModel(
                    g.Key, g.Count(), _chosen.GetValueOrDefault(g.Key, !(withEmulator && ComparedSettings.EmulatorLimits.Contains(g.Key))), SettingChanged)),
        ];
        Notes = [.. DescribeLimits(left, right, _result)];
        Rebuild();
    }

    private void SettingChanged(ComparedSettingViewModel setting)
    {
        _chosen[setting.Name] = setting.IsCompared;
        Rebuild();
    }

    private static IEnumerable<string> DescribeLimits(NamespaceSnapshot left, NamespaceSnapshot right, NamespaceComparison result)
    {
        foreach (var side in new[] { left, right })
        {
            if (side.Problem is { } problem)
            {
                yield return side.IsSaved ? $"{problem} This uses the list saved {When(side.ReadAt)}." : problem;
            }
        }

        foreach (var (count, side) in new[] { (result.NotKnownOnLeft, left), (result.NotKnownOnRight, right) })
        {
            if (count > 0)
            {
                yield return $"{count:N0} from the other side {(count == 1 ? "isn't" : "aren't")} on the list for {side.Profile.Name}, which may not be complete, so {(count == 1 ? "it's" : "they're")} not reported as missing.";
            }
        }

        if (result.SettingsNotKnown is var unknown and > 0)
        {
            yield return $"{unknown:N0} {(unknown == 1 ? "is" : "are")} in both, but the settings can't be read on both sides, so only the {(unknown == 1 ? "name was" : "names were")} compared.";
        }
    }

    private static string When(DateTimeOffset at) => at.ToLocalTime().ToString("d MMM HH:mm", CultureInfo.CurrentCulture);

    /// <summary>Applies the settings that count, the text and the chip to the result.</summary>
    private void Rebuild()
    {
        var ignored = Settings.Where(s => !s.IsCompared).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
        var filter = FilterText.Trim();
        var same = 0;
        var rows = new List<CompareRow>();
        foreach (var entity in _result?.Entities ?? [])
        {
            var differences = ignored.Count == 0 ? entity.Differences : [.. entity.Differences.Where(d => !ignored.Contains(d.Setting))];
            if (entity.Left is not null && entity.Right is not null && differences.Count == 0)
            {
                same++;
            }
            else if (filter.Length == 0 || entity.Path.ToString().Contains(filter, StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(Row(entity, differences));
            }
        }

        int Count(ComparisonState state) => rows.Count(r => r.Entity.State == state);
        Chips[0].Label = $"All differences {rows.Count:N0}";
        Chips[1].Label = $"Only in {LeftName} {Count(ComparisonState.OnlyLeft):N0}";
        Chips[2].Label = $"Only in {RightName} {Count(ComparisonState.OnlyRight):N0}";
        Chips[3].Label = $"Different {Count(ComparisonState.Different):N0}";

        Summary = _result is null ? null
            : $"{Describe(_left!)} · {Describe(_right!)} · {same:N0} the same";
        EmptyText = _result is null ? null
            : filter.Length > 0 || (SelectedChip?.State is not null && rows.Count > 0) ? "Nothing matches the filter."
            : ignored.Count > 0 ? "No differences in what's compared. Some settings are left out: see Settings."
            : Notes.Count > 0 ? "No differences found in what could be read."
            : "No differences. Both have the same queues, topics, subscriptions, settings and rules.";
        Rows = SelectedChip?.State is { } only ? [.. rows.Where(r => r.Entity.State == only)] : rows;
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(Summary));
        OnPropertyChanged(nameof(HasResult));
        OnPropertyChanged(nameof(CompareLabel));
        OnPropertyChanged(nameof(HintText));
        OnPropertyChanged(nameof(HasSettings));
        OnPropertyChanged(nameof(SettingsLabel));
    }

    private static string Describe(NamespaceSnapshot side) =>
        $"{side.Profile.Name}: {side.Entities.Count:N0} entities, {(side.IsSaved ? "saved" : "read")} {When(side.ReadAt)}";

    private CompareRow Row(EntityComparison entity, IReadOnlyList<SettingDifference> differences)
    {
        var notes = new List<string>();
        if (entity.OtherKind is { } kind)
        {
            notes.Add($"In {(entity.State == ComparisonState.OnlyLeft ? RightName : LeftName)} this name is a {(kind == EntityKind.Topic ? "topic" : "queue")}.");
        }

        if (entity.Subscriptions > 0)
        {
            notes.Add($"Has {entity.Subscriptions:N0} {(entity.Subscriptions == 1 ? "subscription" : "subscriptions")}, not listed separately.");
        }

        var connected = _connectedId();
        var open = connected is null ? null
            : connected == Left?.Profile.Id ? entity.Left
            : connected == Right?.Profile.Id ? entity.Right
            : null;
        var tip = open is not null
            ? $"Open it in {(connected == Left?.Profile.Id ? LeftName : RightName)}"
            : $"To open it, switch to {(entity.State == ComparisonState.OnlyLeft ? LeftName : entity.State == ComparisonState.OnlyRight ? RightName : $"{LeftName} or {RightName}")} first";
        return new CompareRow(entity, StateText(entity.State), differences, notes.Count == 0 ? null : string.Join(" ", notes), open, tip);
    }

    private string StateText(ComparisonState state) => state switch
    {
        ComparisonState.OnlyLeft => $"Only in {LeftName}",
        ComparisonState.OnlyRight => $"Only in {RightName}",
        _ => "Different",
    };

    [RelayCommand]
    private void OpenEntity(CompareRow? row)
    {
        if (row?.Open is { } path)
        {
            _navigate(path);
        }
    }

    /// <summary>Copies the listed differences as text, for a ticket or a message.</summary>
    [RelayCommand(CanExecute = nameof(HasRows))]
    private Task CopyAsync()
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.CurrentCulture, $"{LeftName} compared with {RightName}");
        text.AppendLine(Summary);
        foreach (var note in Notes)
        {
            text.AppendLine(note);
        }

        text.AppendLine();
        foreach (var row in Rows)
        {
            text.Append(CultureInfo.CurrentCulture, $"{row.Entity.Path} ({row.Entity.Path.Kind.ToString().ToLowerInvariant()}): {row.StateText}");
            text.AppendLine(row.Note is null ? string.Empty : $". {row.Note}");
            foreach (var d in row.Differences)
            {
                text.AppendLine(CultureInfo.CurrentCulture, $"  {d.Label}: {OneLine(d.Left)} | {OneLine(d.Right)}");
            }
        }

        return _dialogs.CopyTextAsync(text.ToString());
    }

    private static string OneLine(string value) => value.ReplaceLineEndings(" ");
}
