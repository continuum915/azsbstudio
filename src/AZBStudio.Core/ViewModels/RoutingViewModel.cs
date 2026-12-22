using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.MassTransit;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>An entity link in the routing tab; clicking it opens that entity.</summary>
public sealed record EntityLink(EntityPath Path, string Label, string Note, bool IsMissing = false)
{
    public string KindLetter => Path.Kind switch
    {
        EntityKind.Queue => "Q",
        EntityKind.Topic => "T",
        _ => "S",
    };

    public bool IsQueue => Path.Kind == EntityKind.Queue;

    public bool IsTopic => Path.Kind == EntityKind.Topic;

    public bool IsSubscription => Path.Kind == EntityKind.Subscription;

    public bool HasNote => Note.Length > 0;
}

/// <summary>One hop in a forward chain, indented by depth.</summary>
public sealed record HopRow(EntityLink Link, int Depth, string? Problem)
{
    public double Indent => Depth * 18;

    public bool HasProblem => Problem is not null;
}

/// <summary>One rule line on a route card.</summary>
public sealed record RouteRuleLine(string Name, string Kind, string Filter, string? Action)
{
    public bool HasAction => Action is not null;
}

/// <summary>
/// A card under "Where messages go": a subscription of the topic (or the entity itself for a queue or
/// subscription) with its rules, forward chain and dead-letter target, plus the live test outcome.
/// </summary>
public sealed partial class RouteCard : ObservableObject
{
    public RouteCard(EntityLink entity, IReadOnlyList<RouteRuleLine> rules, IReadOnlyList<HopRow> forward, IReadOnlyList<HopRow> deadLetter, string? emptyText, string? massTransitNote = null)
    {
        Entity = entity;
        MassTransitNote = massTransitNote;
        Rules = rules;
        Forward = forward;
        DeadLetter = deadLetter;
        EmptyText = emptyText;
    }

    public EntityLink Entity { get; }

    /// <summary>The card's MassTransit role, e.g. "delivers OrderSubmitted to the order-service receive endpoint".</summary>
    public string? MassTransitNote { get; }

    public bool HasMassTransitNote => MassTransitNote is not null;

    public IReadOnlyList<RouteRuleLine> Rules { get; }

    public bool HasRules => Rules.Count > 0;

    public IReadOnlyList<HopRow> Forward { get; }

    public bool HasForward => Forward.Count > 0;

    public IReadOnlyList<HopRow> DeadLetter { get; }

    public bool HasDeadLetter => DeadLetter.Count > 0;

    /// <summary>Shown when the card has nothing else, e.g. "Messages stay here until received".</summary>
    public string? EmptyText { get; }

    public bool HasEmptyText => EmptyText is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMatch), nameof(IsNoMatch), nameof(IsUnknown), nameof(HasOutcome), nameof(OutcomeLabel))]
    public partial FilterOutcome? Outcome { get; set; }

    [ObservableProperty]
    public partial string? OutcomeReason { get; set; }

    public bool HasOutcome => Outcome is not null;

    public bool IsMatch => Outcome == FilterOutcome.Match;

    public bool IsNoMatch => Outcome == FilterOutcome.NoMatch;

    public bool IsUnknown => Outcome == FilterOutcome.Unknown;

    public string OutcomeLabel => Outcome switch
    {
        FilterOutcome.Match => "Matches",
        FilterOutcome.NoMatch => "No match",
        FilterOutcome.Unknown => "Can't tell",
        _ => string.Empty,
    };
}

/// <summary>An application property row in the test message.</summary>
public sealed partial class TestPropertyRow : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;
}

/// <summary>One <c>{{name}}</c> in the send panel, with the value typed for it.</summary>
public sealed partial class PlaceholderField : ObservableObject
{
    public PlaceholderField(string name, string? defaultValue, string value)
    {
        Name = name;
        Default = defaultValue;
        Value = value;
    }

    public string Name { get; }

    /// <summary>The value after the colon in the token, or null when there is none.</summary>
    public string? Default { get; internal set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMissing))]
    public partial string Value { get; set; }

    /// <summary>Nothing typed and no default to fall back on.</summary>
    public bool IsMissing => Value.Length == 0 && Default is null;

    public string Hint => Default is null ? "required" : Default.Length == 0 ? "may be empty" : $"default: {Default}";
}

/// <summary>A place the test message lands, shown as a chip.</summary>
public sealed record LandingChip(EntityLink Link, string Route, bool IsLost);

/// <summary>
/// The "Routing &amp; send" tab: what forwards into this entity, where its messages go, and a live
/// test message evaluated locally against every filter on the way, with Send in the same card.
/// </summary>
public sealed partial class RoutingViewModel : ViewModelBase
{
    private readonly RoutingGraph _graph;
    private readonly IMessageService? _messages;
    private readonly ConnectionProfile? _profile;
    private readonly Action<EntityPath>? _navigate;
    private readonly TimeProvider _time;
    private readonly MessageTypeCatalog _catalog;
    private readonly IDialogService? _dialogs;
    private readonly Guid _previewMessageId = Guid.NewGuid();
    private readonly Guid _previewConversationId = Guid.NewGuid();
    private readonly ISendTemplateStore? _templates;
    private readonly IScheduledLog? _scheduledLog;
    private readonly Action<EntityPath>? _showScheduled;
    private string? _lastTemplate;
    private bool _suspend;

    // Something put a message in the panel (Edit and send, Use as template), so the default template must not replace it.
    private bool _panelLoaded;

    // Values typed for placeholders, kept by name so removing and retyping a token doesn't lose them.
    private readonly Dictionary<string, string> _placeholderValues = new(StringComparer.Ordinal);
    private readonly Guid _previewGuid = Guid.NewGuid();

    public RoutingViewModel(
        EntityPath path,
        RoutingGraph graph,
        IMessageService? messages = null,
        ConnectionProfile? profile = null,
        Action<EntityPath>? navigate = null,
        TimeProvider? time = null,
        MessageTypeCatalog? massTransit = null,
        IDialogService? dialogs = null,
        ISendTemplateStore? templates = null,
        IScheduledLog? scheduledLog = null,
        Action<EntityPath>? showScheduled = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        _templates = templates;
        _scheduledLog = scheduledLog;
        _showScheduled = showScheduled;
        Path = path;
        _graph = graph;
        _messages = messages;
        _profile = profile;
        _navigate = navigate;
        _time = time ?? TimeProvider.System;
        _dialogs = dialogs;
        _catalog = massTransit ?? new MessageTypeCatalog { Topology = new MassTransitTopology(graph) };
        Topology = _catalog.Topology;

        SendTarget = path.Kind == EntityKind.Subscription ? EntityPath.TopicPath(path.Topic!) : path;
        MassTransitNote = Topology.Describe(path);
        Inbound = BuildInbound();
        Cards = BuildCards();
        Properties.CollectionChanged += (_, e) =>
        {
            foreach (TestPropertyRow row in e.NewItems ?? Array.Empty<TestPropertyRow>())
            {
                row.PropertyChanged += OnPropertyRowChanged;
            }

            foreach (TestPropertyRow row in e.OldItems ?? Array.Empty<TestPropertyRow>())
            {
                row.PropertyChanged -= OnPropertyRowChanged;
            }

            Evaluate();
        };
        Properties.Add(new TestPropertyRow());

        // Entities MassTransit created start in MassTransit mode with the type they carry.
        RefreshMessageTypes();
        var preferred = Topology.TypesFor(SendTarget);
        if (preferred.Count > 0)
        {
            _suspend = true;
            try
            {
                IsMassTransitMode = true;
                var urn = _catalog.Resolve(preferred[0].Value);
                ApplyType(urn, _catalog.TemplateFor(urn));
            }
            finally
            {
                _suspend = false;
            }

            Evaluate();
        }

        UpdateMassTransit();
        TemplatesLoaded = LoadTemplatesAsync(applyDefault: true);
    }

