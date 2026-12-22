using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>A row in the message list.</summary>
public sealed partial class MessageRowViewModel(ServiceBusMessageView message) : ObservableObject
{
    private readonly Lazy<EnvelopeInfo?> _envelope = new(() => MassTransitEnvelope.TryRead(message.Body, message.ContentType));

    private SearchableMessage? _searchable;

    public ServiceBusMessageView Message { get; } = message;

    /// <summary>The MassTransit envelope, when the body is one.</summary>
    public EnvelopeInfo? Envelope => _envelope.Value;

    /// <summary>What the search filter matches against; decoded once.</summary>
    public SearchableMessage Searchable => _searchable ??= new SearchableMessage(Message, Envelope);

    public bool IsMassTransit => Envelope is not null;

    /// <summary>The Subject, or the MassTransit message type when there's no Subject.</summary>
    public string Title => !string.IsNullOrEmpty(Message.Subject) ? Message.Subject : Envelope?.TypeShortName ?? string.Empty;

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
            var text = Envelope is { } envelope ? CompactJson(envelope.Payload) : MessagesViewModel.BodyText(Message.Body);
            text = text.ReplaceLineEndings(" ");
            return text.Length > 120 ? text[..120] + "…" : text;
        }
    }

    /// <summary>Still waiting for its scheduled time: peek shows it, but receiving won't get it until then.</summary>
    public bool IsScheduled { get; } = message.IsScheduledAt(DateTimeOffset.UtcNow);

    public string ScheduledTag => IsScheduled && Message.ScheduledEnqueueTime is { } at
        ? "scheduled " + at.ToLocalTime().ToString(at.ToLocalTime().Date == DateTime.Today ? "HH:mm" : "yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
        : string.Empty;

    /// <summary>Set aside by a consumer: only receiving it by sequence number gets it.</summary>
    public bool IsDeferred => Message.State == MessageState.Deferred;

    public string? SessionId => Message.SessionId;

    public bool HasSession => !string.IsNullOrEmpty(Message.SessionId);

    /// <summary>Peek-locked by this app (received, not yet settled).</summary>
    public bool IsLocked => Message.LockToken is not null;

    [ObservableProperty]
    public partial bool IsChecked { get; set; }

    /// <summary>Why the last move or copy left this message behind (or in two places); null when it went fine.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTransferNote))]
    public partial string? TransferNote { get; set; }

    public bool HasTransferNote => !string.IsNullOrEmpty(TransferNote);

    private static string CompactJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException)
        {
            return json;
        }
    }
}

public sealed record PropertyRow(string Name, string Value);

/// <summary>
/// The Messages and Dead-letter tabs: peek pages of messages, search them, inspect one, receive with a lock and
/// settle, resubmit dead letters (as they are, edited, or all of them), delete selected dead letters, resend,
/// export to JSON, and purge. Every destructive step names the entity and profile.
/// </summary>
public sealed partial class MessagesViewModel : ViewModelBase
{
    /// <summary>How many messages a peek or "load more" reads by default.</summary>
    public const int PageSize = 50;

    /// <summary>The most one load can read, so a typo can't try to hold millions of messages in memory.</summary>
    public const int MaxLoad = 50_000;

    /// <summary>"Search all" and "Resubmit all" read at most this many messages.</summary>
    public const int MaxScan = 5000;

    private const int ScanPage = 250;

    private readonly IMessageService? _messages;
    private readonly ConnectionProfile? _profile;
    private readonly IDialogService? _dialogs;
    private readonly Func<Task>? _changed;
    private readonly MessageTypeCatalog? _catalog;
    private readonly Action<string, string>? _useAsTemplate;
    private readonly Action<ServiceBusMessageView>? _editAndSend;
    private readonly Func<EntityPath, bool>? _duplicateDetection;
    private readonly Func<EntityRuntimeCounts?>? _counts;
    private readonly Func<MoveContext>? _moveContext;
    private readonly TimeProvider _time;
    private readonly List<MessageRowViewModel> _all = [];
    private MessageFilter _filter = MessageFilter.Empty;
    private CancellationTokenSource? _operation;

    /// <summary>Where the next "load more" reads from; past the last row shown when a session is picked.</summary>
    private long _nextPeek;

    public MessagesViewModel(
        EntityPath path,
        SubQueue subQueue,
        IMessageService? messages,
        ConnectionProfile? profile,
        IDialogService? dialogs,
        Func<Task>? changed = null,
        string? forwardsTo = null,
        MessageTypeCatalog? massTransit = null,
        Action<string, string>? useAsTemplate = null,
        Action<ServiceBusMessageView>? editAndSend = null,
        Func<EntityPath, bool>? duplicateDetection = null,
        Func<EntityRuntimeCounts?>? counts = null,
        TimeProvider? time = null,
        bool requiresSession = false,
        Func<MoveContext>? moveContext = null)
    {
        _catalog = massTransit;
        _moveContext = moveContext;
        _useAsTemplate = useAsTemplate;
        _editAndSend = editAndSend;
        _duplicateDetection = duplicateDetection;
        _counts = counts;
        _time = time ?? TimeProvider.System;
        Path = path;
        ForwardsTo = forwardsTo;
        SubQueue = subQueue;
        _messages = messages;
        _profile = profile;
        _dialogs = dialogs;
        _changed = changed;
        SendTarget = path.Kind == EntityKind.Subscription ? EntityPath.TopicPath(path.Topic!) : path;

        // Dead-letter queues have no sessions, even when their entity does.
        if (requiresSession && subQueue == SubQueue.None)
        {
            Sessions = new SessionsViewModel(path, messages?.Sessions, profile, dialogs, _time,
                action => RunAsync(action, CancellationToken.None, keepStatus: false, stoppable: false),
                text => Status = text);
            Sessions.SelectionChanged += (_, _) =>
            {
                OnPropertyChanged(nameof(EmptyText));
                if (PeekCommand.CanExecute(null))
                {
                    _ = PeekCommand.ExecuteAsync(null);
                }
            };
            Sessions.LockEnded += (_, _) => UnlockRows();
        }
    }

    public EntityPath Path { get; }

    public SubQueue SubQueue { get; }

    /// <summary>The session bar; null unless this is the main queue of an entity that requires sessions.</summary>
    public SessionsViewModel? Sessions { get; }

    public bool HasSessions => Sessions is not null && IsNotForwarded;

    public string ReceiveLabel => HasSessions ? "Lock session and receive" : "Receive and lock";

    public string ReceiveTip => HasSessions
        ? "Lock the picked session (or, with none picked, the one you hold and then the next one with messages) and receive up to 10 of its messages, so you can complete, abandon or dead-letter them. Other consumers can't use the session meanwhile."
        : "Lock up to 10 messages so you can complete, abandon or dead-letter them";

