using System.Collections.ObjectModel;
using System.Globalization;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>A scheduled message on the Scheduled tab: peeked from a queue, or remembered from AZBStudio's log for a topic.</summary>
public sealed partial class ScheduledRowViewModel : ObservableObject
{
    private readonly TimeZoneInfo _zone;
    private readonly DateTimeOffset _now;

    internal ScheduledRowViewModel(ServiceBusMessageView message, TimeZoneInfo zone, DateTimeOffset now)
    {
        Message = message;
        Row = new MessageRowViewModel(message);
        SequenceNumber = message.SequenceNumber;
        EnqueueAt = message.ScheduledEnqueueTime ?? message.EnqueuedTime;
        _zone = zone;
        _now = now;
    }

    internal ScheduledRowViewModel(ScheduledEntry entry, TimeZoneInfo zone, DateTimeOffset now)
    {
        Entry = entry;
        SequenceNumber = entry.SequenceNumber;
        EnqueueAt = entry.EnqueueAt;
        _zone = zone;
        _now = now;
    }

    /// <summary>The peeked message (queues only).</summary>
    public ServiceBusMessageView? Message { get; }

    /// <summary>What AZBStudio remembered when it scheduled this (topics only).</summary>
    public ScheduledEntry? Entry { get; }

    internal MessageRowViewModel? Row { get; }

    public long SequenceNumber { get; }

    public DateTimeOffset EnqueueAt { get; }

    public string SequenceText => SequenceNumber.ToString(CultureInfo.InvariantCulture);

    public string WhenText => ScheduleTime.Format(EnqueueAt, _zone);

    /// <summary>How long until it's enqueued, as of the last refresh.</summary>
    public string RelativeText => ScheduleTime.Relative(EnqueueAt, _now);

    public string Title => Row?.Title is { Length: > 0 } t ? t
        : Entry?.Subject is { Length: > 0 } s ? s
        : Entry?.MessageType is { } type ? (MessageUrn.TryParse(type, out var urn) ? urn.ShortName : type)
        : string.Empty;

    public bool IsMassTransit => Row?.IsMassTransit ?? Entry?.MessageType is not null;

    public string MessageId => Message?.MessageId ?? Entry?.MessageId ?? string.Empty;

    public string BodyPreview => Row?.BodyPreview ?? Entry?.BodyPreview ?? string.Empty;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

/// <summary>
/// The Scheduled tab of a queue or topic: messages waiting for their scheduled time, with cancel and reschedule.
/// A queue's are found by peeking (up to <see cref="MessagesViewModel.MaxScan"/>). Service Bus can't list a
/// topic's, so a topic shows the ones scheduled from AZBStudio (kept in <see cref="IScheduledLog"/>) and can
/// cancel any other by its sequence number.
/// </summary>
public sealed partial class ScheduledMessagesViewModel : ViewModelBase
{
    private const int ScanPage = 250;

    private readonly IMessageService? _messages;
    private readonly ConnectionProfile? _profile;
    private readonly IDialogService? _dialogs;
    private readonly IScheduledLog? _log;
    private readonly Func<Task>? _changed;
    private readonly Func<EntityRuntimeCounts?>? _counts;
    private readonly Action<ServiceBusMessageView>? _editAndSend;
    private readonly Func<EntityPath, bool>? _duplicateDetection;
    private readonly TimeProvider _time;

    /// <summary>Call when the entity's counts change, so the topic note shows the new total.</summary>
    public void CountsChanged() => OnPropertyChanged(nameof(TopicNote));

    public ScheduledMessagesViewModel(
        EntityPath path,
        IMessageService? messages,
        ConnectionProfile? profile,
        IDialogService? dialogs,
        IScheduledLog? log = null,
        Func<Task>? changed = null,
        Func<EntityRuntimeCounts?>? counts = null,
        Action<ServiceBusMessageView>? editAndSend = null,
        Func<EntityPath, bool>? duplicateDetection = null,
        TimeProvider? time = null)
    {
        if (path.Kind is not (EntityKind.Queue or EntityKind.Topic))
        {
            throw new ArgumentException("Only queues and topics hold scheduled messages.", nameof(path));
        }

        Path = path;
        _messages = messages;
        _profile = profile;
        _dialogs = dialogs;
        _log = log;
        _changed = changed;
        _counts = counts;
        _editAndSend = editAndSend;
        _duplicateDetection = duplicateDetection;
        _time = time ?? TimeProvider.System;
    }

