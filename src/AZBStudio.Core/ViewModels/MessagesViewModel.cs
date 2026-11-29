using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>A row in the message list.</summary>
public sealed partial class MessageRowViewModel(ServiceBusMessageView message) : ObservableObject
{
    public ServiceBusMessageView Message { get; } = message;

    public long SequenceNumber => Message.SequenceNumber;

    public string SequenceText => Message.SequenceNumber.ToString(CultureInfo.InvariantCulture);

    public string EnqueuedText => Message.EnqueuedTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

    public string Subject => Message.Subject ?? string.Empty;

    public string MessageId => Message.MessageId ?? string.Empty;

    public string DeliveryText => Message.DeliveryCount.ToString(CultureInfo.InvariantCulture);

    public string? DeadLetterReason => Message.DeadLetterReason;

    public bool HasDeadLetterReason => !string.IsNullOrEmpty(Message.DeadLetterReason);

    public string BodyPreview
    {
        get
        {
            var text = MessagesViewModel.BodyText(Message.Body);
            text = text.ReplaceLineEndings(" ");
            return text.Length > 120 ? text[..120] + "…" : text;
        }
    }

    /// <summary>Peek-locked by this app (received, not yet settled).</summary>
    public bool IsLocked => Message.LockToken is not null;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }
}

public sealed record PropertyRow(string Name, string Value);

/// <summary>
/// The Messages and Dead-letter tabs: peek pages of messages, inspect one, receive with a lock and
/// settle, resubmit dead letters, and purge. Every destructive step names the entity and profile.
/// </summary>
public sealed partial class MessagesViewModel : ViewModelBase
{
    public const int PageSize = 50;

    private readonly IMessageService? _messages;
    private readonly ConnectionProfile? _profile;
    private readonly IDialogService? _dialogs;
    private readonly Func<Task>? _changed;

    public MessagesViewModel(
        EntityPath path,
        SubQueue subQueue,
        IMessageService? messages,
        ConnectionProfile? profile,
        IDialogService? dialogs,
        Func<Task>? changed = null,
        string? forwardsTo = null)
    {
        Path = path;
        ForwardsTo = forwardsTo;
        SubQueue = subQueue;
        _messages = messages;
        _profile = profile;
        _dialogs = dialogs;
        _changed = changed;
    }

    public EntityPath Path { get; }

    public SubQueue SubQueue { get; }

    public bool IsDeadLetter => SubQueue == SubQueue.DeadLetter;

    /// <summary>Set when Service Bus forwards everything arriving here, so nothing can be read.</summary>
    public string? ForwardsTo { get; }

    public bool IsForwarded => ForwardsTo is not null;

    public bool IsNotForwarded => ForwardsTo is null;

    public string ForwardedText => IsDeadLetter
        ? $"Dead letters from here are forwarded to {ForwardsTo} as soon as they arrive, so this dead-letter queue is always empty. Look in {ForwardsTo} instead."
        : $"Messages here are forwarded to {ForwardsTo} as soon as they arrive, so there's nothing to read. Look in {ForwardsTo} instead.";

    public bool IsActiveQueue => SubQueue == SubQueue.None;

    public string Where => IsDeadLetter ? $"the dead-letter queue of {Path}" : Path.ToString();

