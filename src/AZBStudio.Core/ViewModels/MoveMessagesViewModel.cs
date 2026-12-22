using System.Collections.ObjectModel;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Filtering;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>A queue or topic messages can be moved or copied to, with what matters about it as a target.</summary>
public sealed record MoveTarget(EntityPath Path)
{
    public bool RequiresSession { get; init; }

    public bool DuplicateDetection { get; init; }

    public bool Partitioned { get; init; }

    public string? ForwardsTo { get; init; }

    /// <summary>The entity status when it isn't Active (Disabled, SendDisabled, ReceiveDisabled).</summary>
    public string? Status { get; init; }

    /// <summary>What MassTransit uses it for, when it recognises it.</summary>
    public string? Role { get; init; }

    /// <summary>Why it's suggested for these messages; null when it isn't.</summary>
    public string? Suggestion { get; init; }

    public bool CanSend => Status is null or "Active" or "ReceiveDisabled";

    public string Name => Path.Name;

    public string KindName => Path.Kind == EntityKind.Topic ? "topic" : "queue";

    /// <summary>One line of facts: "topic · sessions · duplicate detection · forwards to x".</summary>
    public string Facts => string.Join(" · ", new[]
    {
        KindName,
        Suggestion,
        RequiresSession ? "requires sessions" : null,
        DuplicateDetection ? "duplicate detection" : null,
        Partitioned ? "partitioned" : null,
        ForwardsTo is null ? null : $"forwards to {ForwardsTo}",
        Status is null or "Active" ? null : Status,
    }.Where(s => !string.IsNullOrEmpty(s)));
}

/// <summary>What the move dialog needs to know about the namespace and the messages' source.</summary>
public sealed record MoveContext(IReadOnlyList<MoveTarget> Targets)
{
    /// <summary>The source entity's max delivery count: a message passed over that reaches it is dead-lettered.</summary>
    public int SourceMaxDeliveryCount { get; init; } = 10;

    public bool SourceRequiresSession { get; init; }

    /// <summary>The source is a MassTransit error or skipped queue, which nothing consumes.</summary>
    public bool SourceIsSideQueue { get; init; }

    public bool SourceIsErrorQueue { get; init; }

    public static MoveContext Empty { get; } = new([]);

    /// <summary>
    /// Targets for importing <paramref name="file"/>: the entity it's imported from the menu of (a subscription's topic)
    /// first, then the queue or topic with the name the messages came from, and that error queue's endpoint.
    /// </summary>
    public static MoveContext ForImport(RoutingGraph graph, MassTransitTopology topology, EntityPath opened, MessageFile file)
    {
        ArgumentNullException.ThrowIfNull(file);
        var context = From(graph, topology, opened, SubQueue.None);
        var from = file.Source is { } source ? source.Topic ?? source.Name : null;
        var role = file.Source is { Kind: EntityKind.Queue } queue ? EntityViewFilter.RoleOf(queue.Name) : QueueRole.Endpoint;
        var endpoint = role == QueueRole.Endpoint ? null : from![..from!.LastIndexOf('_')];
        bool Is(MoveTarget t, string? name) => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase);
        return context with
        {
            Targets = [.. context.Targets.Select(t => t with
            {
                Suggestion = Is(t, opened.Topic ?? opened.Name) ? "the one you opened"
                    : Is(t, endpoint) ? "the endpoint of the queue they came from"
                    : Is(t, from) ? "same name as where they came from"
                    : null,
            })],
            SourceRequiresSession = false,
            SourceIsSideQueue = role != QueueRole.Endpoint,
            SourceIsErrorQueue = role == QueueRole.Error,
        };
    }

    /// <summary>
    /// Every queue and topic in <paramref name="graph"/> as a target, with suggestions for messages from
    /// <paramref name="source"/>: an error or skipped queue's endpoint, a subscription's topic and the endpoint it
    /// delivers to, and for dead letters the entity they came from.
    /// </summary>
    public static MoveContext From(RoutingGraph graph, MassTransitTopology topology, EntityPath source, SubQueue subQueue)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(topology);
        var suggestions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Suggest(EntityPath path, string why) => suggestions.TryAdd(path.ToString(), why);

        if (source.Kind == EntityKind.Queue && topology.SideQueue(source.Name) is { } side)
        {
            Suggest(EntityPath.Queue(side.Endpoint), "its endpoint");
        }

        if (source.Kind == EntityKind.Subscription)
        {
            if (subQueue != SubQueue.None)
            {
                Suggest(EntityPath.TopicPath(source.Topic!), "its topic");
            }

            if (topology.Consumer(source) is { } consumer)
            {
                Suggest(EntityPath.Queue(consumer.Queue), "the endpoint it delivers to");
            }
        }
        else if (subQueue != SubQueue.None)
        {
            Suggest(source, "where they came from");
        }

        var targets = new List<MoveTarget>();
        foreach (var name in graph.TopLevelNames)
        {
            if (graph.FindTopLevelPath(name) is not { } path || graph.Find(path) is not { } entity)
            {
                continue;
            }

            var target = entity.Settings switch
            {
                QueueSettings q => new MoveTarget(path)
                {
                    RequiresSession = q.RequiresSession,
                    DuplicateDetection = q.RequiresDuplicateDetection,
                    Partitioned = q.EnablePartitioning,
                    ForwardsTo = EntitySettings.NormalizeForwardTarget(q.ForwardTo),
                    Status = q.Status,
                },
                TopicSettings t => new MoveTarget(path)
                {
                    DuplicateDetection = t.RequiresDuplicateDetection,
                    Partitioned = t.EnablePartitioning,
                    Status = t.Status,
                },
                _ => new MoveTarget(path),
            };
            targets.Add(target with
            {
                Role = topology.Describe(path),
                Suggestion = suggestions.GetValueOrDefault(path.ToString()),
            });
        }

        var settings = graph.Find(source)?.Settings as ReceivableSettings;
        var sideQueue = source.Kind == EntityKind.Queue ? topology.SideQueue(source.Name) : null;
        return new MoveContext(targets)
        {
            SourceMaxDeliveryCount = settings?.MaxDeliveryCount ?? 10,
            SourceRequiresSession = settings?.RequiresSession ?? false,
            SourceIsSideQueue = sideQueue is not null,
            SourceIsErrorQueue = sideQueue is { Kind: EndpointQueueKind.Error },
        };
    }
}