    public EntityPath Path { get; }

    public bool IsTopic => Path.Kind == EntityKind.Topic;

    public bool IsQueue => Path.Kind == EntityKind.Queue;

    public ObservableCollection<ScheduledRowViewModel> Rows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedProperties), nameof(SelectedBody), nameof(HasSelectedMessage))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand), nameof(RescheduleCommand), nameof(EditAndSendCommand))]
    public partial ScheduledRowViewModel? SelectedRow { get; set; }

    public bool HasSelection => SelectedRow is not null;

    public bool HasSelectedMessage => SelectedRow?.Message is not null;

    public IReadOnlyList<PropertyRow> SelectedProperties => SelectedRow switch
    {
        { Message: { } m } => MessagesViewModel.Describe(m),
        { Entry: { } e } => DescribeEntry(e),
        _ => [],
    };

    public string SelectedBody => SelectedRow?.Message is { } m
        ? (SelectedRow.Row?.Envelope is { } envelope ? envelope.Payload : MessagesViewModel.PrettyBody(m.Body))
        : SelectedRow?.Entry?.BodyPreview ?? string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoaded { get; set; }

    public bool IsEmpty => IsLoaded && Rows.Count == 0;

    public bool HasRows => Rows.Count > 0;

    public string EmptyText => IsTopic
        ? "Nothing scheduled from AZBStudio on this computer is still waiting."
        : "No scheduled messages.";

    /// <summary>Why a topic's list may be incomplete, with the namespace's own count when it's known.</summary>
    public string? TopicNote
    {
        get
        {
            if (!IsTopic)
            {
                return null;
            }

            var counted = _counts?.Invoke() is { Scheduled: var n } && _profile is not EmulatorProfile
                ? $" Service Bus counts {n:N0} scheduled on this topic in all."
                : string.Empty;
            return "Service Bus can't list the messages scheduled on a topic, so this shows the ones scheduled from AZBStudio on this computer."
                + counted + " To cancel one scheduled elsewhere, use its sequence number.";
        }
    }

    /// <summary>Set when a queue has more scheduled messages than were read.</summary>
    [ObservableProperty]
    public partial bool Truncated { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(CancelCommand), nameof(CancelAllCommand), nameof(CancelBySequenceCommand), nameof(RescheduleCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    public bool HasStatus => Status is not null;

    public bool IsReadOnly => _profile?.IsReadOnly == true;

    public bool CanModify => _messages is not null && !IsReadOnly;

    public string? ModifyDisabledReason => IsReadOnly
        ? "Read-only profile: cancelling and rescheduling are turned off"
        : _messages is null ? "Connect to change scheduled messages" : null;

    public bool CanEditAndSendAny => _editAndSend is not null;

    public int CheckedCount => Rows.Count(r => r.IsChecked);

    public bool NothingChecked => CheckedCount == 0;

    public string CancelLabel => CheckedCount > 0 ? $"Cancel {CheckedCount}…" : "Cancel…";

    public string CountText => Rows.Count == 0
        ? string.Empty
        : $"{Rows.Count:N0} scheduled" + (Truncated ? $" (the first {MessagesViewModel.MaxScan:N0} messages read)" : string.Empty);

    private string ProfileName => _profile?.Name ?? "this profile";

    private bool CanRead() => !IsBusy && (IsTopic ? _log is not null || _messages is not null : _messages is not null);

    private bool CanChange() => CanModify && !IsBusy;

    private bool CanCancel() => CanChange() && (CheckedCount > 0 || SelectedRow is not null);

    private bool CanCancelAll() => CanChange() && Rows.Count > 0;

    private bool CanReschedule() => CanChange() && SelectedRow?.Message is not null;

    private bool CanEditAndSend() => _editAndSend is not null && SelectedRow?.Message is not null;

    /// <summary>Lists what's scheduled: peeks a queue through, or reads a topic's log.</summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private Task RefreshAsync(CancellationToken cancellationToken) => RunAsync(async () =>
    {
        await LoadAsync(cancellationToken).ConfigureAwait(true);
        Status = null;
    }, busyText: IsQueue ? "Looking for scheduled messages…" : null);

    /// <summary>Cancels the checked rows, or the selected one when nothing is checked.</summary>
    [RelayCommand(CanExecute = nameof(CanCancel))]
    private async Task CancelAsync(CancellationToken cancellationToken)
    {
        var rows = CheckedCount > 0 ? Rows.Where(r => r.IsChecked).ToList() : SelectedRow is { } one ? [one] : [];
        if (rows.Count == 0)
        {
            return;
        }

        var what = rows.Count == 1 ? $"scheduled message {rows[0].SequenceText}" : $"{rows.Count} scheduled messages";
        if (!await ConfirmAsync(
                $"Cancel {what}?",
                $"Removes {what} from {Path} on {ProfileName}, so {(rows.Count == 1 ? "it's" : "they're")} never enqueued. This can't be undone.",
                "Cancel " + (rows.Count == 1 ? "message" : "messages")).ConfigureAwait(true))
        {
            return;
        }

        await CancelSequencesAsync([.. rows.Select(r => r.SequenceNumber)], cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Cancels everything listed. Azure profiles must type the entity name.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelAll))]
    private async Task CancelAllAsync(CancellationToken cancellationToken)
    {
        var rows = Rows.ToList();
        var note = IsTopic
            ? " Only the ones listed here are cancelled; Service Bus can't list others on a topic."
            : Truncated ? $" Only the first {MessagesViewModel.MaxScan:N0} messages were read; run it again for the rest." : string.Empty;
        if (!await ConfirmAsync(
                $"Cancel all {rows.Count:N0} scheduled messages?",
                $"Removes {rows.Count:N0} scheduled {(rows.Count == 1 ? "message" : "messages")} from {Path} on {ProfileName}, so they're never enqueued. This can't be undone.{note}",
                "Cancel all",
                _profile is AzureProfile ? Path.Name : null).ConfigureAwait(true))
        {
            return;
        }

        await CancelSequencesAsync([.. rows.Select(r => r.SequenceNumber)], cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Cancels by sequence number, for messages scheduled elsewhere (by an app, or another computer).</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task CancelBySequenceAsync(CancellationToken cancellationToken)
    {
        if (_dialogs is null)
        {
            return;
        }

        var text = await _dialogs.PromptAsync(
            "Cancel by sequence number",
            $"Sequence numbers of messages scheduled on {Path} ({ProfileName}), separated by commas. Ranges like 40-45 work too. Sending apps get them back when they schedule.",
            "Next",
            string.Empty).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!TryParseSequences(text, out var sequences, out var error))
        {
            Status = error;
            StatusIsError = true;
            return;
        }

        var what = sequences.Count == 1 ? $"scheduled message {sequences[0]}" : $"{sequences.Count} scheduled messages";
        if (!await ConfirmAsync(
                $"Cancel {what}?",
                $"Removes {what} from {Path} on {ProfileName}, so {(sequences.Count == 1 ? "it's" : "they're")} never enqueued. This can't be undone.",
                "Cancel " + (sequences.Count == 1 ? "message" : "messages")).ConfigureAwait(true))
        {
            return;
        }

        await CancelSequencesAsync(sequences, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Moves the selected queue message to another time: schedules a copy for the new time, then cancels the original.
    /// The copy has a new sequence number (and a new message ID when duplicate detection is on).
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanReschedule))]
    private async Task RescheduleAsync(CancellationToken cancellationToken)
    {
        if (_dialogs is null || SelectedRow?.Message is not { } message)
        {
            return;
        }

        var zone = _time.LocalTimeZone;
        var text = await _dialogs.PromptAsync(
            "Reschedule message",
            $"When should message {SelectedRow.SequenceText} be enqueued on {Path}? {ScheduleTime.Help}",
            "Reschedule",
            ScheduleTime.ToInput(SelectedRow.EnqueueAt, zone)).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!ScheduleTime.TryParse(text, _time.GetUtcNow(), zone, out var at, out var error))
        {
            Status = error;
            StatusIsError = true;
            return;
        }

        await RunAsync(async () =>
        {
            var fresh = _duplicateDetection?.Invoke(Path) == true;
            var copy = MessageEdit.ToOutgoing(message, fresh ? MessageEdit.FreshId : null) with { ScheduledEnqueueTime = at };
            // The copy goes first: if cancelling then fails, there are two rather than none.
            var sequences = await _messages!.ScheduleAsync(Path, [copy], at, cancellationToken).ConfigureAwait(true);
            await _messages.CancelScheduledAsync(Path, [message.SequenceNumber], cancellationToken).ConfigureAwait(true);
            Status = $"Moved message {SelectedRow!.SequenceText} to {ScheduleTime.Format(at, zone)} ({ScheduleTime.Relative(at, _time.GetUtcNow())}). It's now sequence {sequences[0].ToString(CultureInfo.InvariantCulture)}.";
            await NotifyChangedAsync().ConfigureAwait(true);
            await LoadAsync(cancellationToken).ConfigureAwait(true);
        }, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Opens "Routing &amp; send" with this message loaded and "Send later" set to its time.</summary>
    [RelayCommand(CanExecute = nameof(CanEditAndSend))]
    private void EditAndSend()
    {
        if (SelectedRow?.Message is { } message)
        {
            _editAndSend?.Invoke(message);
        }
    }

    [RelayCommand]
    private void CheckAll()
    {
        var all = Rows.Count > 0 && Rows.All(r => r.IsChecked);
        foreach (var r in Rows)
        {
            r.IsChecked = !all;
        }
    }

    private async Task CancelSequencesAsync(List<long> sequences, CancellationToken cancellationToken)
    {
        await RunAsync(async () =>
        {
            var reported = await _messages!.CancelScheduledAsync(Path, sequences, cancellationToken).ConfigureAwait(true);
            if (_log is not null && _profile is not null)
            {
                await _log.RemoveAsync(_profile.Id, Path.ToString(), sequences, cancellationToken).ConfigureAwait(true);
            }

            await NotifyChangedAsync().ConfigureAwait(true);
            await LoadAsync(cancellationToken).ConfigureAwait(true);

            // On a queue, anything still listed wasn't cancelled. (The emulator never says when a sequence number
            // isn't found, so the re-read is what counts there.)
            var cancelled = reported;
            if (IsQueue)
            {
                var stillListed = Rows.Select(r => r.SequenceNumber).ToHashSet();
                cancelled = Math.Min(reported, sequences.Count(s => !stillListed.Contains(s)));
            }

            Status = cancelled == sequences.Count
                ? $"Cancelled {cancelled:N0} scheduled {(cancelled == 1 ? "message" : "messages")}."
                : $"Cancelled {cancelled:N0} of {sequences.Count:N0}. The rest had already been enqueued or cancelled.";
            StatusIsError = cancelled != sequences.Count;
        }, keepStatus: true).ConfigureAwait(true);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var zone = _time.LocalTimeZone;
        var now = _time.GetUtcNow();
        var rows = new List<ScheduledRowViewModel>();
        var truncated = false;
        if (IsQueue)
        {
            var (messages, more) = await ScanAsync(now, cancellationToken).ConfigureAwait(true);
            rows.AddRange(messages.Select(m => new ScheduledRowViewModel(m, zone, now)));
            truncated = more;
        }
        else if (_log is not null && _profile is not null)
        {
            var entries = await _log.LoadAsync(_profile.Id, Path.ToString(), now, cancellationToken).ConfigureAwait(true);
            rows.AddRange(entries.Select(e => new ScheduledRowViewModel(e, zone, now)));
        }

        var selected = SelectedRow?.SequenceNumber;
        foreach (var r in Rows)
        {
            r.PropertyChanged -= OnRowChanged;
        }

        Rows.Clear();
        foreach (var r in rows.OrderBy(r => r.EnqueueAt).ThenBy(r => r.SequenceNumber))
        {
            r.PropertyChanged += OnRowChanged;
            Rows.Add(r);
        }

        Truncated = truncated;
        SelectedRow = Rows.FirstOrDefault(r => r.SequenceNumber == selected) ?? Rows.FirstOrDefault();
        IsLoaded = true;
        OnRowsChanged();
    }

    /// <summary>Peeks the queue from the start, keeping the messages still waiting for their time.</summary>
    private async Task<(List<ServiceBusMessageView> Messages, bool Truncated)> ScanAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var scheduled = new List<ServiceBusMessageView>();
        long? from = null;
        var read = 0;
        while (read < MessagesViewModel.MaxScan)
        {
            var page = await _messages!.PeekAsync(Path, SubQueue.None, from, Math.Min(ScanPage, MessagesViewModel.MaxScan - read), cancellationToken).ConfigureAwait(true);
            if (page.Count == 0)
            {
                return (scheduled, false);
            }

            read += page.Count;
            scheduled.AddRange(page.Where(m => m.IsScheduledAt(now)));
            from = page.Max(m => m.SequenceNumber) + 1;
        }

        var next = await _messages!.PeekAsync(Path, SubQueue.None, from, 1, cancellationToken).ConfigureAwait(true);
        return (scheduled, next.Count > 0);
    }

    private Task<bool> ConfirmAsync(string title, string message, string label, string? typed = null) =>
        _dialogs?.ConfirmAsync(title, message, label, typed) ?? Task.FromResult(true);

    private async Task RunAsync(Func<Task> action, bool keepStatus = false, string? busyText = null)
    {
        IsBusy = true;
        if (!keepStatus)
        {
            StatusIsError = false;
        }

        if (busyText is not null)
        {
            Status = busyText;
        }

        try
        {
            await action().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            Status = "Stopped.";
        }
#pragma warning disable CA1031 // Show any service failure inline.
        catch (Exception ex)
        {
            Status = ErrorMessages.Describe(ex, _profile);
            StatusIsError = true;
        }
#pragma warning restore CA1031
        finally
        {
            IsBusy = false;
            IsLoaded = true;
            OnRowsChanged();
        }
    }

    private async Task NotifyChangedAsync()
    {
        if (_changed is not null)
        {
            await _changed().ConfigureAwait(true);
        }
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ScheduledRowViewModel.IsChecked))
        {
            OnCheckedChanged();
        }
    }

    private void OnRowsChanged()
    {
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(TopicNote));
        CancelAllCommand.NotifyCanExecuteChanged();
        OnCheckedChanged();
    }

    private void OnCheckedChanged()
    {
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(NothingChecked));
        OnPropertyChanged(nameof(CancelLabel));
        CancelCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Reads "12, 15, 40-45". Ranges are capped so a typo can't ask for millions.</summary>
    internal static bool TryParseSequences(string text, out List<long> sequences, out string? error)
    {
        const int MaxCount = 5000;
        sequences = [];
        error = null;
        foreach (var part in text.Split([',', ';', ' ', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = part.IndexOf('-', 1);
            if (dash > 0
                && long.TryParse(part[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out var first)
                && long.TryParse(part[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var last)
                && last >= first)
            {
                if (last - first + 1 + sequences.Count > MaxCount)
                {
                    error = $"That's more than {MaxCount:N0} sequence numbers.";
                    return false;
                }

                for (var s = first; s <= last; s++)
                {
                    sequences.Add(s);
                }
            }
            else if (long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var one))
            {
                sequences.Add(one);
            }
            else
            {
                error = $"“{part}” isn't a sequence number.";
                return false;
            }
        }

        sequences = [.. sequences.Distinct()];
        if (sequences.Count == 0)
        {
            error = "Enter at least one sequence number.";
            return false;
        }

        if (sequences.Count > MaxCount)
        {
            error = $"That's more than {MaxCount:N0} sequence numbers.";
            return false;
        }

        return true;
    }

    private List<PropertyRow> DescribeEntry(ScheduledEntry e)
    {
        var rows = new List<PropertyRow>
        {
            new("Sequence number", e.SequenceNumber.ToString(CultureInfo.InvariantCulture)),
            new("Scheduled for", ScheduleTime.Format(e.EnqueueAt, _time.LocalTimeZone)),
            new("Scheduled on", ScheduleTime.Format(e.ScheduledOn, _time.LocalTimeZone)),
        };
        if (!string.IsNullOrEmpty(e.MessageId))
        {
            rows.Add(new("Message ID", e.MessageId));
        }

        if (!string.IsNullOrEmpty(e.Subject))
        {
            rows.Add(new("Subject", e.Subject));
        }

        if (e.MessageType is { } type)
        {
            rows.Add(new("Message type", MessageUrn.TryParse(type, out var urn) ? urn.FullName : type));
        }

        return rows;
    }
}