    /// <summary>Where resubmit and resend go: the entity, or a subscription's topic.</summary>
    public EntityPath SendTarget { get; }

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

    /// <summary>The rows the filter lets through (all loaded rows when there's no filter).</summary>
    public ObservableCollection<MessageRowViewModel> Messages { get; } = [];

    /// <summary>How many messages are loaded, filtered or not.</summary>
    public int LoadedCount => _all.Count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedBody), nameof(SelectedProperties), nameof(IsSelectedMassTransit), nameof(SelectedMassTransit), nameof(BodyTitle), nameof(EnvelopeToggleText),
        nameof(CompleteDeferredLabel), nameof(DeadLetterDeferredLabel), nameof(ReturnDeferredLabel))]
    [NotifyCanExecuteChangedFor(nameof(UseAsTemplateCommand), nameof(EditAndSendCommand), nameof(EditAndResubmitCommand), nameof(ResendCommand), nameof(MoveOrCopyCommand),
        nameof(CompleteDeferredCommand), nameof(DeadLetterDeferredCommand), nameof(ReturnDeferredCommand))]
    public partial MessageRowViewModel? SelectedMessage { get; set; }

    public bool HasSelection => SelectedMessage is not null;

    public string SelectedBody => SelectedMessage switch
    {
        null => string.Empty,
        { Envelope: { } envelope } when !ShowEnvelope => envelope.Payload,
        var row => PrettyBody(row.Message.Body),
    };

    /// <summary>The selected message is a MassTransit envelope: the body shows its payload unless <see cref="ShowEnvelope"/>.</summary>
    public bool IsSelectedMassTransit => SelectedMessage?.IsMassTransit == true;

    /// <summary>The message type, addresses, IDs, host and headers of the selected MassTransit message.</summary>
    public IReadOnlyList<PropertyRow> SelectedMassTransit => SelectedMessage is { Envelope: { } e } row ? DescribeMassTransit(e, row.Message) : [];

    /// <summary>Show the whole envelope instead of only the payload.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedBody), nameof(BodyTitle), nameof(EnvelopeToggleText))]
    public partial bool ShowEnvelope { get; set; }

    public string BodyTitle => IsSelectedMassTransit && !ShowEnvelope ? "Message" : "Body";

    public string EnvelopeToggleText => ShowEnvelope ? "Show message only" : "Show envelope";

    public bool CanUseAsTemplate => _useAsTemplate is not null;

    /// <summary>"Edit and send" is wired (it isn't in tests that don't need it).</summary>
    public bool CanEditAndSendAny => _useAsTemplate is not null || _editAndSend is not null;

    [RelayCommand]
    private void ToggleEnvelope() => ShowEnvelope = !ShowEnvelope;

    private bool CanApplyTemplate() => _useAsTemplate is not null && SelectedMessage?.Envelope?.MessageType is not null;

    /// <summary>Opens "Routing &amp; send" in MassTransit mode with this message's type and payload.</summary>
    [RelayCommand(CanExecute = nameof(CanApplyTemplate))]
    private void UseAsTemplate()
    {
        if (SelectedMessage?.Envelope is { MessageType: { } type } envelope)
        {
            _useAsTemplate?.Invoke(type, envelope.Payload);
        }
    }

    private bool CanEditAndSend() => SelectedMessage is not null && (CanApplyTemplate() || _editAndSend is not null);

    /// <summary>
    /// Opens "Routing &amp; send" with the selected message loaded, to change it and send it again. A MassTransit
    /// message opens in MassTransit mode with its type and payload; anything else with its body and properties.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanEditAndSend))]
    private void EditAndSend()
    {
        if (CanApplyTemplate())
        {
            UseAsTemplate();
        }
        else if (SelectedMessage is { } row)
        {
            _editAndSend?.Invoke(row.Message);
        }
    }

    public IReadOnlyList<PropertyRow> SelectedProperties => SelectedMessage is null ? [] : Describe(SelectedMessage.Message);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    public partial bool IsLoaded { get; set; }

    public bool IsEmpty => IsLoaded && _all.Count == 0;

    public bool HasRows => _all.Count > 0;

    public string EmptyText => IsDeadLetter ? "No dead-lettered messages."
        : Sessions?.SelectedId is { } session ? $"No messages in session {session}."
        : "No active messages.";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PeekCommand), nameof(LoadMoreCommand), nameof(ReceiveCommand), nameof(PurgeCommand), nameof(ResubmitCommand),
        nameof(ResubmitAllCommand), nameof(EditAndResubmitCommand), nameof(DeleteCheckedCommand), nameof(ResendCommand), nameof(MoveOrCopyCommand), nameof(MoveAllCommand), nameof(SearchAllCommand),
        nameof(ExportCommand), nameof(FindDeferredCommand), nameof(CompleteDeferredCommand), nameof(DeadLetterDeferredCommand), nameof(ReturnDeferredCommand))]
    public partial bool IsBusy { get; set; }

    /// <summary>A long operation (search all, resubmit all, delete, purge) is running and can be stopped.</summary>
    [ObservableProperty]
    public partial bool CanStop { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadedText))]
    public partial bool HasMore { get; set; }

    /// <summary>
    /// How many messages Peek and each "load more" read (the "Load X" box), from 1 to <see cref="MaxLoad"/>.
    /// Scrolling to the end of the list loads the next batch of this size.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadMoreLabel))]
    public partial int BatchSize { get; set; } = PageSize;

    partial void OnBatchSizeChanged(int value)
    {
        var clamped = Math.Clamp(value, 1, MaxLoad);
        if (clamped != value)
        {
            BatchSize = clamped;
        }
    }

    public string LoadMoreLabel => _all.Count == 0 ? $"Load {BatchSize:N0}" : $"Load {BatchSize:N0} more";

    /// <summary>The next batch is loading (from scrolling to the end, or the Load more button).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LoadedText))]
    public partial bool IsLoadingMore { get; set; }

    /// <summary>When the list was last read from the namespace (a peek, a receive, a reload after a change).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PeekedAtText))]
    public partial DateTimeOffset? PeekedAt { get; set; }

    /// <summary>"Peeked 12:01:30", next to Peek, so a list left open shows how old it is.</summary>
    public string PeekedAtText => PeekedAt is { } at
        ? $"Peeked {at.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}"
        : string.Empty;

    /// <summary>"150 of 1,234 loaded", shown under the list.</summary>
    public string LoadedText
    {
        get
        {
            if (IsLoadingMore)
            {
                return $"{_all.Count:N0} loaded. Loading more…";
            }

            var counts = _counts?.Invoke();
            long? total = counts is null || Sessions?.SelectedId is not null ? null : IsDeadLetter ? counts.DeadLetter : counts.Active;
            var loaded = _all.Count;
            if (!HasMore)
            {
                return loaded == 0 ? string.Empty : $"All {loaded:N0} {Plural(loaded, "message")} loaded";
            }

            return total is { } t && t > loaded
                ? $"{loaded:N0} of about {t:N0} loaded. Scroll down for more."
                : $"{loaded:N0} loaded. Scroll down for more.";
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string? Status { get; set; }

    [ObservableProperty]
    public partial bool StatusIsError { get; set; }

    public bool HasStatus => Status is not null;

    public bool IsReadOnly => _profile?.IsReadOnly == true;

    public bool CanModify => _messages is not null && !IsReadOnly;

    public string? ModifyDisabledReason => IsReadOnly
        ? "Read-only profile: receive, resubmit, resend, delete and purge are turned off"
        : _messages is null ? "Connect to change messages" : null;

    // ---- Search ----

    /// <summary>The search box. See <see cref="MessageFilter"/> for the syntax.</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    /// <summary>MassTransit types among the loaded messages, for the type picker; the first entry means "any".</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTypeFilters))]
    public partial IReadOnlyList<string> TypeFilters { get; set; } = [AnyType];

    public const string AnyType = "Any message type";

    public bool HasTypeFilters => TypeFilters.Count > 1;

    [ObservableProperty]
    public partial string? SelectedTypeFilter { get; set; } = AnyType;

    public bool IsFiltered => !_filter.IsEmpty || (SelectedTypeFilter is not null && SelectedTypeFilter != AnyType);

    /// <summary>"12 of 50 loaded messages match", shown while a filter is on.</summary>
    public string? MatchText => IsFiltered
        ? $"{Messages.Count:N0} of {_all.Count:N0} loaded {Plural(_all.Count, "message")} {(Messages.Count == 1 ? "matches" : "match")}"
            + (HasMore ? ". Search all to look further." : ".")
        : null;

    public bool NoMatches => IsFiltered && Messages.Count == 0 && _all.Count > 0;

    public const string FilterHelp =
        "Words match anywhere. field:text contains, field=value equals, != > >= < <= compare (numbers and dates too), -term excludes. "
        + "Fields: subject, id, correlation, session, contenttype, reason, description, type, body, seq, deliveries, enqueued, state (active, deferred, scheduled). "
        + "Any other name is an application property; name: means it's present. Quote phrases: \"out of stock\".";

    partial void OnFilterTextChanged(string value)
    {
        _filter = MessageFilter.Parse(value);
        ApplyFilter();
    }

    partial void OnSelectedTypeFilterChanged(string? value) => ApplyFilter();

    [RelayCommand]
    private void ClearFilter()
    {
        FilterText = string.Empty;
        SelectedTypeFilter = AnyType;
    }

    // ---- Checked rows ----

    public int CheckedCount => _all.Count(m => m.IsChecked);

    public bool NothingChecked => CheckedCount == 0;

    private List<MessageRowViewModel> CheckedRows() => [.. _all.Where(m => m.IsChecked)];

    /// <summary>Checked rows, or the selected one when nothing is checked.</summary>
    private List<MessageRowViewModel> Chosen() => CheckedCount > 0 ? CheckedRows() : SelectedMessage is { } row ? [row] : [];

    public string ResubmitLabel => CheckedCount > 0 ? $"Resubmit {CheckedCount}" : "Resubmit";

    public string DeleteLabel => CheckedCount > 0 ? $"Delete {CheckedCount}…" : "Delete…";

    public string ResendLabel => CheckedCount > 0 ? $"Resend {CheckedCount}…" : "Resend…";

    public string MoveLabel => CheckedCount > 0 ? $"Move or copy {CheckedCount}…" : "Move or copy…";

    /// <summary>Move and copy need the namespace's entities to choose from.</summary>
    public bool CanMoveAnywhere => _moveContext is not null;

    public string ExportLabel => CheckedCount > 0 ? $"Export {CheckedCount}…" : IsFiltered ? $"Export {Messages.Count}…" : "Export…";

    public string EditResubmitLabel => CheckedCount > 1 ? $"Edit and resubmit {CheckedCount}…" : "Edit and resubmit…";

    private bool CanRead() => _messages is not null && !IsBusy && !IsForwarded;

    private bool CanChange() => CanModify && !IsBusy && !IsForwarded;

    private bool CanResubmit() => CanChange() && IsDeadLetter && CheckedCount > 0;

    private bool CanResubmitAll() => CanChange() && IsDeadLetter && _all.Count > 0;

    private bool CanEditResubmit() => CanChange() && IsDeadLetter && (CheckedCount > 0 || SelectedMessage is not null);

    private bool CanDeleteChecked() => CanChange() && IsDeadLetter && CheckedCount > 0;

    private bool CanResend() => CanChange() && (CheckedCount > 0 || SelectedMessage is not null);

    private bool CanMoveOrCopy() => CanResend() && _moveContext is not null;

    private bool CanExport() => !IsBusy && (Messages.Count > 0 || CheckedCount > 0);

    /// <summary>Loads the first page (peek, no locks). Safe on read-only profiles.</summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task PeekAsync(CancellationToken cancellationToken)
    {
        var size = BatchSize;
        await RunAsync(async token =>
        {
            var read = await PeekManyAsync(null, size, token).ConfigureAwait(true);
            Replace(read.Messages);
            HasMore = read.Full;
            _nextPeek = read.Next;
            if (Sessions is not null)
            {
                await Sessions.RefreshListAsync(read.Messages.Select(m => m.SessionId), token).ConfigureAwait(true);
            }

            Status = null;
        }, cancellationToken, busyText: "Loading messages…", stoppable: size > ScanPage || Sessions?.SelectedId is not null).ConfigureAwait(true);
    }

    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task LoadMoreAsync(CancellationToken cancellationToken)
    {
        if (_all.Count == 0)
        {
            await PeekAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        IsLoadingMore = true;
        try
        {
            await LoadNextBatchAsync(cancellationToken).ConfigureAwait(true);
        }
        finally
        {
            IsLoadingMore = false;
        }
    }

    private async Task LoadNextBatchAsync(CancellationToken cancellationToken)
    {
        var size = BatchSize;
        await RunAsync(async token =>
        {
            var from = Math.Max(_all.Max(m => m.SequenceNumber) + 1, _nextPeek);
            var read = await PeekManyAsync(from, size, token).ConfigureAwait(true);
            var known = _all.Select(m => m.SequenceNumber).ToHashSet();
            var added = new List<MessageRowViewModel>(read.Messages.Count);
            foreach (var m in read.Messages)
            {
                if (known.Add(m.SequenceNumber))
                {
                    var row = new MessageRowViewModel(m);
                    Add(row);
                    added.Add(row);
                }
            }

            HasMore = read.Full;
            _nextPeek = read.Next;
            Append(added);
        }, cancellationToken, keepStatus: true, stoppable: size > ScanPage || Sessions?.SelectedId is not null).ConfigureAwait(true);
    }

    /// <summary>Peeks everything (up to <see cref="MaxScan"/>) so the filter covers the whole queue.</summary>
    [RelayCommand(CanExecute = nameof(CanRead))]
    private async Task SearchAllAsync(CancellationToken cancellationToken)
    {
        await RunAsync(async token =>
        {
            var all = await ScanAsync(n => Status = $"Reading messages… {n:N0}", token).ConfigureAwait(true);
            Replace(all.Messages);
            HasMore = all.Truncated;
            Status = all.Truncated
                ? $"Read the first {MaxScan:N0} messages. {Messages.Count:N0} match."
                : IsFiltered
                    ? $"Read all {all.Messages.Count:N0} {Plural(all.Messages.Count, "message")}. {Messages.Count:N0} {(Messages.Count == 1 ? "matches" : "match")}."
                    : $"Read all {all.Messages.Count:N0} {Plural(all.Messages.Count, "message")}.";
        }, cancellationToken, busyText: "Reading messages…").ConfigureAwait(true);
    }

    /// <summary>Receives up to a page with a lock, so messages can be completed, abandoned or dead-lettered.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task ReceiveAsync(CancellationToken cancellationToken)
    {
        if (Sessions is not null)
        {
            await ReceiveSessionAsync(Sessions, cancellationToken).ConfigureAwait(true);
            return;
        }

        await RunAsync(async () =>
        {
            var received = await _messages!.ReceiveAsync(Path, SubQueue, ReceiveMode.PeekLock, 10, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(true);
            _catalog?.Record(Path, received);
            Replace(received);
            HasMore = false;
            Status = received.Count == 0
                ? "Nothing to receive."
                : $"Locked {received.Count} {Plural(received.Count, "message")}. Complete, abandon or dead-letter each before the lock expires.";
        }, busyText: "Receiving…").ConfigureAwait(true);
    }

    private Task ReceiveSessionAsync(SessionsViewModel sessions, CancellationToken cancellationToken) => RunAsync(async token =>
    {
        var picked = sessions.SelectedId;
        var received = await sessions.ReceiveAsync(10, TimeSpan.FromSeconds(3), token).ConfigureAwait(true);
        if (received is null or { Count: 0 })
        {
            Status = picked is not null
                ? $"Session {picked} has nothing to receive."
                : "No session has messages to receive, or other consumers hold the ones that do.";
            return; // The list may still hold peeked messages worth keeping.
        }

        _catalog?.Record(Path, received);
        Replace(received);
        HasMore = false;
        Status = $"Locked session {sessions.Held?.SessionId} and received {received.Count} {Plural(received.Count, "message")}. Complete, abandon or dead-letter each before the lock expires.";
    }, cancellationToken, busyText: "Locking a session…", stoppable: false);

    /// <summary>Shows received messages as ordinary ones once the session they were locked with is let go.</summary>
    private void UnlockRows()
    {
        if (!_all.Any(r => r.IsLocked))
        {
            return;
        }

        var readAt = PeekedAt;
        Replace([.. _all.Select(r => r.Message with { LockToken = null })]);
        HasMore = false;
        PeekedAt = readAt;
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
            await (Sessions switch
            {
                null => _messages!.SettleAsync(row.Message, action),
                { Held: { } held } => held.SettleAsync(row.Message, action),
                _ => throw SessionException.LockLost(row.Message.SessionId ?? string.Empty),
            }).ConfigureAwait(true);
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

    private string ResubmitTarget => Path.Kind == EntityKind.Subscription
        ? $"topic {Path.Topic} (every subscription whose rules match gets a copy)"
        : Path.ToString();

    /// <summary>True when the send target drops repeated MessageIds, so copies need new ones.</summary>
    public bool TargetHasDuplicateDetection => _duplicateDetection?.Invoke(SendTarget) == true;

    private string DuplicateNote => TargetHasDuplicateDetection
        ? $" {SendTarget.Name} has duplicate detection on, so each copy gets a new message ID."
        : string.Empty;

    private MessageEdit? DefaultEdit => TargetHasDuplicateDetection ? MessageEdit.FreshId : null;

    /// <summary>Sends checked dead letters back to their entity and removes them from the dead-letter queue.</summary>
    [RelayCommand(CanExecute = nameof(CanResubmit))]
    private async Task ResubmitAsync(CancellationToken cancellationToken)
    {
        var rows = CheckedRows();
        if (rows.Count == 0)
        {
            return;
        }

        if (!await ConfirmAsync(
                $"Resubmit {rows.Count} {Plural(rows.Count, "message")}?",
                $"Sends {rows.Count} {Plural(rows.Count, "message")} from {Where} back to {ResubmitTarget} on {ProfileName}, then removes {(rows.Count == 1 ? "it" : "them")} from the dead-letter queue.{DuplicateNote}",
                "Resubmit").ConfigureAwait(true))
        {
            return;
        }

        await ResubmitRowsAsync([.. rows.Select(r => r.SequenceNumber)], DefaultEdit, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Edits one dead letter (or several in bulk), then resubmits the edited copies.</summary>
    [RelayCommand(CanExecute = nameof(CanEditResubmit))]
    private async Task EditAndResubmitAsync(CancellationToken cancellationToken)
    {
        var rows = Chosen();
        if (rows.Count == 0 || _dialogs is null)
        {
            return;
        }

        var editor = rows.Count == 1
            ? new MessageEditorViewModel(rows[0].Message, ResubmitTarget, ProfileName, TargetHasDuplicateDetection)
            : new MessageEditorViewModel(rows.Count, ResubmitTarget, ProfileName, TargetHasDuplicateDetection);
        await _dialogs.EditMessageAsync(editor).ConfigureAwait(true);
        if (!editor.Saved)
        {
            return;
        }

        await ResubmitRowsAsync([.. rows.Select(r => r.SequenceNumber)], editor.Build(), cancellationToken).ConfigureAwait(true);
    }

    /// <summary>Resubmits every dead letter (up to <see cref="MaxScan"/>), not only the loaded page.</summary>
    [RelayCommand(CanExecute = nameof(CanResubmitAll))]
    private async Task ResubmitAllAsync(CancellationToken cancellationToken)
    {
        var about = _counts?.Invoke() is { DeadLetter: > 0 } c ? $"all {c.DeadLetter:N0} messages" : "every message";
        if (!await ConfirmAsync(
                $"Resubmit all dead letters of {Path.Name}?",
                $"Sends {about} in {Where} back to {ResubmitTarget} on {ProfileName}, then removes them from the dead-letter queue. At most {MaxScan:N0} are moved per run.{DuplicateNote}",
                "Resubmit all",
                _profile is AzureProfile ? Path.Name : null).ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async token =>
        {
            var all = await ScanAsync(n => Status = $"Finding dead letters… {n:N0}", token).ConfigureAwait(true);
            var sequences = all.Messages.Select(m => m.SequenceNumber).ToList();
            var finished = false;
            var progress = new Progress<int>(n =>
            {
                if (!finished)
                {
                    Status = $"Resubmitting… {n:N0} of {sequences.Count:N0}";
                }
            });
            var result = await _messages!.MoveAsync(Path, SubQueue.DeadLetter, sequences, SendTarget, TransferOptions.WithEdit(DefaultEdit), progress, token).ConfigureAwait(true);
            finished = true;
            Status = DescribeTransfer("Resubmitted", result, sequences.Count, "no longer in the dead-letter queue")
                + (all.Truncated && !result.Cancelled ? $" Only the first {MaxScan:N0} were moved; run it again for the rest." : string.Empty);
            StatusIsError = !result.Succeeded;
            await NotifyChangedAsync().ConfigureAwait(true);
            Replace(await _messages.PeekAsync(Path, SubQueue, null, BatchSize, token).ConfigureAwait(true));
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    private async Task ResubmitRowsAsync(IReadOnlyList<long> sequences, MessageEdit? edit, CancellationToken cancellationToken)
    {
        await RunAsync(async token =>
        {
            var finished = false;
            var progress = new Progress<int>(n =>
            {
                if (!finished)
                {
                    Status = $"Resubmitting… {n:N0} of {sequences.Count:N0}";
                }
            });
            var result = await _messages!.MoveAsync(Path, SubQueue.DeadLetter, sequences, SendTarget, TransferOptions.WithEdit(edit), progress, token).ConfigureAwait(true);
            finished = true;
            Status = DescribeTransfer("Resubmitted", result, sequences.Count, "no longer in the dead-letter queue");
            StatusIsError = !result.Succeeded;
            await NotifyChangedAsync().ConfigureAwait(true);
            var page = await _messages.PeekAsync(Path, SubQueue, null, BatchSize, token).ConfigureAwait(true);
            Replace(page);
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Deletes the checked dead letters. Azure profiles must type the entity name.</summary>
    [RelayCommand(CanExecute = nameof(CanDeleteChecked))]
    private async Task DeleteCheckedAsync(CancellationToken cancellationToken)
    {
        var rows = CheckedRows();
        if (!await ConfirmAsync(
                $"Delete {rows.Count} {Plural(rows.Count, "message")}?",
                $"Deletes {rows.Count} {Plural(rows.Count, "message")} from {Where} on {ProfileName}. This can't be undone.",
                "Delete",
                _profile is AzureProfile ? Path.Name : null).ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async token =>
        {
            var sequences = rows.Select(r => r.SequenceNumber).ToList();
            var finished = false;
            var progress = new Progress<int>(n =>
            {
                if (!finished)
                {
                    Status = $"Deleting… {n:N0}";
                }
            });
            var done = await _messages!.DeleteAsync(Path, SubQueue, sequences, progress, token).ConfigureAwait(true);
            finished = true;
            foreach (var row in rows)
            {
                Remove(row);
            }

            Status = done == rows.Count
                ? $"Deleted {done} {Plural(done, "message")}."
                : $"Deleted {done} of {rows.Count}. The rest were already gone.";
            await NotifyChangedAsync().ConfigureAwait(true);
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>
    /// Sends the checked messages (or the selected one) again as they are, without touching the originals.
    /// A subscription's messages go to its topic.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanResend))]
    private async Task ResendAsync(CancellationToken cancellationToken)
    {
        var rows = Chosen();
        if (rows.Count == 0)
        {
            return;
        }

        var target = Path.Kind == EntityKind.Subscription
            ? $"topic {SendTarget.Name} (every subscription whose rules match gets a copy)"
            : SendTarget.ToString();
        var what = rows.Count == 1 ? $"message {rows[0].SequenceText}" : $"{rows.Count} messages";
        if (!await ConfirmAsync(
                $"Resend {what}?",
                $"Sends a copy of {what} from {Where} to {target} on {ProfileName}. The original{(rows.Count == 1 ? " stays" : "s stay")} where {(rows.Count == 1 ? "it is" : "they are")}.{DuplicateNote}",
                "Resend").ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async () =>
        {
            var result = await _messages!.CopyAsync(SendTarget, [.. rows.Select(r => r.Message)], TransferOptions.WithEdit(DefaultEdit), null, cancellationToken).ConfigureAwait(true);
            Status = result.Succeeded
                ? $"Sent {what} to {SendTarget.Name} at {_time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}."
                : DescribeTransfer("Sent", result, rows.Count, "not found");
            StatusIsError = !result.Succeeded;
            await NotifyChangedAsync().ConfigureAwait(true);
        }).ConfigureAwait(true);
    }

    /// <summary>
    /// Moves or copies the checked messages (or the selected one) to any queue or topic, chosen in a dialog that is
    /// also the confirmation. Moves are copy first. Messages that didn't make it stay checked with a note saying why.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMoveOrCopy))]
    private async Task MoveOrCopyAsync(CancellationToken cancellationToken)
    {
        var rows = Chosen();
        if (rows.Count > 0)
        {
            await MoveOrCopyAsync([.. rows.Select(r => r.Message)], [.. _all.Select(r => r.Message)], truncated: false, cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>Offered where everything is usually meant to leave: dead letters, and MassTransit error and skipped queues.</summary>
    public bool ShowsMoveAll => _moveContext is not null
        && (IsDeadLetter || (Path.Kind == EntityKind.Queue && EntityViewFilter.RoleOf(Path.Name) != QueueRole.Endpoint));

    private bool CanMoveAll() => CanChange() && ShowsMoveAll;

    /// <summary>
    /// Moves (or copies) every message here, not only the loaded page: reads them all first (up to
    /// <see cref="MaxScan"/>), then opens the same dialog with all of them chosen.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanMoveAll))]
    private async Task MoveAllAsync(CancellationToken cancellationToken)
    {
        List<ServiceBusMessageView> all = [];
        var truncated = false;
        await RunAsync(async token =>
        {
            (all, truncated) = await ScanAsync(n => Status = $"Reading {Where}… {n:N0}", token).ConfigureAwait(true);
            Status = all.Count == 0 ? EmptyText : $"Read {all.Count:N0} {Plural(all.Count, "message")}.";
        }, cancellationToken).ConfigureAwait(true);
        if (all.Count > 0)
        {
            await MoveOrCopyAsync(all, all, truncated, cancellationToken).ConfigureAwait(true);
        }
    }

    private async Task MoveOrCopyAsync(IReadOnlyList<ServiceBusMessageView> chosen, IReadOnlyList<ServiceBusMessageView> loaded, bool truncated, CancellationToken cancellationToken)
    {
        if (_moveContext is null || _dialogs is null)
        {
            return;
        }

        var dialog = new MoveMessagesViewModel(Path, SubQueue, chosen, loaded, _moveContext(), ProfileName, _dialogs, _time);
        await _dialogs.MoveMessagesAsync(dialog).ConfigureAwait(true);
        if (!dialog.Saved || dialog.Target is not { } target)
        {
            return;
        }

        var messages = dialog.ToSend;
        if (dialog.IsMove && messages.Count > 100 && _profile is AzureProfile && !await ConfirmAsync(
                $"Move {messages.Count:N0} messages?",
                $"Moves {messages.Count:N0} messages from {Where} to {target.Name} on {ProfileName}.",
                "Move",
                Path.Name).ConfigureAwait(true))
        {
            return;
        }

        var verb = dialog.IsMove ? "Moved" : "Copied";
        await RunAsync(async token =>
        {
            var finished = false;
            var progress = new Progress<int>(n =>
            {
                if (!finished)
                {
                    Status = $"{(dialog.IsMove ? "Moving" : "Copying")}… {n:N0} of {messages.Count:N0}";
                }
            });
            var options = dialog.BuildOptions();
            var result = dialog.IsMove
                ? await _messages!.MoveAsync(Path, SubQueue, [.. messages.Select(m => m.SequenceNumber)], target.Path, options, progress, token).ConfigureAwait(true)
                : await _messages!.CopyAsync(target.Path, messages, options, progress, token).ConfigureAwait(true);
            finished = true;
            Status = DescribeTransfer($"{verb} to {target.Name}:", result, messages.Count, $"no longer in {(IsDeadLetter ? "the dead-letter queue" : Path.Name)}")
                + (truncated && !result.Cancelled ? $" Only the first {MaxScan:N0} were read; run it again for the rest." : string.Empty);
            StatusIsError = !result.Succeeded;
            await NotifyChangedAsync().ConfigureAwait(true);
            if (dialog.IsMove)
            {
                Replace(await _messages.PeekAsync(Path, SubQueue, null, BatchSize, token).ConfigureAwait(true));
            }

            MarkLeftBehind(result);
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Checks the rows a move or copy left behind (or in two places) and notes why on each.</summary>
    private void MarkLeftBehind(TransferResult result)
    {
        var notes = result.Failures.ToDictionary(f => f.SequenceNumber, f => f.Problem switch
        {
            TransferProblem.CopiedNotRemoved => $"Copied but not removed: {f.Reason}",
            TransferProblem.NotFound => "Not found when moving",
            _ => $"Not sent: {f.Reason}",
        });
        foreach (var row in _all)
        {
            row.TransferNote = notes.GetValueOrDefault(row.SequenceNumber);
            if (row.HasTransferNote && Messages.Contains(row))
            {
                row.IsChecked = true;
            }
        }
    }

    /// <summary>Saves the checked messages, or every message the filter shows, as a JSON file.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        if (_dialogs is null)
        {
            return;
        }

        var rows = CheckedCount > 0 ? CheckedRows() : [.. Messages];
        var now = _time.GetUtcNow();
        var file = await _dialogs.PickSaveFileAsync(
            $"Export {rows.Count} {Plural(rows.Count, "message")}",
            MessageExport.SuggestedFileName(Path, SubQueue, now),
            "JSON",
            "*.json").ConfigureAwait(true);
        if (file is null)
        {
            return;
        }

        await RunAsync(async () =>
        {
            var json = MessageExport.ToJson(Path, SubQueue, rows.Select(r => r.Message), IsFiltered && CheckedCount == 0 ? FilterDescription() : null, now);
            await File.WriteAllTextAsync(file, json, cancellationToken).ConfigureAwait(true);
            Status = $"Exported {rows.Count:N0} {Plural(rows.Count, "message")} to {System.IO.Path.GetFileName(file)}.";
        }, keepStatus: true).ConfigureAwait(true);
    }

    private string FilterDescription() =>
        string.Join(" ", new[] { FilterText.Trim(), SelectedTypeFilter is { } t && t != AnyType ? $"type={t}" : null }.Where(x => !string.IsNullOrEmpty(x)));

    /// <summary>Deletes every message here. Azure profiles must type the entity name to confirm.</summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private async Task PurgeAsync(CancellationToken cancellationToken)
    {
        var typed = _profile is AzureProfile ? Path.Name : null;
        var counts = _counts?.Invoke();
        var session = Sessions?.SelectedId;
        var known = session is not null ? null : IsDeadLetter ? counts?.DeadLetter : counts?.Active;
        var about = known is > 0 ? $"every message (about {known:N0})" : "every message";
        var where = session is not null ? $"session {session} of {Where}" : Where;
        var sessionNote = Sessions is null ? string.Empty
            : session is not null ? " Its session state is kept."
            : " Sessions another consumer holds are skipped, and session state is kept.";
        if (!await ConfirmAsync(
                IsDeadLetter ? $"Purge dead letters of {Path.Name}?" : session is not null ? $"Purge session {session}?" : $"Purge {Path.Name}?",
                $"Deletes {about} in {where} on {ProfileName}.{sessionNote} Deferred messages stay. This can't be undone. You can stop part-way; what's already deleted stays deleted.",
                "Purge",
                typed).ConfigureAwait(true))
        {
            return;
        }

        await RunAsync(async token =>
        {
            long deleted = 0;
            var finished = false;
            var progress = new Progress<long>(n =>
            {
                deleted = Math.Max(deleted, n);
                if (!finished)
                {
                    Status = $"Purging… {n:N0} deleted";
                }
            });
            try
            {
                if (Sessions is not null)
                {
                    await Sessions.ReleaseForPurgeAsync().ConfigureAwait(true);
                    var result = await Sessions.PurgeAsync(progress, token).ConfigureAwait(true);
                    finished = true;
                    var left = await PeekManyAsync(null, BatchSize, token).ConfigureAwait(true);
                    Replace(left.Messages);
                    HasMore = left.Full;
                    _nextPeek = left.Next;
                    Status = $"Purged {result.Deleted:N0} {Plural(result.Deleted, "message")} from {where}."
                        + (result.SessionsInUse == 0 ? string.Empty
                            : session is not null ? " Another consumer holds this session, so it was left alone."
                            : $" {result.SessionsInUse:N0} {Plural(result.SessionsInUse, "session")} held by other consumers {(result.SessionsInUse == 1 ? "was" : "were")} skipped.")
                        + DeferredLeftNote;
                    StatusIsError = result.SessionsInUse > 0;
                }
                else
                {
                    var total = await _messages!.PurgeAsync(Path, SubQueue, progress, token).ConfigureAwait(true);
                    finished = true;
                    var left = await PeekManyAsync(null, BatchSize, token).ConfigureAwait(true);
                    Replace(left.Messages);
                    HasMore = left.Full;
                    _nextPeek = left.Next;
                    Status = $"Purged {total:N0} {Plural(total, "message")} from {Where}.{DeferredLeftNote}";
                }
            }
            catch (OperationCanceledException)
            {
                finished = true;
                var left = await PeekManyAsync(null, BatchSize, CancellationToken.None).ConfigureAwait(true);
                Replace(left.Messages);
                HasMore = left.Full;
                _nextPeek = left.Next;
                Status = $"Purge stopped after {deleted:N0} {Plural(deleted, "message")}.";
            }

            await NotifyChangedAsync().ConfigureAwait(true);
        }, cancellationToken, keepStatus: true).ConfigureAwait(true);
    }

    /// <summary>Stops the running long operation.</summary>
    [RelayCommand]
    private void Stop() => _operation?.Cancel();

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

    /// <summary>
    /// One line on how a move or copy went: how many arrived, and why the rest didn't. <paramref name="notFoundText"/>
    /// finishes "N was/were …" for messages that were gone.
    /// </summary>
    internal static string DescribeTransfer(string verb, TransferResult result, int requested, string notFoundText)
    {
        var parts = new List<string>
        {
            result.Done == requested
                ? $"{verb} {result.Done:N0} {Plural(result.Done, "message")}."
                : $"{verb} {result.Done:N0} of {requested:N0}.",
        };
        var notFound = result.Count(TransferProblem.NotFound);
        if (notFound > 0)
        {
            parts.Add($"{notFound:N0} {(notFound == 1 ? "was" : "were")} {notFoundText}.");
        }

        var failed = result.Failures.Where(f => f.Problem == TransferProblem.SendFailed).ToList();
        if (failed.Count > 0)
        {
            parts.Add($"{failed.Count:N0} failed: {failed[0].Reason.TrimEnd('.')}.");
        }

        var both = result.Count(TransferProblem.CopiedNotRemoved);
        if (both > 0)
        {
            parts.Add($"{both:N0} {(both == 1 ? "was" : "were")} copied but couldn't be removed, so {(both == 1 ? "it's" : "they're")} in both places.");
        }

        if (result.StoppedReason is not null && failed.Count == 0)
        {
            parts.Add($"Stopped: {result.StoppedReason.TrimEnd('.')}.");
        }
        else if (result.StoppedReason is not null)
        {
            parts.Add("Nothing more was tried.");
        }

        if (result.Cancelled)
        {
            parts.Add("Stopped part-way.");
        }

        return string.Join(' ', parts);
    }

    private Task<bool> ConfirmAsync(string title, string message, string label, string? typed = null) =>
        _dialogs?.ConfirmAsync(title, message, label, typed) ?? Task.FromResult(true);

    /// <summary>
    /// Peeks up to <paramref name="count"/> messages from <paramref name="from"/>, in pages, since one peek can return
    /// fewer than asked. <c>Full</c> means the count was reached, so there may be more, from <c>Next</c>. With a session picked, reads on
    /// past other sessions' messages: peeking one session alone would mean locking it.
    /// </summary>
    private async Task<(List<ServiceBusMessageView> Messages, bool Full, long Next)> PeekManyAsync(long? from, int count, CancellationToken cancellationToken)
    {
        var session = Sessions?.SelectedId;
        var looked = 0;
        var all = new List<ServiceBusMessageView>(Math.Min(count, ScanPage));
        while (all.Count < count)
        {
            var page = await _messages!.PeekAsync(Path, SubQueue, from, session is null ? Math.Min(ScanPage, count - all.Count) : ScanPage, cancellationToken).ConfigureAwait(true);
            if (page.Count == 0)
            {
                break;
            }

            _catalog?.Record(Path, page);
            if (session is not null)
            {
                looked += page.Count;
                var wanted = page.Where(m => m.SessionId == session).Take(count - all.Count).ToList();
                all.AddRange(wanted);
                from = (all.Count >= count ? wanted[^1].SequenceNumber : page.Max(m => m.SequenceNumber)) + 1;
                Status = $"Loading messages… {all.Count:N0} in session {session}, {looked:N0} looked at";
                continue;
            }

            all.AddRange(page);
            from = page.Max(m => m.SequenceNumber) + 1;
            if (count > ScanPage)
            {
                Status = $"Loading messages… {all.Count:N0} of {count:N0}";
            }
        }

        if ((count > ScanPage || session is not null) && Status?.StartsWith("Loading messages…", StringComparison.Ordinal) == true)
        {
            Status = null;
        }

        return (all, all.Count >= count, from ?? 0);
    }

    /// <summary>Peeks from the start in pages until the end or <see cref="MaxScan"/>.</summary>
    private async Task<(List<ServiceBusMessageView> Messages, bool Truncated)> ScanAsync(Action<int> progress, CancellationToken cancellationToken)
    {
        var all = new List<ServiceBusMessageView>();
        var session = Sessions?.SelectedId;
        long? from = null;
        while (all.Count < MaxScan)
        {
            var page = await _messages!.PeekAsync(Path, SubQueue, from, session is null ? Math.Min(ScanPage, MaxScan - all.Count) : ScanPage, cancellationToken).ConfigureAwait(true);
            if (page.Count == 0)
            {
                return (all, false);
            }

            all.AddRange(session is null ? page : page.Where(m => m.SessionId == session).Take(MaxScan - all.Count));
            _catalog?.Record(Path, page);
            progress(all.Count);
            from = page.Max(m => m.SequenceNumber) + 1;
        }

        // Exactly MaxScan read: only truncated if there's more.
        var next = await _messages!.PeekAsync(Path, SubQueue, from, 1, cancellationToken).ConfigureAwait(true);
        return (all, next.Count > 0);
    }

    private Task RunAsync(Func<Task> action, bool keepStatus = false, string? busyText = null) =>
        RunAsync(_ => action(), CancellationToken.None, keepStatus, busyText, stoppable: false);

    /// <summary>Runs an operation with the busy flag on; long ones can be stopped with <see cref="StopCommand"/>.</summary>
    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken, bool keepStatus = false, string? busyText = null, bool stoppable = true)
    {
        IsBusy = true;
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (stoppable)
        {
            _operation = operation;
            CanStop = true;
        }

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
            await action(operation.Token).ConfigureAwait(true);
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
            if (stoppable)
            {
                _operation = null;
                CanStop = false;
            }

            IsBusy = false;
            IsLoaded = true;
            OnPropertyChanged(nameof(IsEmpty));
            OnPropertyChanged(nameof(HasRows));
            OnPropertyChanged(nameof(LoadedCount));
            OnPropertyChanged(nameof(LoadedText));
            OnPropertyChanged(nameof(LoadMoreLabel));
            ExportCommand.NotifyCanExecuteChanged();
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
        PeekedAt = DateTimeOffset.Now;
        _nextPeek = 0;
        foreach (var m in _all)
        {
            m.PropertyChanged -= OnRowChanged;
        }

        _all.Clear();
        foreach (var m in page)
        {
            Add(new MessageRowViewModel(m));
        }

        HasMore = page.Count == BatchSize;
        ApplyFilter();
        SelectedMessage = Messages.FirstOrDefault();
    }

    private void Add(MessageRowViewModel row)
    {
        row.PropertyChanged += OnRowChanged;
        _all.Add(row);
    }

    private void Remove(MessageRowViewModel row)
    {
        row.PropertyChanged -= OnRowChanged;
        _all.Remove(row);
        var index = Messages.IndexOf(row);
        Messages.Remove(row);
        if (SelectedMessage == row || SelectedMessage is null)
        {
            SelectedMessage = Messages.Count == 0 ? null : Messages[Math.Clamp(index, 0, Messages.Count - 1)];
        }

        OnCheckedChanged();
        OnFilterResultChanged();
    }

    private bool IsVisible(MessageRowViewModel row, string? type) =>
        _filter.Matches(row.Searchable) && (type is null || row.Envelope?.TypeShortName == type);

    private string? TypeFilter => SelectedTypeFilter is { } t && t != AnyType ? t : null;

    /// <summary>
    /// Adds newly loaded rows to the end of the visible list without rebuilding it, so the list keeps its scroll
    /// position and selection while more messages load.
    /// </summary>
    private void Append(IReadOnlyList<MessageRowViewModel> rows)
    {
        var type = TypeFilter;
        foreach (var row in rows)
        {
            if (IsVisible(row, type))
            {
                Messages.Add(row);
            }
        }

        UpdateTypeFilters();
        if (SelectedMessage is null)
        {
            SelectedMessage = Messages.FirstOrDefault();
        }

        OnCheckedChanged();
        OnFilterResultChanged();
    }

    /// <summary>Rebuilds the visible list from the loaded rows. Hidden rows are unchecked, so actions only touch what's shown.</summary>
    private void ApplyFilter()
    {
        var type = TypeFilter;
        var selected = SelectedMessage;
        Messages.Clear();
        foreach (var row in _all)
        {
            if (IsVisible(row, type))
            {
                Messages.Add(row);
            }
            else
            {
                row.IsChecked = false;
            }
        }

        UpdateTypeFilters();

        if (selected is not null && Messages.Contains(selected))
        {
            SelectedMessage = selected;
        }
        else if (selected is not null)
        {
            SelectedMessage = Messages.FirstOrDefault();
        }

        OnCheckedChanged();
        OnFilterResultChanged();
    }

    private void UpdateTypeFilters()
    {
        var types = _all.Select(r => r.Envelope?.TypeShortName).Where(n => n is not null).Select(n => n!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (!types.SequenceEqual(TypeFilters.Skip(1)))
        {
            var keep = SelectedTypeFilter;
            TypeFilters = [AnyType, .. types];
            SelectedTypeFilter = keep is not null && TypeFilters.Contains(keep) ? keep : AnyType;
        }
    }

    private void OnFilterResultChanged()
    {
        OnPropertyChanged(nameof(IsFiltered));
        OnPropertyChanged(nameof(MatchText));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasRows));
        OnPropertyChanged(nameof(LoadedCount));
        OnPropertyChanged(nameof(LoadedText));
        OnPropertyChanged(nameof(ExportLabel));
        OnDeferredChanged();
        ResubmitAllCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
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
        OnPropertyChanged(nameof(NothingChecked));
        OnPropertyChanged(nameof(ResubmitLabel));
        OnPropertyChanged(nameof(DeleteLabel));
        OnPropertyChanged(nameof(ResendLabel));
        OnPropertyChanged(nameof(MoveLabel));
        OnPropertyChanged(nameof(ExportLabel));
        OnPropertyChanged(nameof(EditResubmitLabel));
        OnDeferredChanged();
        ResubmitCommand.NotifyCanExecuteChanged();
        DeleteCheckedCommand.NotifyCanExecuteChanged();
        EditAndResubmitCommand.NotifyCanExecuteChanged();
        ResendCommand.NotifyCanExecuteChanged();
        MoveOrCopyCommand.NotifyCanExecuteChanged();
        ExportCommand.NotifyCanExecuteChanged();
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

    /// <summary>Rows for the MassTransit section: type, fault, IDs, addresses, host and envelope headers.</summary>
    internal static List<PropertyRow> DescribeMassTransit(EnvelopeInfo e, ServiceBusMessageView m)
    {
        var rows = new List<PropertyRow>();

        void Add(string name, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                rows.Add(new PropertyRow(name, value));
            }
        }

        string? App(string key) => m.ApplicationProperties.TryGetValue(key, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;

        if (e.MessageType is { } type)
        {
            Add("Message type", MessageUrn.TryParse(type, out var urn) ? urn.FullName : type);
            Add("URN", type);
        }

        if (e.MessageTypes.Count > 1)
        {
            Add("Also", string.Join(", ", e.MessageTypes.Skip(1).Select(t => MessageUrn.TryParse(t, out var u) ? u.ShortName : t)));
        }

        // MassTransit puts the fault on the transport message when it moves a message to an error queue.
        var exceptionType = App("MT-Fault-ExceptionType");
        var faultMessage = App("MT-Fault-Message");
        if (exceptionType is not null || faultMessage is not null)
        {
            Add("Fault", string.Join(": ", new[] { exceptionType, faultMessage }.Where(x => !string.IsNullOrEmpty(x))));
        }

        Add("Reason", App("MT-Reason"));
        Add("Faulted at", App("MT-Fault-Timestamp"));
        Add("Consumer", App("MT-Fault-ConsumerType"));
        Add("Retries", App("MT-Fault-RetryCount"));
        Add("Sent", FormatTime(e.SentTime));
        Add("Expires", FormatTime(e.ExpirationTime));
        Add("Message ID", e.MessageId);
        Add("Correlation ID", e.CorrelationId);
        Add("Conversation ID", e.ConversationId);
        Add("Initiator ID", e.InitiatorId);
        Add("Request ID", e.RequestId);
        Add("From", e.SourceAddress);
        Add("To", e.DestinationAddress);
        Add("Response address", e.ResponseAddress);
        Add("Fault address", e.FaultAddress);
        string? Host(string key) => e.Host.FirstOrDefault(h => string.Equals(h.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
        var host = string.Join(" · ", new[] { Host("machineName"), Host("processName"), Host("massTransitVersion") is { } v ? $"MassTransit {v}" : null }.Where(x => !string.IsNullOrEmpty(x)));
        Add("Host", host);
        foreach (var (key, value) in e.Headers)
        {
            Add(key, value);
        }

        return rows;
    }

    private static string? FormatTime(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.CurrentCulture)
            : text;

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