    /// <summary>The namespace's routing this view was built from.</summary>
    public RoutingGraph Graph => _graph;

    /// <summary>MassTransit's topology in this namespace, as far as names and forwards show it.</summary>
    public MassTransitTopology Topology { get; }

    /// <summary>This entity's MassTransit role, shown above the routes; null when it has none.</summary>
    public string? MassTransitNote { get; }

    public bool HasMassTransitNote => MassTransitNote is not null;

    public EntityPath Path { get; }

    /// <summary>Where Send goes: the entity itself, or the parent topic for a subscription.</summary>
    public EntityPath SendTarget { get; }

    public string SendLabel => (IsScheduling ? "Schedule" : "Send") + (Path.Kind == EntityKind.Subscription ? $" to {SendTarget.Name}" : string.Empty);

    // ---- Send later ----

    /// <summary>"Send later": schedule the message instead of sending it now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SendLabel))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial bool IsScheduling { get; set; }

    /// <summary>When to enqueue it; see <see cref="ScheduleTime"/> for what's understood.</summary>
    [ObservableProperty]
    public partial string ScheduleText { get; set; } = "+10m";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScheduleError))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    public partial string? ScheduleError { get; set; }

    public bool HasScheduleError => IsScheduling && ScheduleError is not null;

    /// <summary>"Enqueued at 2026-11-30 14:05:00 (in 10 min)".</summary>
    [ObservableProperty]
    public partial string? SchedulePreview { get; set; }

    public static IReadOnlyList<string> ScheduleQuickPicks { get; } = ["+1m", "+15m", "+1h", "+1d", "tomorrow 09:00"];

    public static string ScheduleHelp => ScheduleTime.Help;

    /// <summary>The last send was scheduled, so "View scheduled" is offered.</summary>
    [ObservableProperty]
    public partial bool LastSendScheduled { get; set; }

    public bool CanShowScheduled => _showScheduled is not null;

    /// <summary>Raised after a message is sent or scheduled, so counts can be read again.</summary>
    public event EventHandler? Sent;

    partial void OnIsSchedulingChanged(bool value)
    {
        UpdateSchedule();
        OnPropertyChanged(nameof(HasScheduleError));
    }

    partial void OnScheduleTextChanged(string value) => UpdateSchedule();

    [RelayCommand]
    private void PickSchedule(string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            ScheduleText = text;
            IsScheduling = true;
        }
    }

    /// <summary>Re-reads the "Send later" box. Relative times count from now, so this runs again just before sending.</summary>
    public DateTimeOffset? UpdateSchedule()
    {
        if (!IsScheduling)
        {
            ScheduleError = null;
            SchedulePreview = null;
            return null;
        }

        var now = _time.GetUtcNow();
        if (ScheduleTime.TryParse(ScheduleText, now, _time.LocalTimeZone, out var at, out var error))
        {
            ScheduleError = null;
            SchedulePreview = $"Enqueued at {ScheduleTime.Format(at, _time.LocalTimeZone)} ({ScheduleTime.Relative(at, now)})"
                + (Path.Kind == EntityKind.Subscription ? $". It waits on {SendTarget.Name} until then." : ".");
            return at;
        }

        ScheduleError = error;
        SchedulePreview = null;
        return null;
    }

    /// <summary>Opens the send target's Scheduled tab.</summary>
    [RelayCommand]
    private void ShowScheduled() => _showScheduled?.Invoke(SendTarget);

    public string TestHint => Path.Kind == EntityKind.Subscription
        ? $"Tests whether a message sent to {SendTarget.Name} reaches this subscription. Nothing is sent until you press Send."
        : "Evaluated locally against every filter on the way. Nothing is sent until you press Send.";

    // ---- What sends here ----

    public IReadOnlyList<EntityLink> Inbound { get; }

    public bool HasInbound => Inbound.Count > 0;

    public string InboundEmptyText => Path.Kind == EntityKind.Subscription
        ? string.Empty
        : IsAddedByName
            ? "This key can't list the other entities, so what forwards here isn't known."
            : "Nothing forwards here. Messages arrive only when an app sends to it directly.";

    // ---- Where messages go ----

    public string OutboundTitle => Path.Kind == EntityKind.Topic ? $"Where messages go ({Cards.Count} subscriptions)" : "Where messages go";

    public IReadOnlyList<RouteCard> Cards { get; }

    private bool IsAddedByName => _graph.Find(Path)?.Settings?.AddedByName == true;

    public bool HasCards => Cards.Count > 0;

    public string CardsEmptyText => Path.Kind == EntityKind.Topic
        ? IsAddedByName
            ? "This key can't list the topic's subscriptions. Add the ones you use by name."
            : "This topic has no subscriptions, so messages sent here are dropped."
        : string.Empty;

    // ---- Test a message ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFieldsMode))]
    public partial bool IsJsonMode { get; set; }

    public bool IsFieldsMode => !IsJsonMode;

    [ObservableProperty]
    public partial string Subject { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CorrelationId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SessionId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ContentType { get; set; } = "application/json";

    public ObservableCollection<TestPropertyRow> Properties { get; } = [];

    [ObservableProperty]
    public partial string Json { get; set; } = """
        {
          "Subject": "",
          "ApplicationProperties": {
          }
        }
        """;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasJsonError))]
    public partial string? JsonError { get; set; }

    public bool HasJsonError => JsonError is not null;

    [ObservableProperty]
    public partial string Body { get; set; } = "{ }";

    // ---- MassTransit ----

    /// <summary>Send the body as a MassTransit message: the typed payload is wrapped in MassTransit's envelope.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlainBodyMode), nameof(BodyLabel))]
    public partial bool IsMassTransitMode { get; set; }

    public bool IsPlainBodyMode => !IsMassTransitMode;

    public string BodyLabel => IsMassTransitMode ? "Message (the payload; the envelope is added when sending)" : "Body";

    /// <summary>The message type URN, e.g. "urn:message:Sample.Contracts:OrderSubmitted".</summary>
    [ObservableProperty]
    public partial string MessageType { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMassTransitError))]
    public partial string? MassTransitError { get; set; }

    public bool HasMassTransitError => IsMassTransitMode && MassTransitError is not null;

    /// <summary>Set when the type's casing is only a guess from a lowercased entity name.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessageTypeWarning))]
    public partial string? MessageTypeWarning { get; set; }

    public bool HasMessageTypeWarning => IsMassTransitMode && MessageTypeWarning is not null;

    public ObservableCollection<MessageTypeSuggestion> TypeSuggestions { get; } = [];

    public bool HasTypeSuggestions => TypeSuggestions.Count > 0;

    [ObservableProperty]
    public partial MessageTypeSuggestion? SelectedTypeSuggestion { get; set; }

    /// <summary>A template that wasn't applied because the payload had been edited; offered with a button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTemplateOffer), nameof(TemplateOfferText))]
    public partial MessageTypeSuggestion? TemplateOffer { get; set; }

    public bool HasTemplateOffer => TemplateOffer is not null;

    public string TemplateOfferText => TemplateOffer is { } t ? $"Replace the payload with the {t.DisplayName} template ({t.SourceText})" : string.Empty;

    /// <summary>The envelope Send would produce; IDs and sentTime are new on each send.</summary>
    [ObservableProperty]
    public partial string EnvelopePreview { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EnvelopePreviewLabel))]
    public partial bool ShowEnvelopePreview { get; set; }

    public string EnvelopePreviewLabel => ShowEnvelopePreview ? "Hide envelope" : "Show envelope";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiscoverStatus))]
    public partial string? DiscoverStatus { get; set; }

    public bool HasDiscoverStatus => DiscoverStatus is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FindMessageTypesCommand), nameof(LoadContractsCommand))]
    public partial bool IsDiscovering { get; set; }

    public string? ContractsText => _catalog.ContractsPath is { } p ? $"Contracts: {System.IO.Path.GetFileName(p)}" : null;

    // ---- Result ----

    [ObservableProperty]
    public partial string ResultSummary { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NothingMatches { get; set; }

    [ObservableProperty]
    public partial bool HasUnknowns { get; set; }

    public ObservableCollection<LandingChip> Landings { get; } = [];

    /// <summary>For a subscription: whether its own rules take the message, and why.</summary>
    [ObservableProperty]
    public partial string? SelfOutcome { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSendStatus))]
    public partial string? SendStatus { get; set; }

    [ObservableProperty]
    public partial bool SendFailed { get; set; }

    public bool HasSendStatus => SendStatus is not null;

    public bool IsReadOnly => _profile?.IsReadOnly == true;

    public string? SendDisabledReason => IsReadOnly
        ? "Read-only profile: sending is turned off"
        : _messages is null ? "Connect to send" : null;

    partial void OnIsJsonModeChanged(bool value)
    {
        if (value)
        {
            // Carry what was typed into the JSON box so switching doesn't lose it.
            Json = ToJson(BuildFromFields());
        }

        Evaluate();
    }

    partial void OnSubjectChanged(string value) => Evaluate();

    partial void OnCorrelationIdChanged(string value) => Evaluate();

    partial void OnSessionIdChanged(string value) => Evaluate();

    partial void OnContentTypeChanged(string value) => Evaluate();

    partial void OnJsonChanged(string value) => Evaluate();

    partial void OnBodyChanged(string value) => UpdateMassTransit();

    partial void OnMessageTypeChanged(string value)
    {
        // Keep the picker in step with a typed or applied URN.
        var match = TypeSuggestions.FirstOrDefault(t => string.Equals(t.Urn, value?.Trim(), StringComparison.Ordinal));
        if (match != SelectedTypeSuggestion)
        {
            var wasSuspended = _suspend;
            _suspend = true;
            try
            {
                SelectedTypeSuggestion = match;
            }
            finally
            {
                _suspend = wasSuspended;
            }
        }

        UpdateMassTransit();
    }

    partial void OnIsMassTransitModeChanged(bool value)
    {
        // Filters can match on ContentType, so the test message shows what MassTransit sends.
        if (value && (string.IsNullOrWhiteSpace(ContentType) || ContentType == "application/json"))
        {
            ContentType = MassTransitEnvelope.ContentType;
        }
        else if (!value && ContentType == MassTransitEnvelope.ContentType)
        {
            ContentType = "application/json";
        }

        if (value && string.IsNullOrWhiteSpace(MessageType) && TypeSuggestions.FirstOrDefault() is { } first)
        {
            ApplyType(first.Urn, first.Template);
        }

        UpdateMassTransit();
    }

    partial void OnSelectedTypeSuggestionChanged(MessageTypeSuggestion? value)
    {
        if (value is not null && !_suspend)
        {
            ApplyType(value.Urn, value.Template, value);
        }
    }

    // ---- Saved templates ----

    /// <summary>Saved messages for this send target on this profile.</summary>
    public ObservableCollection<SendTemplate> Templates { get; } = [];

    public bool HasTemplates => Templates.Count > 0;

    public bool CanSaveTemplates => _templates is not null && _profile is not null;

    /// <summary>Completes once the saved templates are listed (tests await it).</summary>
    public Task TemplatesLoaded { get; private set; }

    /// <summary>Picking a template puts it in the send panel.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteTemplateCommand), nameof(ToggleDefaultTemplateCommand))]
    [NotifyPropertyChangedFor(nameof(DefaultButtonLabel), nameof(DefaultButtonGlyph), nameof(DefaultButtonTip))]
    public partial SendTemplate? SelectedTemplate { get; set; }

    public string DefaultButtonLabel => SelectedTemplate?.IsDefault == true ? "Unset default" : "Make default";

    /// <summary>A filled star when the selected template is the default.</summary>
    public string DefaultButtonGlyph => SelectedTemplate?.IsDefault == true ? "\u2605" : "\u2606";

    public string DefaultButtonTip => SelectedTemplate?.IsDefault == true
        ? "Unset default: the panel opens empty for this entity"
        : "Make default: this template loads by itself whenever the panel opens for this entity";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTemplateStatus))]
    public partial string? TemplateStatus { get; set; }

    public bool HasTemplateStatus => TemplateStatus is not null;

    partial void OnSelectedTemplateChanged(SendTemplate? value)
    {
        if (value is not null && !_suspend)
        {
            ApplySendTemplate(value);
            TemplateStatus = $"Loaded template \u201C{value.Name}\u201D.";
        }
    }

    private async Task LoadTemplatesAsync(string? select = null, bool applyDefault = false)
    {
        if (_templates is null || _profile is null)
        {
            return;
        }

        try
        {
            var list = await _templates.LoadAsync(_profile.Id, SendTarget.ToString()).ConfigureAwait(true);
            _suspend = true;
            try
            {
                Templates.Clear();
                foreach (var t in list)
                {
                    Templates.Add(t);
                }

                SelectedTemplate = select is null ? null : Templates.FirstOrDefault(t => string.Equals(t.Name, select, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                _suspend = false;
            }

            OnPropertyChanged(nameof(HasTemplates));

            // The default template fills a panel that opened empty; a message loaded into it meanwhile wins.
            if (applyDefault && !_panelLoaded && Templates.FirstOrDefault(t => t.IsDefault) is { } preset)
            {
                SelectedTemplate = preset;
                TemplateStatus = $"Loaded default template \u201C{preset.Name}\u201D.";
            }
        }
#pragma warning disable CA1031 // A broken template file shouldn't stop the send panel.
        catch (Exception ex)
        {
            TemplateStatus = $"Couldn't read saved templates: {ex.Message}";
        }
#pragma warning restore CA1031
    }

    /// <summary>Saves the send panel as a named template for this target.</summary>
    [RelayCommand]
    private async Task SaveTemplateAsync()
    {
        if (_templates is null || _profile is null || _dialogs is null)
        {
            return;
        }

        var suggested = SelectedTemplate?.Name
            ?? (IsMassTransitMode && MessageUrn.TryParse(MessageType, out var urn) ? urn.ShortName : null)
            ?? (string.IsNullOrWhiteSpace(Subject) ? null : Subject.Trim())
            ?? $"Template {Templates.Count + 1}";
        var name = await _dialogs.PromptAsync(
            "Save template",
            $"Saves this message for {SendTarget.Name} on {_profile.Name}. A template with the same name is replaced.",
            "Save",
            suggested).ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        var template = CaptureTemplate(name.Trim());

        // Saving over the default keeps it the default.
        if (Templates.Any(t => t.IsDefault && string.Equals(t.Name, template.Name, StringComparison.OrdinalIgnoreCase)))
        {
            template = template with { IsDefault = true };
        }

        await _templates.SaveAsync(_profile.Id, SendTarget.ToString(), template).ConfigureAwait(true);
        await LoadTemplatesAsync(template.Name).ConfigureAwait(true);
        TemplateStatus = $"Saved template \u201C{template.Name}\u201D.";
    }

    private bool CanDeleteTemplate() => SelectedTemplate is not null && _templates is not null;

    [RelayCommand(CanExecute = nameof(CanDeleteTemplate))]
    private async Task DeleteTemplateAsync()
    {
        if (SelectedTemplate is not { } template || _templates is null || _profile is null)
        {
            return;
        }

        if (_dialogs is not null && !await _dialogs.ConfirmAsync(
                "Delete template?",
                $"Deletes the saved template \u201C{template.Name}\u201D for {SendTarget.Name} on {_profile.Name}. Nothing is sent or changed in the namespace.",
                "Delete template").ConfigureAwait(true))
        {
            return;
        }

        await _templates.DeleteAsync(_profile.Id, SendTarget.ToString(), template.Name).ConfigureAwait(true);
        await LoadTemplatesAsync().ConfigureAwait(true);
        TemplateStatus = $"Deleted template \u201C{template.Name}\u201D.";
    }

    private bool CanToggleDefault() => SelectedTemplate is not null && _templates is not null;

    /// <summary>Makes the selected template load by itself when this panel opens, or stops it doing so.</summary>
    [RelayCommand(CanExecute = nameof(CanToggleDefault))]
    private async Task ToggleDefaultTemplateAsync()
    {
        if (SelectedTemplate is not { } template || _templates is null || _profile is null)
        {
            return;
        }

        var makeDefault = !template.IsDefault;
        await _templates.SetDefaultAsync(_profile.Id, SendTarget.ToString(), makeDefault ? template.Name : null).ConfigureAwait(true);
        await LoadTemplatesAsync(template.Name).ConfigureAwait(true);
        TemplateStatus = makeDefault
            ? $"\u201C{template.Name}\u201D now loads by itself when you open {SendTarget.Name}."
            : $"\u201C{template.Name}\u201D is no longer the default; the panel opens empty.";
    }

    /// <summary>The send panel as a template.</summary>
    public SendTemplate CaptureTemplate(string name) => new()
    {
        Name = name,
        IsJsonMode = IsJsonMode,
        Json = IsJsonMode ? Json : null,
        Subject = NullIfBlank(Subject),
        CorrelationId = NullIfBlank(CorrelationId),
        SessionId = NullIfBlank(SessionId),
        ContentType = NullIfBlank(ContentType),
        Properties = [.. Properties.Where(p => !string.IsNullOrWhiteSpace(p.Name)).Select(p => new TemplateProperty(p.Name.Trim(), p.Value))],
        IsMassTransit = IsMassTransitMode,
        MessageType = IsMassTransitMode ? NullIfBlank(MessageType) : null,
        Body = Body ?? string.Empty,
        SavedAt = _time.GetUtcNow(),
    };

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Puts a saved template back into the send panel.</summary>
    public void ApplySendTemplate(SendTemplate template)
    {
        ArgumentNullException.ThrowIfNull(template);
        _panelLoaded = true;
        var wasSuspended = _suspend;
        _suspend = true;
        try
        {
            IsMassTransitMode = template.IsMassTransit;
            IsJsonMode = template.IsJsonMode;
            Subject = template.Subject ?? string.Empty;
            CorrelationId = template.CorrelationId ?? string.Empty;
            SessionId = template.SessionId ?? string.Empty;
            ContentType = template.ContentType ?? string.Empty;
            Properties.Clear();
            foreach (var p in template.Properties)
            {
                Properties.Add(new TestPropertyRow { Name = p.Name, Value = p.Value });
            }

            if (Properties.Count == 0)
            {
                Properties.Add(new TestPropertyRow());
            }

            if (template.IsJsonMode)
            {
                Json = template.Json ?? string.Empty;
            }

            MessageType = template.MessageType ?? string.Empty;
            _lastTemplate = template.Body;
            Body = template.Body;
            TemplateOffer = null;
        }
        finally
        {
            _suspend = wasSuspended;
        }

        Evaluate();
        UpdateMassTransit();
    }

    /// <summary>
    /// "Edit and send" from a peeked message: the panel takes its body, system properties and application
    /// properties in plain mode, ready to change and send.
    /// </summary>
    public void LoadMessage(ServiceBusMessageView message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var properties = message.ApplicationProperties
            .Where(p => p.Key is not ("DeadLetterReason" or "DeadLetterErrorDescription"))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => new TemplateProperty(p.Key, MessageEditorViewModel.Format(p.Value)))
            .ToList();
        ApplySendTemplate(new SendTemplate
        {
            Name = string.Empty,
            Subject = message.Subject,
            CorrelationId = message.CorrelationId,
            SessionId = message.SessionId,
            ContentType = message.ContentType,
            Properties = properties,
            Body = MessagesViewModel.PrettyBody(message.Body),
        });
        _suspend = true;
        try
        {
            SelectedTemplate = null;
        }
        finally
        {
            _suspend = false;
        }

        // A message still waiting for its time keeps it, so a copy can be scheduled the same way.
        if (message.IsScheduledAt(_time.GetUtcNow()) && message.ScheduledEnqueueTime is { } at)
        {
            ScheduleText = ScheduleTime.ToInput(at, _time.LocalTimeZone);
            IsScheduling = true;
            TemplateStatus = $"Loaded scheduled message {message.SequenceNumber.ToString(CultureInfo.InvariantCulture)}. Change what you need, then schedule the copy. The original stays scheduled until you cancel it.";
            return;
        }

        TemplateStatus = $"Loaded message {message.SequenceNumber.ToString(CultureInfo.InvariantCulture)}. Change what you need, then send.";
    }

    [RelayCommand]
    private void UsePlainBody() => IsMassTransitMode = false;

    [RelayCommand]
    private void UseMassTransit() => IsMassTransitMode = true;

    [RelayCommand]
    private void ToggleEnvelopePreview() => ShowEnvelopePreview = !ShowEnvelopePreview;

    [RelayCommand]
    private void AcceptTemplateOffer()
    {
        if (TemplateOffer?.Template is { } template)
        {
            _lastTemplate = template;
            Body = template;
        }

        TemplateOffer = null;
    }

    /// <summary>
    /// Switches to MassTransit mode with a type and payload, e.g. from "Use as template" on a peeked message.
    /// </summary>
    public void ApplyTemplate(string messageType, string payload)
    {
        _panelLoaded = true;
        IsMassTransitMode = true;
        MessageType = messageType;
        _lastTemplate = payload;
        Body = payload;
        TemplateOffer = null;
    }

    /// <summary>Reloads the message type list from the catalog (after a peek or a contracts load).</summary>
    public void RefreshMessageTypes()
    {
        var selectedUrn = SelectedTypeSuggestion?.Urn;
        var suggestions = _catalog.Suggestions(Topology.TypesFor(SendTarget));
        var wasSuspended = _suspend;
        _suspend = true;
        try
        {
            TypeSuggestions.Clear();
            foreach (var s in suggestions)
            {
                TypeSuggestions.Add(s);
            }

            SelectedTypeSuggestion = TypeSuggestions.FirstOrDefault(t => string.Equals(t.Urn, selectedUrn ?? MessageType, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suspend = wasSuspended;
        }

        OnPropertyChanged(nameof(HasTypeSuggestions));
        OnPropertyChanged(nameof(ContractsText));

        // A peeked message or the contracts DLL may now know the real casing of a guessed type.
        if (MessageType.Length > 0 && !_catalog.IsCaseConfirmed(MessageType) && _catalog.Resolve(MessageType) is var resolved && resolved != MessageType.Trim())
        {
            MessageType = resolved;
        }

        // A template may have arrived for the type in use; apply it if the payload is still untouched.
        if (MessageType.Length > 0 && _catalog.TemplateFor(MessageType) is { } template && IsUntouchedPayload())
        {
            _lastTemplate = template;
            Body = template;
        }
    }

    private bool CanDiscover() => !IsDiscovering;

    /// <summary>
    /// Peeks the places this entity's messages end up (subscriptions, receive endpoints, their dead letters and
    /// error queues) and records the MassTransit message types found, with their payloads as templates.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private async Task FindMessageTypesAsync(CancellationToken cancellationToken)
    {
        if (_messages is null)
        {
            DiscoverStatus = "Connect to look for message types in peeked messages.";
            return;
        }

        IsDiscovering = true;
        DiscoverStatus = "Peeking messages…";
        var before = _catalog.PeekedCount;
        int peeked = 0, envelopes = 0, failed = 0;
        try
        {
            foreach (var (path, subQueue) in DiscoveryTargets().Take(MaxDiscoveryTargets))
            {
                try
                {
                    var page = await _messages.PeekAsync(path, subQueue, null, DiscoveryPageSize, cancellationToken).ConfigureAwait(true);
                    peeked += page.Count;
                    envelopes += _catalog.Record(path, page);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
#pragma warning disable CA1031 // One unreadable entity shouldn't stop the search.
                catch (Exception)
                {
                    failed++;
                }
#pragma warning restore CA1031
            }

            var added = _catalog.PeekedCount - before;
            DiscoverStatus = envelopes == 0
                ? $"No MassTransit messages in the {peeked:N0} {(peeked == 1 ? "message" : "messages")} peeked."
                : $"Read {envelopes:N0} MassTransit {(envelopes == 1 ? "message" : "messages")}; {(added == 0 ? "no new types" : $"{added} new {(added == 1 ? "type" : "types")}")}.";
            if (failed > 0)
            {
                DiscoverStatus += $" {failed} {(failed == 1 ? "entity" : "entities")} couldn't be peeked.";
            }

            RefreshMessageTypes();
        }
        catch (OperationCanceledException)
        {
            DiscoverStatus = "Cancelled.";
        }
        finally
        {
            IsDiscovering = false;
        }
    }

    /// <summary>Reads a contracts DLL as metadata (its code never runs) and adds its message types with JSON skeletons.</summary>
    [RelayCommand(CanExecute = nameof(CanDiscover))]
    private async Task LoadContractsAsync()
    {
        if (_dialogs is null || await _dialogs.PickFileAsync("Choose a contracts DLL", "Assemblies", "*.dll").ConfigureAwait(true) is not { } file)
        {
            return;
        }

        await LoadContractsFromAsync(file).ConfigureAwait(true);
    }

    /// <summary>Loads contracts from a known path (the command picks one first).</summary>
    public async Task LoadContractsFromAsync(string file)
    {
        IsDiscovering = true;
        DiscoverStatus = "Reading contracts…";
        try
        {
            var result = await Task.Run(() => ContractsInspector.Inspect(file, _time.GetUtcNow())).ConfigureAwait(true);
            _catalog.SetContracts(result);
            DiscoverStatus = $"Found {result.Types.Count} message {(result.Types.Count == 1 ? "type" : "types")} in {System.IO.Path.GetFileName(file)}."
                + (result.Warnings.Count > 0 ? " " + string.Join(" ", result.Warnings) : string.Empty);
            RefreshMessageTypes();
        }
#pragma warning disable CA1031 // Show any load failure inline.
        catch (Exception ex)
        {
            DiscoverStatus = $"Couldn't read {System.IO.Path.GetFileName(file)}. {ex.Message}";
        }
#pragma warning restore CA1031
        finally
        {
            IsDiscovering = false;
        }
    }

    private const int MaxDiscoveryTargets = 16;

    private const int DiscoveryPageSize = 25;

    /// <summary>Where messages sent here can be peeked: subscriptions, endpoint queues, dead letters, error queues.</summary>
    internal IEnumerable<(EntityPath Path, SubQueue SubQueue)> DiscoveryTargets()
    {
        var seen = new HashSet<(EntityPath, SubQueue)>();
        var list = new List<(EntityPath, SubQueue)>();

        void Holder(EntityPath path)
        {
            var settings = _graph.Find(path)?.Settings as ReceivableSettings;
            if (settings is null)
            {
                return;
            }

            if (EntitySettings.NormalizeForwardTarget(settings.ForwardTo) is null && seen.Add((path, SubQueue.None)))
            {
                list.Add((path, SubQueue.None));
            }

            if (EntitySettings.NormalizeForwardTarget(settings.ForwardDeadLetteredMessagesTo) is null && seen.Add((path, SubQueue.DeadLetter)))
            {
                list.Add((path, SubQueue.DeadLetter));
            }

            if (path.Kind == EntityKind.Queue)
            {
                foreach (var side in Topology.SideQueuesOf(path.Name))
                {
                    Holder(EntityPath.Queue(side.Queue));
                }
            }
        }

        void Queue(string name)
        {
            Holder(EntityPath.Queue(name));
            if (Topology.SideQueue(name) is { } side)
            {
                Holder(EntityPath.Queue(side.Endpoint));
            }
        }

        if (SendTarget.Kind == EntityKind.Topic)
        {
            foreach (var sub in _graph.SubscriptionsOf(SendTarget.Name))
            {
                Holder(sub.Path);
                var chain = _graph.Follow(sub.Path);
                if (chain.End == ChainEnd.Holds && chain.Hops.Count > 0 && _graph.FindTopLevelPath(chain.Hops[^1]) is { Kind: EntityKind.Queue } q)
                {
                    Queue(q.Name);
                }
            }
        }
        else if (SendTarget.Kind == EntityKind.Queue)
        {
            Queue(SendTarget.Name);
        }

        return list;
    }

    private void ApplyType(string urn, string? template, MessageTypeSuggestion? suggestion = null)
    {
        MessageType = urn;
        TemplateOffer = null;
        if (template is null)
        {
            return;
        }

        if (IsUntouchedPayload())
        {
            _lastTemplate = template;
            Body = template;
        }
        else if (template != Body)
        {
            TemplateOffer = suggestion ?? TypeSuggestions.FirstOrDefault(t => t.Urn == urn && t.HasTemplate);
        }
    }

    private bool IsUntouchedPayload()
    {
        var body = (Body ?? string.Empty).Trim();
        return body.Length == 0 || body is "{ }" or "{}" || body == _lastTemplate?.Trim();
    }

    /// <summary>Validates the type and payload and refreshes the envelope preview.</summary>
    private void UpdateMassTransit()
    {
        if (_suspend)
        {
            return;
        }

        RescanPlaceholders();
        var body = PreviewBody;
        if (!IsMassTransitMode)
        {
            MassTransitError = null;
            MessageTypeWarning = null;
            EnvelopePreview = string.Empty;
            SendCommand.NotifyCanExecuteChanged();
            return;
        }

        // Until every placeholder has a value the payload can't be checked; the placeholder message says what's missing.
        MassTransitError = !MessageUrn.TryParse(MessageType, out _)
            ? "Choose a message type, or type its URN: urn:message:Namespace:TypeName."
            : PlaceholderError is not null ? null : MassTransitEnvelope.ValidatePayload(body);
        MessageTypeWarning = MassTransitError is null && !_catalog.IsCaseConfirmed(MessageType)
            ? "This type comes from a lowercase entity name (the emulator lowercases names), so its casing is a guess. MassTransit matches types case-sensitively: use Find types or a contracts DLL, or fix the casing."
            : null;
        OnPropertyChanged(nameof(HasMessageTypeWarning));
        EnvelopePreview = MassTransitError is null && PlaceholderError is null
            ? MassTransitEnvelope.Wrap(body, EnvelopeFor(_previewMessageId, _previewConversationId))
            : string.Empty;
        OnPropertyChanged(nameof(HasMassTransitError));
        SendCommand.NotifyCanExecuteChanged();
    }

    private EnvelopeOptions EnvelopeFor(Guid messageId, Guid conversationId) => new()
    {
        MessageType = MessageType.Trim(),
        Host = MassTransitEnvelope.HostFor(_profile),
        Destination = SendTarget,
        MessageId = messageId,
        ConversationId = conversationId,
        CorrelationId = string.IsNullOrWhiteSpace(CorrelationId) ? null : CorrelationId.Trim(),
        SentTime = _time.GetUtcNow(),
    };

    private void OnPropertyRowChanged(object? sender, PropertyChangedEventArgs e) => Evaluate();

    [RelayCommand]
    private void AddProperty() => Properties.Add(new TestPropertyRow());

    [RelayCommand]
    private void RemoveProperty(TestPropertyRow? row)
    {
        if (row is not null)
        {
            Properties.Remove(row);
        }
    }

    [RelayCommand]
    private void Open(EntityLink? link)
    {
        if (link is { IsMissing: false })
        {
            _navigate?.Invoke(link.Path);
        }
    }

    [RelayCommand]
    private void UseFields() => IsJsonMode = false;

    [RelayCommand]
    private void UseJson() => IsJsonMode = true;

    /// <summary>Builds the message from the active mode, or null when the JSON is unusable.</summary>
    public TestMessage? CurrentMessage() => CurrentMessage(PreviewValues());

    /// <summary>Builds the message with placeholders filled from <paramref name="values"/>.</summary>
    private TestMessage? CurrentMessage(IReadOnlyDictionary<string, string> values)
    {
        if (!IsJsonMode)
        {
            JsonError = null;
            return BuildFromFields(values);
        }

        var msg = TestMessage.FromJson(TemplatePlaceholders.Fill(Json, values), out var error);
        JsonError = error;
        return msg;
    }

    /// <summary>Re-runs the local route test. Cheap, so it runs on every edit.</summary>
    public void Evaluate()
    {
        if (_suspend)
        {
            return;
        }

        RescanPlaceholders();
        var message = CurrentMessage();
        Landings.Clear();
        if (message is null)
        {
            ResultSummary = "Fix the JSON to see where this message goes";
            NothingMatches = false;
            HasUnknowns = false;
            foreach (var card in Cards)
            {
                card.Outcome = null;
            }

            SendCommand.NotifyCanExecuteChanged();
            return;
        }

        var result = _graph.Test(SendTarget, message);
        foreach (var landing in result.Landings)
        {
            var route = string.Join(" → ", landing.Via.Skip(1).Select(v => v.Kind == EntityKind.Subscription ? v.Name : v.ToString()));
            Landings.Add(new LandingChip(Link(landing.Destination, landing.Problem ?? string.Empty), route, landing.IsLost));
        }

        ResultSummary = result.Summary;
        NothingMatches = result.LandsCount == 0;
        HasUnknowns = result.HasUnknowns;

        var byPath = result.Evaluations.GroupBy(e => e.Subscription).ToDictionary(g => g.Key, g => g.First());
        foreach (var card in Cards)
        {
            if (card.Entity.Path.Kind == EntityKind.Subscription && byPath.TryGetValue(card.Entity.Path, out var eval))
            {
                card.Outcome = eval.Outcome;
                card.OutcomeReason = eval.Outcome == FilterOutcome.Match && eval.MatchedRule is { } rule
                    ? $"Rule {rule}: {eval.Reason}"
                    : eval.Reason;
            }
            else
            {
                card.Outcome = null;
                card.OutcomeReason = null;
            }
        }

        SelfOutcome = Path.Kind == EntityKind.Subscription && byPath.TryGetValue(Path, out var self)
            ? self.Outcome switch
            {
                FilterOutcome.Match => $"Reaches this subscription. {self.Reason}.",
                FilterOutcome.Unknown => $"Might reach this subscription. {self.Reason}.",
                _ => $"Doesn't reach this subscription. {self.Reason}.",
            }
            : null;

        SendCommand.NotifyCanExecuteChanged();
    }

    private bool CanSend() => _messages is not null && !IsReadOnly && (!IsJsonMode || JsonError is null) && (!IsMassTransitMode || MassTransitError is null)
        && (!IsScheduling || ScheduleError is null) && PlaceholderError is null;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        RescanPlaceholders();
        if (PlaceholderError is not null)
        {
            SendStatus = PlaceholderError;
            SendFailed = true;
            return;
        }

        // Built-ins are new for each send; typed values are the same as the preview's.
        var values = Values(TemplatePlaceholders.BuiltInValues(_time.GetUtcNow(), _time.LocalTimeZone, Guid.NewGuid()));
        if (_messages is null || IsReadOnly || CurrentMessage(values) is not { } message || (IsMassTransitMode && MassTransitError is not null))
        {
            return;
        }

        var body = TemplatePlaceholders.Fill(Body, values);
        var outgoing = new OutgoingMessage(Encoding.UTF8.GetBytes(body))
        {
            Subject = message.Subject,
            CorrelationId = message.CorrelationId,
            SessionId = message.SessionId,
            MessageId = message.MessageId,
            ContentType = string.IsNullOrWhiteSpace(message.ContentType) ? null : message.ContentType,
            ApplicationProperties = message.Properties,
        };
        string? massTransitId = null;
        if (IsMassTransitMode)
        {
            var options = EnvelopeFor(Guid.NewGuid(), Guid.NewGuid()) with { CorrelationId = message.CorrelationId };
            outgoing = MassTransitEnvelope.ToOutgoing(body, options, outgoing);
            massTransitId = options.MessageId.ToString();
        }

        DateTimeOffset? scheduleAt = null;
        if (IsScheduling)
        {
            scheduleAt = UpdateSchedule();
            if (scheduleAt is null)
            {
                SendStatus = ScheduleError;
                SendFailed = true;
                return;
            }

            outgoing = outgoing with { ScheduledEnqueueTime = scheduleAt };
        }

        try
        {
            SendStatus = scheduleAt is null ? "Sending…" : "Scheduling…";
            SendFailed = false;
            LastSendScheduled = false;
            if (scheduleAt is { } when)
            {
                await ScheduleAsync(outgoing, body, when, massTransitId, cancellationToken).ConfigureAwait(true);
                return;
            }

            await _messages.SendAsync(SendTarget, [outgoing], cancellationToken).ConfigureAwait(true);
            var at = _time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            if (massTransitId is not null)
            {
                _catalog.RecordSent(SendTarget, MessageType.Trim(), body, _time.GetUtcNow());
                RefreshMessageTypes();
            }

            Sent?.Invoke(this, EventArgs.Empty);
            SendStatus = massTransitId is null
                ? $"Sent to {SendTarget} at {at}. {ResultSummary}."
                : $"Sent {MessageUrnShort()} to {SendTarget} at {at} as MassTransit message {massTransitId}. {ResultSummary}.";
        }
        catch (OperationCanceledException)
        {
            SendStatus = "Send cancelled.";
            SendFailed = true;
        }
#pragma warning disable CA1031 // Show any send failure inline.
        catch (Exception ex)
        {
            SendStatus = $"Send failed. {ErrorMessages.Describe(ex, _profile)}";
            SendFailed = true;
        }
#pragma warning restore CA1031
    }

    private async Task ScheduleAsync(OutgoingMessage outgoing, string body, DateTimeOffset when, string? massTransitId, CancellationToken cancellationToken)
    {
        var sequences = await _messages!.ScheduleAsync(SendTarget, [outgoing], when, cancellationToken).ConfigureAwait(true);
        var sequence = sequences[0];
        if (massTransitId is not null)
        {
            _catalog.RecordSent(SendTarget, MessageType.Trim(), body, _time.GetUtcNow());
            RefreshMessageTypes();
        }

        var logNote = string.Empty;
        if (_scheduledLog is not null && _profile is not null)
        {
            try
            {
                await _scheduledLog.AddAsync(_profile.Id, SendTarget.ToString(), new ScheduledEntry
                {
                    SequenceNumber = sequence,
                    EnqueueAt = when,
                    Subject = outgoing.Subject,
                    MessageId = massTransitId ?? outgoing.MessageId,
                    MessageType = massTransitId is null ? null : MessageType.Trim(),
                    BodyPreview = Preview(body),
                    ScheduledOn = _time.GetUtcNow(),
                }, cancellationToken).ConfigureAwait(true);
            }
#pragma warning disable CA1031 // The message is scheduled either way; only the local record failed.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logNote = $" (AZBStudio couldn't note it locally: {ex.Message})";
            }
#pragma warning restore CA1031
        }

        var what = massTransitId is null ? "Scheduled" : $"Scheduled {MessageUrnShort()}";
        SendStatus = $"{what} on {SendTarget} for {ScheduleTime.Format(when, _time.LocalTimeZone)} ({ScheduleTime.Relative(when, _time.GetUtcNow())}) as sequence {sequence.ToString(CultureInfo.InvariantCulture)}."
            + (SendTarget.Kind == EntityKind.Topic ? " Keep the sequence number to cancel it from elsewhere." : string.Empty) + logNote;
        LastSendScheduled = true;
        UpdateSchedule();
        Sent?.Invoke(this, EventArgs.Empty);
    }

    private static string Preview(string? body)
    {
        var text = (body ?? string.Empty).ReplaceLineEndings(" ").Trim();
        return text.Length > 120 ? text[..120] + "…" : text;
    }

    private string MessageUrnShort() => MessageUrn.TryParse(MessageType, out var urn) ? urn.ShortName : MessageType;

    /// <summary>Fills the test fields in one go (used by tests and by "copy from message" later).</summary>
    public void SetFields(string? subject, params (string Name, string Value)[] properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        _suspend = true;
        try
        {
            IsJsonMode = false;
            Subject = subject ?? string.Empty;
            Properties.Clear();
            foreach (var (name, value) in properties)
            {
                Properties.Add(new TestPropertyRow { Name = name, Value = value });
            }
        }
        finally
        {
            _suspend = false;
        }

        Evaluate();
    }

    /// <summary>The fields as a message; with <paramref name="values"/>, placeholders are filled in, otherwise kept as typed.</summary>
    private TestMessage BuildFromFields(IReadOnlyDictionary<string, string>? values = null)
    {
        string Fill(string s) => values is null ? s : TemplatePlaceholders.Fill(s, values);
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var row in Properties)
        {
            if (!string.IsNullOrWhiteSpace(row.Name))
            {
                props[row.Name.Trim()] = TestMessage.ParseValue(Fill(row.Value));
            }
        }

        string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : Fill(s);
        return new TestMessage
        {
            Subject = NullIfEmpty(Subject),
            CorrelationId = NullIfEmpty(CorrelationId),
            SessionId = NullIfEmpty(SessionId),
            ContentType = NullIfEmpty(ContentType),
            Properties = props,
        };
    }

    // ---- Placeholders ----

    /// <summary>One field per <c>{{name}}</c> in the panel (built-ins excluded), in the order they first appear.</summary>
    public ObservableCollection<PlaceholderField> PlaceholderFields { get; } = [];

    public bool HasPlaceholderFields => PlaceholderFields.Count > 0;

    /// <summary>Whether the panel has any token, built-ins included.</summary>
    [ObservableProperty]
    public partial bool HasPlaceholders { get; set; }

    /// <summary>The built-ins in use, e.g. "{{$guid}} and {{$now}} are filled in on each send."</summary>
    [ObservableProperty]
    public partial string? BuiltInsNote { get; set; }

    /// <summary>Why Send is off: values still to fill in, or an unknown built-in.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlaceholderError))]
    public partial string? PlaceholderError { get; set; }

    public bool HasPlaceholderError => PlaceholderError is not null;

    /// <summary>The body with placeholders filled in (built-ins as preview values), shown when the body has tokens.</summary>
    [ObservableProperty]
    public partial string ResolvedBody { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool BodyHasPlaceholders { get; set; }

    public static string PlaceholderHelp =>
        "Type {{name}} anywhere in the body, subject, IDs or property values, or {{name:default}} to give it a default. "
        + "Each name gets a box here. Built-ins fill themselves on each send: " + string.Join(", ", TemplatePlaceholders.BuiltIns.Select(b => "{{" + b + "}}")) + ".";

    private string PreviewBody => TemplatePlaceholders.Fill(Body, PreviewValues());

    private Dictionary<string, string> PreviewValues() =>
        Values(TemplatePlaceholders.BuiltInValues(_time.GetUtcNow(), _time.LocalTimeZone, _previewGuid));

    /// <summary>The typed values on top of the built-ins. An empty box with a default sends the default.</summary>
    private Dictionary<string, string> Values(Dictionary<string, string> builtIns)
    {
        foreach (var field in PlaceholderFields)
        {
            if (!field.IsMissing)
            {
                builtIns[field.Name] = field.Value.Length == 0 ? field.Default ?? string.Empty : field.Value;
            }
        }

        return builtIns;
    }

    /// <summary>The texts that are sent, in the active mode.</summary>
    private IEnumerable<string?> PlaceholderTexts()
    {
        yield return Body;
        if (IsJsonMode)
        {
            yield return Json;
            yield break;
        }

        yield return Subject;
        yield return CorrelationId;
        yield return SessionId;
        yield return ContentType;
        foreach (var row in Properties)
        {
            yield return row.Value;
        }
    }

    /// <summary>Brings the placeholder boxes in step with the tokens now in the panel, keeping typed values.</summary>
    private void RescanPlaceholders()
    {
        var found = TemplatePlaceholders.Find(PlaceholderTexts());
        var typed = found.Where(p => !p.IsBuiltIn).ToList();
        if (!typed.Select(p => p.Name).SequenceEqual(PlaceholderFields.Select(f => f.Name), StringComparer.Ordinal))
        {
            foreach (var field in PlaceholderFields)
            {
                field.PropertyChanged -= OnPlaceholderValueChanged;
            }

            PlaceholderFields.Clear();
            foreach (var p in typed)
            {
                var field = new PlaceholderField(p.Name, p.Default, _placeholderValues.TryGetValue(p.Name, out var v) ? v : p.Default ?? string.Empty);
                field.PropertyChanged += OnPlaceholderValueChanged;
                PlaceholderFields.Add(field);
            }

            OnPropertyChanged(nameof(HasPlaceholderFields));
        }
        else
        {
            for (var i = 0; i < typed.Count; i++)
            {
                PlaceholderFields[i].Default = typed[i].Default;
            }
        }

        HasPlaceholders = found.Count > 0;
        var builtIns = found.Where(p => p.IsBuiltIn).Select(p => p.Name).ToList();
        var known = builtIns.Where(TemplatePlaceholders.IsKnownBuiltIn).Select(b => "{{" + b + "}}").ToList();
        BuiltInsNote = known.Count == 0 ? null : $"{string.Join(", ", known)} {(known.Count == 1 ? "is" : "are")} filled in on each send.";

        var unknown = builtIns.Where(b => !TemplatePlaceholders.IsKnownBuiltIn(b)).ToList();
        var missing = PlaceholderFields.Where(f => f.IsMissing).Select(f => f.Name).ToList();
        PlaceholderError = unknown.Count > 0
            ? $"Unknown built-in {string.Join(", ", unknown.Select(b => "{{" + b + "}}"))}. Built-ins are {string.Join(", ", TemplatePlaceholders.BuiltIns)}."
            : missing.Count > 0
                ? $"Fill in {string.Join(", ", missing)} to send."
                : null;

        BodyHasPlaceholders = TemplatePlaceholders.Find([Body]).Count > 0;
        ResolvedBody = BodyHasPlaceholders ? PreviewBody : string.Empty;
        SendCommand.NotifyCanExecuteChanged();
    }

    private void OnPlaceholderValueChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is PlaceholderField field && e.PropertyName == nameof(PlaceholderField.Value))
        {
            _placeholderValues[field.Name] = field.Value;
            Evaluate();
            UpdateMassTransit();
        }
    }

    internal static string ToJson(TestMessage message)
    {
        var root = new System.Text.Json.Nodes.JsonObject();
        if (message.Subject is not null) root[nameof(TestMessage.Subject)] = message.Subject;
        if (message.CorrelationId is not null) root[nameof(TestMessage.CorrelationId)] = message.CorrelationId;
        if (message.SessionId is not null) root[nameof(TestMessage.SessionId)] = message.SessionId;
        if (message.ContentType is not null) root[nameof(TestMessage.ContentType)] = message.ContentType;
        var props = new System.Text.Json.Nodes.JsonObject();
        foreach (var (k, v) in message.Properties)
        {
            props[k] = v switch
            {
                null => null,
                long l => l,
                double d => d,
                bool b => b,
                _ => v.ToString(),
            };
        }

        root["ApplicationProperties"] = props;
        return root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static EntityLink Link(EntityPath path, string note = "", bool missing = false) =>
        new(path, path.Kind == EntityKind.Subscription ? path.ToString().Replace("/subscriptions/", " / ", StringComparison.Ordinal) : path.Name, note, missing);

    private List<EntityLink> BuildInbound()
    {
        var list = new List<EntityLink>();
        if (Path.Kind == EntityKind.Subscription)
        {
            list.Add(Link(SendTarget, "every message sent to this topic is checked against the rules below"));
            foreach (var edge in _graph.Inbound(SendTarget.Name))
            {
                list.Add(Link(edge.Source, $"forwards to {SendTarget.Name}"));
            }

            return list;
        }

        foreach (var edge in _graph.Inbound(Path.Name))
        {
            var note = edge.Kind == EdgeKind.DeadLetter
                ? "forwards its dead letters here"
                : Topology.Consumer(edge.Source) is { Urn: { } urn }
                    ? $"delivers {urn.ShortName} (MassTransit subscription)"
                    : "forwards here";
            list.Add(Link(edge.Source, note));
        }

        return list;
    }

    private List<RouteCard> BuildCards()
    {
        switch (Path.Kind)
        {
            case EntityKind.Topic:
                return [.. _graph.Routes(Path.Name).Select(r => Card(r.Subscription, r.Rules, r.Forward, r.DeadLetter))];
            case EntityKind.Queue or EntityKind.Subscription:
                var rules = (_graph.Find(Path)?.Settings as SubscriptionSettings)?.Rules ?? [];
                return [Card(Path, Path.Kind == EntityKind.Subscription ? rules : [], _graph.Follow(Path), _graph.Follow(Path, EdgeKind.DeadLetter))];
            default:
                return [];
        }
    }

    private RouteCard Card(EntityPath path, IReadOnlyList<RuleSettings> rules, ForwardChain forward, ForwardChain deadLetter)
    {
        var ruleLines = rules.Select(r => new RouteRuleLine(
            r.Name,
            r.Filter.Kind switch
            {
                FilterKind.Sql => "SQL",
                FilterKind.Correlation => "Correlation",
                FilterKind.True => "All messages",
                _ => "Never",
            },
            r.Filter.Kind is FilterKind.Sql or FilterKind.Correlation ? r.Filter.Describe() : string.Empty,
            r.Action)).ToList();

        string? empty = null;
        if (path.Kind == EntityKind.Subscription && rules.Count == 0)
        {
            empty = _graph.Find(path)?.Settings?.AddedByName == true
                ? "This key can't read the subscription's rules or forwarding."
                : "No rules, so this subscription never receives messages.";
        }
        else if (forward.IsEmpty && path.Kind != EntityKind.Topic)
        {
            empty = path.Kind == EntityKind.Queue && Path == path
                ? IsAddedByName
                    ? "This key can't read the queue's settings, so whether it forwards isn't known."
                    : "Messages stay in this queue until they're received."
                : null;
        }

        return new RouteCard(Link(path), ruleLines, Hops(forward), Hops(deadLetter), empty, path == Path ? null : Topology.Describe(path));
    }

    private List<HopRow> Hops(ForwardChain chain)
    {
        var rows = new List<HopRow>();
        for (var i = 0; i < chain.Hops.Count; i++)
        {
            var name = chain.Hops[i];
            var last = i == chain.Hops.Count - 1;
            var target = _graph.FindTopLevelPath(name) ?? EntityPath.Queue(name);
            string? problem = !last ? null : chain.End switch
            {
                ChainEnd.Missing => "doesn't exist",
                ChainEnd.Loop => "loop: already visited",
                _ => null,
            };
            var note = target.Kind == EntityKind.Topic && last && problem is null ? "fans out to its subscriptions" : string.Empty;
            rows.Add(new HopRow(Link(target, note, chain.End == ChainEnd.Missing && last), i, problem));
        }

        if (chain.End == ChainEnd.TooManyHops && rows.Count > 0)
        {
            rows[^1] = rows[^1] with { Problem = $"more than {RoutingGraph.MaxHops} hops; Service Bus stops forwarding" };
        }

        return rows;
    }
}