/// <summary>
/// The "Move or copy" dialog: pick any queue or topic, choose move or copy, and see what will happen before it does.
/// Moves are copy first, like resubmit. It also imports messages from a file, which is a copy whose source is the file.
/// The dialog is the confirmation, so it names the source, target and profile.
/// </summary>
public sealed partial class MoveMessagesViewModel : ViewModelBase
{
    private readonly IReadOnlyList<ServiceBusMessageView> _chosen;
    private readonly IReadOnlyList<ServiceBusMessageView> _loaded;
    private readonly MoveContext _context;
    private readonly IDialogService? _dialogs;
    private readonly DateTimeOffset _now;
    private bool _idsTouched;
    private bool _settingIds;

    public MoveMessagesViewModel(
        EntityPath source,
        SubQueue subQueue,
        IReadOnlyList<ServiceBusMessageView> chosen,
        IReadOnlyList<ServiceBusMessageView> loaded,
        MoveContext context,
        string profileName,
        IDialogService? dialogs = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(context);
        Source = source;
        SubQueue = subQueue;
        _chosen = chosen;
        _loaded = loaded;
        _context = context;
        _dialogs = dialogs;
        _now = (time ?? TimeProvider.System).GetUtcNow();
        ProfileName = profileName;
        SendTarget = source.Kind == EntityKind.Subscription ? EntityPath.TopicPath(source.Topic!) : source;

        // Dead letters and failed MassTransit messages are usually meant to leave; anything else is usually a copy.
        IsMove = subQueue != SubQueue.None || context.SourceIsSideQueue;
        DropFaultHeaders = context.SourceIsErrorQueue;
        RefreshMatches();
        Target = context.Targets.FirstOrDefault(t => t.Suggestion is not null && t.CanSend && !IsSameAsSource(t));
    }

    /// <summary>Imports <paramref name="file"/>, to <paramref name="opened"/> unless another target is picked.</summary>
    public static MoveMessagesViewModel ForImport(
        MessageFile file, EntityPath opened, MoveContext context, string profileName, IDialogService? dialogs = null, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(context);
        var dialog = new MoveMessagesViewModel(opened, SubQueue.None, file.Messages, file.Messages, context, profileName, dialogs, time)
        {
            File = file,
            IsMove = false,
        };
        dialog.Target = context.Targets.FirstOrDefault(t => t.Path == dialog.SendTarget) ?? dialog.Target;
        dialog.SetIds(dialog.DefaultNewIds);
        return dialog;
    }

