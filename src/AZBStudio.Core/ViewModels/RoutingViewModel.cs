using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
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
    public RouteCard(EntityLink entity, IReadOnlyList<RouteRuleLine> rules, IReadOnlyList<HopRow> forward, IReadOnlyList<HopRow> deadLetter, string? emptyText)
    {
        Entity = entity;
        Rules = rules;
        Forward = forward;
        DeadLetter = deadLetter;
        EmptyText = emptyText;
    }

    public EntityLink Entity { get; }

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
    private bool _suspend;

    public RoutingViewModel(
        EntityPath path,
        RoutingGraph graph,
        IMessageService? messages = null,
        ConnectionProfile? profile = null,
        Action<EntityPath>? navigate = null,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        Path = path;
        _graph = graph;
        _messages = messages;
        _profile = profile;
        _navigate = navigate;
        _time = time ?? TimeProvider.System;

        SendTarget = path.Kind == EntityKind.Subscription ? EntityPath.TopicPath(path.Topic!) : path;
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
    }

    public EntityPath Path { get; }

    /// <summary>Where Send goes: the entity itself, or the parent topic for a subscription.</summary>
    public EntityPath SendTarget { get; }

    public string SendLabel => Path.Kind == EntityKind.Subscription ? $"Send to {SendTarget.Name}" : "Send";

    public string TestHint => Path.Kind == EntityKind.Subscription
        ? $"Tests whether a message sent to {SendTarget.Name} reaches this subscription. Nothing is sent until you press Send."
        : "Evaluated locally against every filter on the way. Nothing is sent until you press Send.";

    // ---- What sends here ----

    public IReadOnlyList<EntityLink> Inbound { get; }

    public bool HasInbound => Inbound.Count > 0;

    public string InboundEmptyText => Path.Kind == EntityKind.Subscription
        ? string.Empty
        : "Nothing forwards here. Messages arrive only when an app sends to it directly.";

    // ---- Where messages go ----

    public string OutboundTitle => Path.Kind == EntityKind.Topic ? $"Where messages go ({Cards.Count} subscriptions)" : "Where messages go";

    public IReadOnlyList<RouteCard> Cards { get; }

    public bool HasCards => Cards.Count > 0;

    public string CardsEmptyText => Path.Kind == EntityKind.Topic
        ? "This topic has no subscriptions, so messages sent here are dropped."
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
    public TestMessage? CurrentMessage()
    {
        if (!IsJsonMode)
        {
            JsonError = null;
            return BuildFromFields();
        }

        var msg = TestMessage.FromJson(Json, out var error);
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

    private bool CanSend() => _messages is not null && !IsReadOnly && (!IsJsonMode || JsonError is null);

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync(CancellationToken cancellationToken)
    {
        if (_messages is null || IsReadOnly || CurrentMessage() is not { } message)
        {
            return;
        }

        var outgoing = new OutgoingMessage(Encoding.UTF8.GetBytes(Body ?? string.Empty))
        {
            Subject = message.Subject,
            CorrelationId = message.CorrelationId,
            SessionId = message.SessionId,
            MessageId = message.MessageId,
            ContentType = string.IsNullOrWhiteSpace(message.ContentType) ? null : message.ContentType,
            ApplicationProperties = message.Properties,
        };

        try
        {
            SendStatus = "Sending…";
            SendFailed = false;
            await _messages.SendAsync(SendTarget, [outgoing], cancellationToken).ConfigureAwait(true);
            var at = _time.GetLocalNow().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            SendStatus = $"Sent to {SendTarget} at {at}. {ResultSummary}.";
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

    private TestMessage BuildFromFields()
    {
        var props = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var row in Properties)
        {
            if (!string.IsNullOrWhiteSpace(row.Name))
            {
                props[row.Name.Trim()] = TestMessage.ParseValue(row.Value);
            }
        }

        static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
        return new TestMessage
        {
            Subject = NullIfEmpty(Subject),
            CorrelationId = NullIfEmpty(CorrelationId),
            SessionId = NullIfEmpty(SessionId),
            ContentType = NullIfEmpty(ContentType),
            Properties = props,
        };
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
            list.Add(Link(edge.Source, edge.Kind == EdgeKind.DeadLetter ? "forwards its dead letters here" : "forwards here"));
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
            empty = "No rules, so this subscription never receives messages.";
        }
        else if (forward.IsEmpty && path.Kind != EntityKind.Topic)
        {
            empty = path.Kind == EntityKind.Queue && Path == path
                ? "Messages stay in this queue until they're received."
                : null;
        }

        return new RouteCard(Link(path), ruleLines, Hops(forward), Hops(deadLetter), empty);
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
