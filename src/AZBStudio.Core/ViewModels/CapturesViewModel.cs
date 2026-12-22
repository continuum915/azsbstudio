using System.Collections.ObjectModel;
using AZBStudio.Core.Capture;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

public sealed record PollChoice(string Label, TimeSpan Interval)
{
    public override string ToString() => Label;
}

/// <summary>
/// The Capture page: start recording a topic or queue, watch messages arrive, and look through earlier captures.
/// One per connection. Captures run whether or not the page is open.
/// </summary>
public sealed partial class CapturesViewModel(
    ConnectionProfile profile,
    IEntityManager entities,
    IMessageService messages,
    ICaptureStore store,
    Func<RoutingGraph> graph,
    IDialogService? dialogs = null,
    Action<EntityPath, ServiceBusMessageView>? editAndSend = null,
    CaptureOptions? options = null,
    TimeProvider? time = null) : ViewModelBase, IAsyncDisposable
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private MessageFilter _filter = MessageFilter.Empty;

    public ObservableCollection<CaptureItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    public int RunningCount => Items.Count(i => i.IsRunning);

    public bool IsRecording => RunningCount > 0;

    public string RunningTip => RunningCount == 1 ? "1 capture is running" : $"{RunningCount} captures are running";

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var found = await store.ListAsync(profile.Id, cancellationToken).ConfigureAwait(true);
            foreach (var saved in found)
            {
                Items.Add(new CaptureItemViewModel(saved));
            }

            _ = RemoveLeftoversAsync([.. found.Where(s => s.LeftoverSubscription is not null)]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't read earlier captures. {ex.Message}";
        }

        Selected ??= Items.FirstOrDefault();
        OnItemsChanged();
        RefreshTargets();
    }

    /// <summary>Removes temporary subscriptions that earlier captures left behind when the app was killed or offline.</summary>
    private async Task RemoveLeftoversAsync(List<CaptureSummary> captures)
    {
        if (profile.IsReadOnly)
        {
            return;
        }

        foreach (var capture in captures)
        {
            try
            {
                var subscription = capture.LeftoverSubscription!.Value;
                if (await entities.GetAsync(subscription).ConfigureAwait(true) is not null)
                {
                    await entities.DeleteAsync(subscription).ConfigureAwait(true);
                }

                await store.MarkSubscriptionRemovedAsync(capture.Info).ConfigureAwait(true);
            }
#pragma warning disable CA1031 // Tried again on the next connect.
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"Removing {capture.LeftoverSubscription} failed: {ex}");
            }