    /// <summary>The file being imported; null when moving or copying.</summary>
    public MessageFile? File { get; private init; }

    public bool IsImport => File is not null;

    public bool ShowsModes => !IsImport;

    public EntityPath Source { get; }

    public SubQueue SubQueue { get; }

    public string ProfileName { get; }

    /// <summary>Where these messages would go by resubmitting: the source, or a subscription's topic.</summary>
    public EntityPath SendTarget { get; }

    public int Count => _chosen.Count;

    public string Where => SubQueue == SubQueue.DeadLetter ? $"the dead-letter queue of {Source}" : Source.ToString();

    public string Title => IsImport ? $"Import {Count:N0} {Plural(Count, "message")}" : $"Move or copy {Count} {Plural(Count, "message")}";

    // ---- Target ----

    [ObservableProperty]
    public partial string Search { get; set; } = string.Empty;

    partial void OnSearchChanged(string value) => RefreshMatches();

    /// <summary>Targets matching the search; suggestions first.</summary>
    public ObservableCollection<MoveTarget> Matches { get; } = [];

    [ObservableProperty]
    public partial MoveTarget? Target { get; set; }

    partial void OnTargetChanged(MoveTarget? value)
    {
        if (!_idsTouched)
        {
            SetIds(DefaultNewIds);
        }

        Changed();
    }

    public bool HasTarget => Target is not null;