    public ObservableCollection<MessageRowViewModel> Messages { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedBody), nameof(SelectedProperties))]
    public partial MessageRowViewModel? SelectedMessage { get; set; }

    public bool HasSelection => SelectedMessage is not null;

    public string SelectedBody => SelectedMessage is null ? string.Empty : PrettyBody(SelectedMessage.Message.Body);

    public IReadOnlyList<PropertyRow> SelectedProperties => SelectedMessage is null ? [] : Describe(SelectedMessage.Message);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoaded { get; set; }

    public bool IsEmpty => IsLoaded && Messages.Count == 0;

    public bool HasRows => Messages.Count > 0;

    public string EmptyText => IsDeadLetter ? "No dead-lettered messages." : "No active messages.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PeekCommand), nameof(LoadMoreCommand), nameof(ReceiveCommand), nameof(PurgeCommand), nameof(ResubmitCommand))]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool HasMore { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    public bool HasStatus => Status is not null;

    public bool IsReadOnly => _profile?.IsReadOnly == true;

    public bool CanModify => _messages is not null && !IsReadOnly;

    public string? ModifyDisabledReason => IsReadOnly
        ? "Read-only profile: receive, resubmit and purge are turned off"
        : _messages is null ? "Connect to change messages" : null;

    public int CheckedCount => Messages.Count(m => m.IsChecked);

    public string ResubmitLabel => CheckedCount > 0 ? $"Resubmit {CheckedCount}" : "Resubmit";

    private bool CanRead() => _messages is not null && !IsBusy && !IsForwarded;

    private bool CanChange() => CanModify && !IsBusy && !IsForwarded;

    private bool CanResubmit() => CanChange() && IsDeadLetter && CheckedCount > 0;

    /// <summary>Loads the first page (peek, no locks). Safe on read-only profiles.</summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task PeekAsync(CancellationToken cancellationToken)
    {
        await RunAsync(async () =>
        {
            var page = await _messages!.PeekAsync(Path, SubQueue, fromSequenceNumber: null, PageSize, cancellationToken).ConfigureAwait(true);
            Replace(page);
            Status = null;
        }, busyText: "Loading messages…").ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        if (Messages.Count == 0)
        {
            await PeekAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        await RunAsync(async () =>
        {
            var from = Messages.Max(m => m.SequenceNumber) + 1;
            var page = await _messages!.PeekAsync(Path, SubQueue, from, PageSize, cancellationToken).ConfigureAwait(true);
            foreach (var m in page)
            {
                Add(new MessageRowViewModel(m));
            }

            HasMore = page.Count == PageSize;
        }).ConfigureAwait(true);
    }

    /// <summary>Receives up to a page with a lock, so messages can be completed, abandoned or dead-lettered.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        await RunAsync(async () =>
        {
            var received = await _messages!.ReceiveAsync(Path, SubQueue, ReceiveMode.PeekLock, 10, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(true);
            Replace(received);
            HasMore = false;
            Status = received.Count == 0
                ? "Nothing to receive."
                : $"Locked {received.Count} {Plural(received.Count, "message")}. Complete, abandon or dead-letter each before the lock expires.";
        }, busyText: "Receiving…").ConfigureAwait(true);
    }

    [RelayCommand]
    private Task CompleteAsync(MessageRowViewModel? row) => SettleAsync(row, SettleAction.Complete);

    [RelayCommand]
    private Task AbandonAsync(MessageRowViewModel? row) => SettleAsync(row, SettleAction.Abandon);

    [RelayCommand]
    private Task DeadLetterAsync(MessageRowViewModel? row) => SettleAsync(row, SettleAction.DeadLetter);

    private async Task SettleAsync(MessageRowViewModel? row, SettleAction action)
    {
        if (row is not { IsLocked: true } || !CanModify)
        {
            return;
        }

        if (action == SettleAction.Complete && !await ConfirmAsync(
                "Complete message?",
                $"Completing deletes message {row.SequenceText} from {Where} on {ProfileName}. This can't be undone.",
                "Complete").ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            await _messages!.SettleAsync(row.Message, action).ConfigureAwait(true);
            Remove(row);
            Status = action switch
            {
                SettleAction.Complete => $"Completed message {row.SequenceText}.",
                SettleAction.Abandon => $"Abandoned message {row.SequenceText}; it's available again.",
                SettleAction.DeadLetter => $"Moved message {row.SequenceText} to the dead-letter queue.",
                _ => $"Deferred message {row.SequenceText}.",
            };
            await NotifyChangedAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    /// <summary>Sends checked dead letters back to their entity and removes them from the dead-letter queue.</summary>
    [RelayCommand(CanExecute = nameof(CanResubmit))]
    private async Task ResubmitAsync(CancellationToken cancellationToken)
    {
        var rows = Messages.Where(m => m.IsChecked).ToList();
        if (rows.Count == 0)
        {
            return;
        }

        var target = Path.Kind == EntityKind.Subscription
            ? $"topic {Path.Topic} (every subscription whose rules match gets a copy)"
            : Path.ToString();
        if (!await ConfirmAsync(
                $"Resubmit {rows.Count} {Plural(rows.Count, "message")}?",
                $"Sends {rows.Count} {Plural(rows.Count, "message")} from {Where} back to {target} on {ProfileName}, then removes {(rows.Count == 1 ? "it" : "them")} from the dead-letter queue.",
                "Resubmit").ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            var done = await _messages!.ResubmitAsync(Path, [.. rows.Select(r => r.SequenceNumber)], cancellationToken).ConfigureAwait(true);
            Status = done == rows.Count
                ? $"Resubmitted {done} {Plural(done, "message")}."
                : $"Resubmitted {done} of {rows.Count}. The rest were no longer in the dead-letter queue.";
            StatusIsError = done != rows.Count;
            await NotifyChangedAsync().ConfigureAwait(true);
            var page = await _messages.PeekAsync(Path, SubQueue, null, PageSize, cancellationToken).ConfigureAwait(true);
            Replace(page);
        }, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Deletes every message here. Azure profiles must type the entity name to confirm.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var typed = _profile is AzureProfile ? Path.Name : null;
        if (!await ConfirmAsync(
                IsDeadLetter ? $"Purge dead letters of {Path.Name}?" : $"Purge {Path.Name}?",
                $"Deletes every message in {Where} on {ProfileName}. This can't be undone.",
                "Purge",
                typed).ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            var progress = new Progress<long>(n => Status = $"Purging… {n:N0} deleted");
            var total = await _messages!.PurgeAsync(Path, SubQueue, progress, cancellationToken).ConfigureAwait(true);
            Replace([]);
            Status = $"Purged {total:N0} {Plural(total, "message")} from {Where}.";
            await NotifyChangedAsync().ConfigureAwait(true);
        }, keepStatus: true).ConfigureAwait(true);
    }

    [RelayCommand]
    private void CheckAll()
    {
        var all = Messages.Count > 0 && Messages.All(m => m.IsChecked);
        foreach (var m in Messages)
        {
            m.IsChecked = !all;
        }
    }

    private string ProfileName => _profile?.Name ?? "this profile";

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
            Status = "Cancelled.";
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
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasRows));
        }
    }

    private async Task NotifyChangedAsync()
    {
        if (_changed is not null)
        {
            await _changed().ConfigureAwait(true);
        }
    }

    private void Replace(IReadOnlyList<ServiceBusMessageView> page)
    {
        foreach (var m in Messages)
        {
            m.PropertyChanged -= OnRowChanged;
        }

        Messages.Clear();
        foreach (var m in page)
        {
            Add(new MessageRowViewModel(m));
        }

        HasMore = page.Count == PageSize;
        SelectedMessage = Messages.FirstOrDefault();
        OnCheckedChanged();
    }

    private void Add(MessageRowViewModel row)
    {
        row.PropertyChanged += OnRowChanged;
        Messages.Add(row);
    }

    private void Remove(MessageRowViewModel row)
    {
        row.PropertyChanged -= OnRowChanged;
        var index = Messages.IndexOf(row);
        Messages.Remove(row);
        if (SelectedMessage == row || SelectedMessage is null)
        {
            SelectedMessage = Messages.Count == 0 ? null : Messages[Math.Min(index, Messages.Count - 1)];
        }

        OnCheckedChanged();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasRows));
    }

    private void OnRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MessageRowViewModel.IsChecked))
        {
            OnCheckedChanged();
        }
    }

    private void OnCheckedChanged()
    {
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(ResubmitLabel));
        ResubmitCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(long n, string word) => n == 1 ? word : word + "s";

    internal static string BodyText(ReadOnlyMemory<byte> body)
    {
        if (body.IsEmpty)
        {
            return string.Empty;
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(body.Span);
        }
        catch (DecoderFallbackException)
        {
            return $"({body.Length:N0} bytes of binary data)";
        }
    }

    /// <summary>The body as text, indented when it's JSON.</summary>
    internal static string PrettyBody(ReadOnlyMemory<byte> body)
    {
        var text = BodyText(body);
        var trimmed = text.TrimStart();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(text);
                return JsonSerializer.Serialize(doc.RootElement, Indented);
            }
            catch (JsonException)
            {
            }
        }

        return text;
    }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    internal static List<PropertyRow> Describe(ServiceBusMessageView m)
    {
        var rows = new List<PropertyRow>
        {
            new("Sequence number", m.SequenceNumber.ToString(CultureInfo.InvariantCulture)),
            new("Enqueued", m.EnqueuedTime.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.CurrentCulture)),
            new("Delivery count", m.DeliveryCount.ToString(CultureInfo.InvariantCulture)),
        };

        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                rows.Add(new PropertyRow(name, value));
            }
        }

        Add("Message ID", m.MessageId);
        Add("Subject", m.Subject);
        Add("Correlation ID", m.CorrelationId);
        Add("Session ID", m.SessionId);
        Add("Content type", m.ContentType);
        Add("Scheduled for", m.ScheduledEnqueueTime?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
        Add("Dead-letter reason", m.DeadLetterReason);
        Add("Dead-letter description", m.DeadLetterErrorDescription);
        foreach (var (key, value) in m.ApplicationProperties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (key is "DeadLetterReason" or "DeadLetterErrorDescription")
            {
                continue;
            }

            rows.Add(new PropertyRow(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null"));
        }

        return rows;
    }
}