#pragma warning restore CA1031
        }
    }

    // ---- Starting ----

    [ObservableProperty]
    public partial IReadOnlyList<string> TargetNames { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTopicTarget), nameof(IsQueueTarget), nameof(TargetNote), nameof(TargetProblem), nameof(FedByText))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial string TargetText { get; set; } = string.Empty;

    /// <summary>A SQL filter for the temporary subscription, so a busy topic only gives the messages wanted.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TargetProblem))]
    [NotifyCanExecuteChangedFor(nameof(StartCommand))]
    public partial string SqlFilterText { get; set; } = string.Empty;

    private static readonly PollChoice DefaultPoll = new("twice a second", TimeSpan.FromMilliseconds(500));

    public IReadOnlyList<PollChoice> PollChoices { get; } =
    [
        new("4 times a second", TimeSpan.FromMilliseconds(250)),
        DefaultPoll,
        new("every second", TimeSpan.FromSeconds(1)),
        new("every 5 seconds", TimeSpan.FromSeconds(5)),
    ];

    [ObservableProperty]
    public partial PollChoice Poll { get; set; } = DefaultPoll;

    /// <summary>The entity list changed, or the page opened.</summary>
    public void RefreshTargets()
    {
        TargetNames = graph().TopLevelNames;
        OnPropertyChanged(nameof(TargetNote));
        OnPropertyChanged(nameof(TargetProblem));
        OnPropertyChanged(nameof(FedByText));
        OnPropertyChanged(nameof(IsTopicTarget));
        OnPropertyChanged(nameof(IsQueueTarget));
        StartCommand.NotifyCanExecuteChanged();
    }

    private EntityPath? Target => string.IsNullOrWhiteSpace(TargetText) ? null : graph().FindTopLevelPath(TargetText.Trim());

    public bool IsTopicTarget => Target?.Kind == EntityKind.Topic;

    public bool IsQueueTarget => Target?.Kind == EntityKind.Queue;

    public string TargetNote => Target switch
    {
        { Kind: EntityKind.Topic } => "Complete: adds a temporary subscription that gets its own copy of every new message. "
            + "Your subscriptions and consumers aren't affected. It's removed when the capture stops. Needs Manage permission.",
        { Kind: EntityKind.Queue } => "Best effort: Service Bus can't copy a queue's messages, so this peeks again and again without locking anything. "
            + "A message that's consumed between two checks is missed, and the capture shows about how many were.",
        _ => "Records messages from the moment you start, without taking them from your consumers. Choose a topic or queue.",
    };

    /// <summary>A queue fed by topics can be recorded completely at those topics.</summary>
    public string? FedByText
    {
        get
        {
            if (Target is not { Kind: EntityKind.Queue } queue)
            {
                return null;
            }

            var topics = graph().Inbound(queue.Name).Select(e => e.Source.Topic).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return topics.Count == 0
                ? null
                : $"Topics forward here too. For a complete record of what they send, capture {string.Join(" or ", topics.Take(3))}{(topics.Count > 3 ? $" (or {topics.Count - 3} more)" : string.Empty)} instead.";
        }
    }

    public string? TargetProblem
    {
        get
        {
            if (string.IsNullOrWhiteSpace(TargetText))
            {
                return null;
            }

            if (Target is not { } path)
            {
                return "No topic or queue has this name.";
            }

            if (Items.Any(i => i.IsRunning && i.Info.Path == path))
            {
                return $"{path.Name} is already being captured.";
            }

            if (path.Kind == EntityKind.Topic)
            {
                if (profile.IsReadOnly)
                {
                    return "Read-only profile: capturing a topic adds a temporary subscription, so it's turned off.";
                }

                try
                {
                    if (!string.IsNullOrWhiteSpace(SqlFilterText))
                    {
                        SqlFilter.Parse(SqlFilterText);
                    }
                }
                catch (SqlFilterException ex)
                {
                    return $"Filter: {ex.Message}";
                }

                return null;
            }

            return graph().Find(path)?.Settings switch
            {
                QueueSettings { ForwardTo: { } next } => $"{path.Name} forwards everything to {next} on arrival, so there's nothing to peek. Capture {next} instead.",
                QueueSettings { EnablePartitioning: true } => CaptureSession.PartitionedText,
                _ => null,
            };
        }
    }

    private bool CanStart() => Target is not null && TargetProblem is null;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        if (Target is not { } path || TargetProblem is not null)
        {
            return;
        }

        var info = new CaptureInfo
        {
            Id = Guid.NewGuid(),
            ProfileId = profile.Id,
            Path = path,
            Filter = path.Kind == EntityKind.Topic && !string.IsNullOrWhiteSpace(SqlFilterText) ? SqlFilterText.Trim() : null,
            StartedAt = _time.GetUtcNow(),
        };
        var session = new CaptureSession(info, entities, messages, store, profile, (options ?? new CaptureOptions()) with { PollInterval = Poll.Interval }, _time);
        var item = new CaptureItemViewModel(session);
        var wasRunning = true;
        session.Changed += (_, _) =>
        {
            if (Selected == item)
            {
                OnSelectedItemUpdated();
            }

            if (wasRunning != session.IsRunning)
            {
                wasRunning = session.IsRunning;
                OnItemsChanged();
            }
        };
        Items.Insert(0, item);
        Status = null;
        Selected = item;
        session.Start();
        TargetText = string.Empty;
        SqlFilterText = string.Empty;
        OnItemsChanged();
    }

    private bool CanStop() => Selected?.CanStop == true;

    [RelayCommand(CanExecute = nameof(CanStop))]
    private async Task StopAsync()
    {
        if (Selected?.Session is { } session)
        {
            await session.StopAsync().ConfigureAwait(true);
        }
    }

    // ---- The open capture ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelected))]
    public partial CaptureItemViewModel? Selected { get; set; }

    public bool HasSelected => Selected is not null;

    /// <summary>The open capture's messages that match the filter, newest first.</summary>
    public ObservableCollection<MessageRowViewModel> Messages { get; } = [];

    public bool HasMessages => Selected?.Count > 0;

    public string? EmptyText => Selected switch
    {
        null or { Count: > 0 } => null,
        { IsRunning: true } => "Nothing yet. New messages appear here as they're sent.",
        _ => "No messages were captured.",
    };

    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    public string? MatchText => _filter.IsEmpty || Selected is null ? null : $"{Messages.Count:N0} of {Selected.Rows.Count:N0} match.";

    [ObservableProperty]
    public partial string? Status { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedMessage), nameof(SelectedBody), nameof(BodyTitle), nameof(SelectedProperties), nameof(SelectedMassTransit), nameof(IsSelectedMassTransit))]
    [NotifyCanExecuteChangedFor(nameof(EditAndSendCommand))]
    public partial MessageRowViewModel? SelectedMessage { get; set; }

    public bool HasSelectedMessage => SelectedMessage is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedBody), nameof(BodyTitle), nameof(EnvelopeToggleText))]
    public partial bool ShowEnvelope { get; set; }

    public string EnvelopeToggleText => ShowEnvelope ? "Show message only" : "Show envelope";

    [RelayCommand]
    private void ToggleEnvelope() => ShowEnvelope = !ShowEnvelope;

    public bool IsSelectedMassTransit => SelectedMessage?.IsMassTransit == true;

    public string BodyTitle => IsSelectedMassTransit && !ShowEnvelope ? "Message" : "Body";

    public string SelectedBody => SelectedMessage switch
    {
        null => string.Empty,
        { Envelope: { } envelope } when !ShowEnvelope => envelope.Payload,
        var row => MessagesViewModel.PrettyBody(row.Message.Body),
    };

    public IReadOnlyList<PropertyRow> SelectedProperties => SelectedMessage is { } row ? MessagesViewModel.Describe(row.Message) : [];

    public IReadOnlyList<PropertyRow> SelectedMassTransit =>
        SelectedMessage is { Envelope: { } envelope } row ? MessagesViewModel.DescribeMassTransit(envelope, row.Message) : [];

    partial void OnSelectedChanged(CaptureItemViewModel? oldValue, CaptureItemViewModel? newValue)
    {
        if (oldValue is not null)
        {
            oldValue.RowsAdded -= OnRowsAdded;
        }

        if (newValue is not null)
        {
            newValue.RowsAdded += OnRowsAdded;
        }

        SelectedMessage = null;
        ApplyFilter();
        OnSelectedItemUpdated();
        if (newValue is { IsLoaded: false })
        {
            _ = LoadMessagesAsync(newValue);
        }
    }

    private async Task LoadMessagesAsync(CaptureItemViewModel item)
    {
        try
        {
            var saved = await store.LoadMessagesAsync(item.Info).ConfigureAwait(true);
            if (item.IsLoaded)
            {
                return; // Opened twice before the first read finished.
            }

            item.SetLoaded(saved);
            if (Selected == item)
            {
                ApplyFilter();
                ExportCommand.NotifyCanExecuteChanged();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't read this capture. {ex.Message}";
        }
    }

    partial void OnFilterTextChanged(string value)
    {
        _filter = MessageFilter.Parse(value);
        ApplyFilter();
    }

    private void OnRowsAdded(object? sender, IReadOnlyList<MessageRowViewModel> rows)
    {
        foreach (var row in rows)
        {
            if (_filter.Matches(row.Searchable))
            {
                Messages.Insert(0, row);
            }
        }

        OnPropertyChanged(nameof(MatchText));
        ExportCommand.NotifyCanExecuteChanged();
    }

    private void ApplyFilter()
    {
        var keep = SelectedMessage;
        Messages.Clear();
        foreach (var row in Selected?.Rows.AsEnumerable().Reverse() ?? [])
        {
            if (_filter.Matches(row.Searchable))
            {
                Messages.Add(row);
            }
        }

        SelectedMessage = keep is not null && Messages.Contains(keep) ? keep : null;
        OnPropertyChanged(nameof(MatchText));
        ExportCommand.NotifyCanExecuteChanged();
    }

    private bool CanExport() => dialogs is not null && Messages.Count > 0;

    /// <summary>Saves the messages the filter shows, oldest first, in the same format as the Messages tab's export.</summary>
    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportAsync(CancellationToken cancellationToken)
    {
        if (dialogs is null || Selected is not { } item)
        {
            return;
        }

        var rows = Messages.Reverse().Select(r => r.Message).ToList();
        var filter = _filter.IsEmpty ? null : FilterText.Trim();
        var now = _time.GetUtcNow();
        var file = await dialogs.PickSaveFileAsync(
            $"Export {rows.Count} captured {(rows.Count == 1 ? "message" : "messages")}",
            "capture-" + MessageExport.SuggestedFileName(item.Info.Path, SubQueue.None, now),
            "JSON",
            "*.json").ConfigureAwait(true);
        if (file is null)
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(file, MessageExport.ToJson(item.Info.Path, SubQueue.None, rows, filter, now), cancellationToken).ConfigureAwait(true);
            Status = $"Exported {rows.Count:N0} to {Path.GetFileName(file)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't export. {ex.Message}";
        }
    }

    private bool CanDelete() => Selected is { IsRunning: false };

    /// <summary>Deletes the open capture from this computer. Nothing in the namespace changes.</summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private async Task DeleteAsync()
    {
        if (Selected is not { IsRunning: false } item)
        {
            return;
        }

        if (dialogs is not null && !await dialogs.ConfirmAsync(
                "Delete capture?",
                $"Deletes the {item.Count:N0} {(item.Count == 1 ? "message" : "messages")} captured from {item.Name} from this computer. This can't be undone. Nothing in the namespace changes.",
                "Delete capture").ConfigureAwait(true))
        {
            return;
        }

        try
        {
            await store.DeleteAsync(item.Info).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = $"Couldn't delete this capture. {ex.Message}";
            return;
        }

        var index = Items.IndexOf(item);
        Items.Remove(item);
        Selected = Items.Count == 0 ? null : Items[Math.Min(index, Items.Count - 1)];
        OnItemsChanged();
    }

    private bool CanEditAndSend() => editAndSend is not null && SelectedMessage is not null;

    /// <summary>Opens "Routing &amp; send" on the captured topic or queue with this message loaded.</summary>
    [RelayCommand(CanExecute = nameof(CanEditAndSend))]
    private void EditAndSend()
    {
        if (Selected is { } item && SelectedMessage is { } row)
        {
            editAndSend?.Invoke(item.Info.Path, row.Message);
        }
    }

    private void OnSelectedItemUpdated()
    {
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(EmptyText));
        StopCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
    }

    private void OnItemsChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(RunningCount));
        OnPropertyChanged(nameof(IsRecording));
        OnPropertyChanged(nameof(RunningTip));
        OnPropertyChanged(nameof(TargetProblem));
        StartCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Stops every running capture, all at once, and waits for them to clean up.</summary>
    public async ValueTask DisposeAsync() =>
        await Task.WhenAll(Items.Select(i => i.Session).OfType<CaptureSession>().Select(s => s.DisposeAsync().AsTask())).ConfigureAwait(true);
}