    private void RefreshMatches()
    {
        var words = Search.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = _context.Targets
            .Where(t => words.All(w => t.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.Suggestion is null)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .Take(200)
            .ToList();
        var keep = Target;
        Matches.Clear();
        foreach (var t in matches)
        {
            Matches.Add(t);
        }

        if (keep is not null && !Matches.Contains(keep))
        {
            Matches.Insert(0, keep);
        }

        // Clearing the list deselects it in the view; keep the chosen target chosen.
        Target = keep;
    }

    // ---- Options ----

    [ObservableProperty]
    public partial bool IsMove { get; set; }

    partial void OnIsMoveChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCopy));
        Changed();
    }

    public bool IsCopy
    {
        get => !IsMove;
        set => IsMove = !value;
    }

    [ObservableProperty]
    public partial bool NewMessageIds { get; set; }

    partial void OnNewMessageIdsChanged(bool value)
    {
        if (!_settingIds)
        {
            _idsTouched = true;
        }

        Changed();
    }

    [ObservableProperty]
    public partial bool DropFaultHeaders { get; set; }

    partial void OnDropFaultHeadersChanged(bool value) => Changed();

    /// <summary>
    /// New message IDs by default only when sending back to where the messages came from and that has duplicate
    /// detection: their IDs were seen there already. A different target has never seen them, so keeping them is
    /// safe and makes a retried move harmless (the target drops the second copy). An import gets new ones wherever there's
    /// duplicate detection: a file is often replayed more than once, and the second run would vanish without an error.
    /// </summary>
    public bool DefaultNewIds => Target is { DuplicateDetection: true } t && (IsImport || t.Path == SendTarget);

    private void SetIds(bool value)
    {
        _settingIds = true;
        NewMessageIds = value;
        _settingIds = false;
    }

    public bool ShowsFaultHeaderOption => _context.SourceIsSideQueue || _chosen.Any(m => m.ApplicationProperties.Keys.Any(TransferOptions.IsMassTransitFaultHeader));

    /// <summary>Edits made with "Edit properties…", applied to every copy.</summary>
    public MessageEdit? Edit { get; private set; }

    public string EditSummary => Edit is null || Edit with { NewMessageId = false } is { IsEmpty: true }
        ? "No changes to the messages."
        : "Changes from \"Edit properties\" are applied to every copy.";

    [RelayCommand]
    private async Task EditPropertiesAsync()
    {
        if (_dialogs is null)
        {
            return;
        }

        var editor = new MessageEditorViewModel(Count, Target?.Name ?? "the target", ProfileName, NewMessageIds)
        {
            CustomTitle = $"Edit {Count} {Plural(Count, "message")} before {(IsImport ? "importing" : IsMove ? "moving" : "copying")}",
            CustomDescription = "These changes are applied to each copy. Blank fields keep each message's own value.",
            CustomConfirmLabel = "Apply",
        };
        await _dialogs.EditMessageAsync(editor).ConfigureAwait(true);
        if (!editor.Saved)
        {
            return;
        }

        Edit = editor.Build();
        if (editor.NewMessageId != NewMessageIds)
        {
            NewMessageIds = editor.NewMessageId;
        }

        OnPropertyChanged(nameof(EditSummary));
        Changed();
    }

    public TransferOptions BuildOptions() => new()
    {
        Edit = (Edit ?? new MessageEdit()) with { NewMessageId = NewMessageIds },
        DropMassTransitFaultHeaders = DropFaultHeaders && ShowsFaultHeaderOption,
    };

    // ---- What will happen ----

    private bool IsSameAsSource(MoveTarget t) => SubQueue == SubQueue.None && t.Path == SendTarget;

    /// <summary>A scheduled message can't be received before its time.</summary>
    private bool CannotMove(ServiceBusMessageView m) => m.IsScheduledAt(_now);

    /// <summary>Deferred messages are fetched by sequence number, so they need no scan and none passes over them.</summary>
    private static bool IsScanned(ServiceBusMessageView m) => m.State != MessageState.Deferred;

    /// <summary>The messages that will actually be sent: for a move, those that can be received.</summary>
    public IReadOnlyList<ServiceBusMessageView> ToSend => IsMove ? [.. _chosen.Where(m => !CannotMove(m))] : _chosen;

    public int Skipped => _chosen.Count - ToSend.Count;

    /// <summary>Unchosen messages ahead of the chosen ones in an active queue: the scan passes them, adding a delivery.</summary>
    private List<ServiceBusMessageView> PassedOver()
    {
        if (!IsMove || SubQueue != SubQueue.None)
        {
            return [];
        }

        var chosen = ToSend.Where(IsScanned).Select(m => m.SequenceNumber).ToHashSet();
        if (chosen.Count == 0)
        {
            return [];
        }

        var last = chosen.Max();
        return [.. _loaded.Where(m => m.SequenceNumber < last && !chosen.Contains(m.SequenceNumber) && IsScanned(m) && !CannotMove(m))];
    }

    /// <summary>Reasons the button stays off.</summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            var problems = new List<string>();
            if (Target is not { } t)
            {
                problems.Add("Pick a queue or topic.");
                return problems;
            }

            if (!t.CanSend)
            {
                problems.Add($"{t.Name} is {t.Status} and won't accept messages.");
            }

            if (IsSameAsSource(t) && IsMove)
            {
                problems.Add($"These messages are already in {t.Name}.");
            }

            if (IsMove && SubQueue == SubQueue.None && _context.SourceRequiresSession)
            {
                problems.Add($"{Source.Name} uses sessions, and moving out of a session queue isn't supported yet. Copy works.");
            }

            if (t.RequiresSession)
            {
                var missing = Edit?.SessionId switch
                {
                    { Length: > 0 } => 0,
                    "" => ToSend.Count,
                    _ => ToSend.Count(m => string.IsNullOrEmpty(m.SessionId)),
                };
                if (missing > 0)
                {
                    problems.Add($"{t.Name} requires sessions, and {missing} of these {Plural(missing, "message")} {(missing == 1 ? "has" : "have")} no session ID. Set one with Edit properties.");
                }
            }

            var risky = PassedOver().Count(m => m.DeliveryCount + 1 >= _context.SourceMaxDeliveryCount);
            if (risky > 0)
            {
                problems.Add($"{risky} other {Plural(risky, "message")} ahead of these would reach {Source.Name}'s max delivery count ({_context.SourceMaxDeliveryCount}) and be dead-lettered. Check them too, or move them first.");
            }

            if (ToSend.Count == 0 && _chosen.Count > 0)
            {
                problems.Add("None of these messages can be moved now. Copy works.");
            }

            return problems;
        }
    }

    /// <summary>Things worth knowing that don't block.</summary>
    public IReadOnlyList<string> Notes
    {
        get
        {
            var notes = new List<string>();
            if (Target is not { } t)
            {
                return notes;
            }

            if (Skipped > 0)
            {
                notes.Add($"{Skipped} scheduled {Plural(Skipped, "message")} can't be moved and will be left where {(Skipped == 1 ? "it is" : "they are")}.");
            }

            if (File is { } file)
            {
                AddFileNotes(notes, file);
            }

            var deferred = IsMove ? ToSend.Count(m => !IsScanned(m)) : 0;
            if (deferred > 0)
            {
                notes.Add($"{deferred} of these {(deferred == 1 ? "is" : "are")} deferred. A consumer waiting to pick {(deferred == 1 ? "it" : "them")} up by sequence number won't find {(deferred == 1 ? "it" : "them")} any more.");
            }

            var passed = PassedOver().Count;
            if (passed > 0)
            {
                notes.Add($"{passed} other {Plural(passed, "message")} ahead of these will get one more delivery while they're found.");
            }

            if (IsMove && SubQueue == SubQueue.None && !_context.SourceIsSideQueue)
            {
                notes.Add($"If something is consuming {Source.Name}, messages it holds can't be moved and are reported as not found.");
            }

            if (t.Path.Kind == EntityKind.Topic)
            {
                notes.Add($"Every subscription on {t.Name} whose rules match gets a copy.");
            }

            if (NewMessageIds)
            {
                notes.Add("Each copy gets a new message ID.");
            }
            else if (t.DuplicateDetection)
            {
                notes.Add($"{t.Name} has duplicate detection on and the IDs are kept, so {(IsImport ? "any it has seen lately are dropped without an error" : "running this again won't deliver twice")}.");
            }

            if (t.ForwardsTo is { } forward)
            {
                notes.Add($"{t.Name} forwards everything to {forward}.");
            }

            return notes;
        }
    }

    private void AddFileNotes(List<string> notes, MessageFile file)
    {
        if (file.Problems.Count > 0)
        {
            notes.Add($"{file.Problems.Count:N0} {Plural(file.Problems.Count, "message")} in the file can't be read and will be left out. {file.Problems[0]}");
        }

        if (file.IsOlderFormat)
        {
            notes.Add(file.IsCapture
                ? "This capture was made by an older version, which didn't save reply-to, To or time to live."
                : "This file has no format version, as in exports from older versions. Those didn't save reply-to, To, time to live or some property types (a long number may arrive as an int).");
        }

        var later = _chosen.Count(m => m.ScheduledEnqueueTime > _now);
        if (later > 0)
        {
            notes.Add($"{later:N0} {(later == 1 ? "was" : "were")} scheduled for later. {(later == 1 ? "It's" : "They're")} sent now.");
        }
    }

    public bool HasProblems => Problems.Count > 0;

    public bool HasNotes => Notes.Count > 0;

    public bool CanConfirm => Problems.Count == 0;

    public string ConfirmLabel => $"{(IsImport ? "Import" : IsMove ? "Move" : "Copy")} {ToSend.Count:N0}";

    public string Summary
    {
        get
        {
            if (File is { } file)
            {
                return DescribeImport(file);
            }

            if (Target is not { } t)
            {
                return $"Choose where to send {Count} {Plural(Count, "message")} from {Where} on {ProfileName}.";
            }

            var n = ToSend.Count;
            var what = $"{n} {Plural(n, "message")}";
            return IsMove
                ? $"Moves {what} from {Where} to {t.KindName} {t.Name} on {ProfileName}. Each copy is sent before its original is removed."
                : $"Copies {what} from {Where} to {t.KindName} {t.Name} on {ProfileName}. The originals stay where they are.";
        }
    }

    private string DescribeImport(MessageFile file)
    {
        var what = $"{Count:N0} {Plural(Count, "message")}";
        var origin = file.Source is { } source
            ? $" ({(file.IsCapture ? "captured" : "exported")} from {(file.SubQueue == SubQueue.DeadLetter ? "the dead-letter queue of " : string.Empty)}{source}{(file.SavedAt is { } at ? $" on {at.ToLocalTime():d MMM yyyy}" : string.Empty)})"
            : string.Empty;
        return Target is { } t
            ? $"Sends {what} from {file.Name}{origin} to {t.KindName} {t.Name} on {ProfileName}. The file isn't changed."
            : $"Choose where to send {what} from {file.Name}{origin} on {ProfileName}.";
    }

    public bool Saved { get; private set; }

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private void Save() => Saved = true;

    private void Changed()
    {
        OnPropertyChanged(nameof(HasTarget));
        OnPropertyChanged(nameof(Problems));
        OnPropertyChanged(nameof(HasProblems));
        OnPropertyChanged(nameof(Notes));
        OnPropertyChanged(nameof(HasNotes));
        OnPropertyChanged(nameof(CanConfirm));
        OnPropertyChanged(nameof(ConfirmLabel));
        OnPropertyChanged(nameof(Summary));
        SaveCommand.NotifyCanExecuteChanged();
    }

    private static string Plural(int n, string word) => n == 1 ? word : word + "s";
}
