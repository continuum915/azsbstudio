using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Routing;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

public sealed record RuleKindOption(FilterKind Kind, string Label);

/// <summary>One rule being edited on a subscription.</summary>
public sealed partial class RuleEditorRow : ObservableObject
{
    public static IReadOnlyList<RuleKindOption> Kinds { get; } =
    [
        new(FilterKind.Sql, "SQL filter"),
        new(FilterKind.Correlation, "Correlation filter"),
        new(FilterKind.True, "All messages"),
        new(FilterKind.False, "No messages"),
    ];

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSql), nameof(IsCorrelation))]
    public partial RuleKindOption Kind { get; set; } = Kinds[0];

    public bool IsSql => Kind.Kind == FilterKind.Sql;

    public bool IsCorrelation => Kind.Kind == FilterKind.Correlation;

    [ObservableProperty]
    public partial string SqlExpression { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subject { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CorrelationId { get; set; } = string.Empty;

    /// <summary>Application properties, one "name = value" per line.</summary>
    [ObservableProperty]
    public partial string Properties { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Action { get; set; } = string.Empty;

    /// <summary>Feedback from the local parser: an error, or a note that it can't be checked here.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHint))]
    public partial string? Hint { get; set; }

    public bool HasHint => Hint is not null;

    public static RuleEditorRow From(RuleSettings rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        var c = rule.Filter.Correlation;
        return new RuleEditorRow
        {
            Name = rule.Name,
            Kind = Kinds.First(k => k.Kind == rule.Filter.Kind),
            SqlExpression = rule.Filter.SqlExpression ?? string.Empty,
            Subject = c?.Subject ?? string.Empty,
            CorrelationId = c?.CorrelationId ?? string.Empty,
            Properties = c is null ? string.Empty : string.Join(Environment.NewLine, c.Properties.Select(p => $"{p.Name} = {p.Value}")),
            Action = rule.Action ?? string.Empty,
            _original = rule,
        };
    }

    private RuleSettings? _original;

    public RuleSettings Build()
    {
        FilterSettings filter = Kind.Kind switch
        {
            FilterKind.Sql => FilterSettings.Sql(SqlExpression.Trim()),
            FilterKind.Correlation => new FilterSettings(FilterKind.Correlation)
            {
                Correlation = (_original?.Filter.Correlation ?? new CorrelationFilterSettings()) with
                {
                    Subject = NullIfBlank(Subject),
                    CorrelationId = NullIfBlank(CorrelationId),
                    Properties = ParseProperties(Properties, _original?.Filter.Correlation?.Properties),
                },
            },
            FilterKind.False => FilterSettings.False,
            _ => FilterSettings.True,
        };
        return new RuleSettings(Name.Trim(), filter, NullIfBlank(Action)?.Trim());
    }

    internal static List<CorrelationProperty> ParseProperties(string text, IReadOnlyList<CorrelationProperty>? original)
    {
        var list = new List<CorrelationProperty>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var name = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim().Trim('\'', '"');
            var type = original?.FirstOrDefault(p => p.Name == name)?.Type ?? "String";
            list.Add(new CorrelationProperty(name, value, type));
        }

        return list;
    }

    internal static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}

/// <summary>
/// Create or edit a queue, topic or subscription (with its rules). Checks names, forward targets
/// and SQL locally before anything is sent.
/// </summary>
public sealed partial class EntityEditorViewModel : ViewModelBase
{
    private static readonly Regex EntityName = new(@"^[A-Za-z0-9][A-Za-z0-9._\-/]*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));
    private static readonly Regex SubscriptionName = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    private readonly IEntityManager _entities;
    private readonly RoutingGraph _graph;
    private readonly EntitySettings? _original;

    /// <summary>Create a new entity of <paramref name="kind"/> (a subscription under <paramref name="topic"/>).</summary>
    public EntityEditorViewModel(IEntityManager entities, RoutingGraph graph, EntityKind kind, string? topic = null, NamespaceInfo? @namespace = null)
    {
        IsBasicTier = @namespace?.IsBasic == true;
        ArgumentNullException.ThrowIfNull(graph);
        _entities = entities;
        _graph = graph;
        Kind = kind;
        Topic = topic;
        IsNew = true;
        if (kind == EntityKind.Subscription)
        {
            Rules.Add(new RuleEditorRow { Name = "$Default", Kind = RuleEditorRow.Kinds[2] });
        }

        Hook();
        Validate();
    }

    /// <summary>Edit an existing entity's settings.</summary>
    public EntityEditorViewModel(IEntityManager entities, RoutingGraph graph, EntityDescriptor existing, NamespaceInfo? @namespace = null)
    {
        IsBasicTier = @namespace?.IsBasic == true;
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(existing);
        _entities = entities;
        _graph = graph;
        _original = existing.Settings;
        Kind = existing.Path.Kind;
        Topic = existing.Path.Topic;
        Name = existing.Path.Name;
        IsNew = false;
        if (existing.Settings is ReceivableSettings r)
        {
            MaxDeliveryCount = r.MaxDeliveryCount.ToString(CultureInfo.InvariantCulture);
            LockDuration = FormatDuration(r.LockDuration);
            ForwardTo = r.ForwardTo ?? string.Empty;
            ForwardDeadLetteredTo = r.ForwardDeadLetteredMessagesTo ?? string.Empty;
            RequiresSession = r.RequiresSession;
            DeadLetterOnExpiration = r.DeadLetteringOnMessageExpiration;
        }

        // Basic reports its fixed time to live, which can't be sent back.
        DefaultTimeToLive = IsBasicTier ? string.Empty : FormatDuration(existing.Settings?.DefaultMessageTimeToLive);
        RequiresDuplicateDetection = existing.Settings switch
        {
            QueueSettings q => q.RequiresDuplicateDetection,
            TopicSettings t => t.RequiresDuplicateDetection,
            _ => false,
        };
        foreach (var rule in (existing.Settings as SubscriptionSettings)?.Rules ?? [])
        {
            Rules.Add(RuleEditorRow.From(rule));
        }

        Hook();
        Validate();
    }

    public EntityKind Kind { get; }

    public string? Topic { get; }

    public bool IsNew { get; }

    /// <summary>The Basic tier refuses sessions, duplicate detection, forwarding and a default time to live.</summary>
    public bool IsBasicTier { get; }

    public bool HasFullTier => !IsBasicTier;

    public bool CanChooseSessions => IsNew && !IsBasicTier;

    public bool CanChooseDuplicateDetection => IsNew && !IsBasicTier;

    public bool IsQueue => Kind == EntityKind.Queue;

    public bool IsTopic => Kind == EntityKind.Topic;

    public bool IsSubscription => Kind == EntityKind.Subscription;

    public bool IsReceivable => Kind is EntityKind.Queue or EntityKind.Subscription;

    public bool HasDuplicateDetection => Kind is EntityKind.Queue or EntityKind.Topic;

    public string KindName => Kind switch
    {
        EntityKind.Queue => "queue",
        EntityKind.Topic => "topic",
        _ => "subscription",
    };

    public string Title => IsNew
        ? IsSubscription ? $"New subscription on {Topic}" : $"New {KindName}"
        : $"Edit {Path}";

    public EntityPath Path => Kind switch
    {
        EntityKind.Queue => EntityPath.Queue(Name.Trim()),
        EntityKind.Topic => EntityPath.TopicPath(Name.Trim()),
        _ => EntityPath.SubscriptionPath(Topic!, Name.Trim()),
    };

    /// <summary>Names of queues and topics, for the forward-to suggestions.</summary>
    public IReadOnlyList<string> ForwardTargets => _graph.TopLevelNames;

    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MaxDeliveryCount { get; set; } = "10";

    [ObservableProperty]
    public partial string LockDuration { get; set; } = "1m";

    [ObservableProperty]
    public partial string DefaultTimeToLive { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ForwardTo { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ForwardDeadLetteredTo { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool RequiresSession { get; set; }

    [ObservableProperty]
    public partial bool DeadLetterOnExpiration { get; set; }

    [ObservableProperty]
    public partial bool RequiresDuplicateDetection { get; set; }

    public ObservableCollection<RuleEditorRow> Rules { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial IReadOnlyList<string> Errors { get; set; } = [];

    public bool HasErrors => Errors.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWarnings))]
    public partial IReadOnlyList<string> Warnings { get; set; } = [];

    public bool HasWarnings => Warnings.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveError))]
    public partial string? SaveError { get; set; }

    public bool HasSaveError => SaveError is not null;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; set; }

    public bool Saved { get; private set; }

    /// <summary>The entity as the service returned it after saving.</summary>
    public EntityDescriptor? Result { get; private set; }

    public event EventHandler? CloseRequested;

    public string SaveLabel => IsNew ? $"Create {KindName}" : "Save changes";

    [RelayCommand]
    private void AddRule() => Rules.Add(new RuleEditorRow { Name = $"rule-{Rules.Count + 1}" });

    [RelayCommand]
    private void RemoveRule(RuleEditorRow? row)
    {
        if (row is not null)
        {
            Rules.Remove(row);
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private bool CanSave() => !HasErrors && !IsSaving;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        Validate();
        if (HasErrors)
        {
            return;
        }

        IsSaving = true;
        SaveError = null;
        try
        {
            var descriptor = EntityDescriptor.From(Path, Build());
            Result = IsNew
                ? await _entities.CreateAsync(descriptor, cancellationToken).ConfigureAwait(true)
                : await _entities.UpdateAsync(descriptor, cancellationToken).ConfigureAwait(true);
            Saved = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (OperationCanceledException)
        {
            SaveError = "Cancelled.";
        }
#pragma warning disable CA1031 // Show any service failure in the dialog.
        catch (Exception ex)
        {
            SaveError = ErrorMessages.Describe(ex, null);
        }
#pragma warning restore CA1031
        finally
        {
            IsSaving = false;
        }
    }

    /// <summary>Builds settings from the form, keeping any settings the form doesn't show.</summary>
    public EntitySettings Build()
    {
        var ttl = ParseDuration(DefaultTimeToLive);
        var lockDuration = ParseDuration(LockDuration);
        var maxDelivery = int.TryParse(MaxDeliveryCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 10;
        var forward = RuleEditorRow.NullIfBlank(ForwardTo)?.Trim();
        var dlq = RuleEditorRow.NullIfBlank(ForwardDeadLetteredTo)?.Trim();

        switch (Kind)
        {
            case EntityKind.Queue:
                var q = _original as QueueSettings ?? new QueueSettings();
                return q with
                {
                    DefaultMessageTimeToLive = ttl ?? (IsNew ? null : q.DefaultMessageTimeToLive),
                    LockDuration = lockDuration,
                    MaxDeliveryCount = maxDelivery,
                    ForwardTo = forward,
                    ForwardDeadLetteredMessagesTo = dlq,
                    RequiresSession = RequiresSession,
                    DeadLetteringOnMessageExpiration = DeadLetterOnExpiration,
                    RequiresDuplicateDetection = RequiresDuplicateDetection,
                    Status = null,
                };
            case EntityKind.Topic:
                var t = _original as TopicSettings ?? new TopicSettings();
                return t with
                {
                    DefaultMessageTimeToLive = ttl ?? (IsNew ? null : t.DefaultMessageTimeToLive),
                    RequiresDuplicateDetection = RequiresDuplicateDetection,
                    Status = null,
                };
            default:
                var s = _original as SubscriptionSettings ?? new SubscriptionSettings();
                return s with
                {
                    DefaultMessageTimeToLive = ttl ?? (IsNew ? null : s.DefaultMessageTimeToLive),
                    LockDuration = lockDuration,
                    MaxDeliveryCount = maxDelivery,
                    ForwardTo = forward,
                    ForwardDeadLetteredMessagesTo = dlq,
                    RequiresSession = RequiresSession,
                    DeadLetteringOnMessageExpiration = DeadLetterOnExpiration,
                    Rules = [.. Rules.Select(r => r.Build())],
                    Status = null,
                };
        }
    }

    /// <summary>Checks the form. Errors block saving; warnings don't.</summary>
    public void Validate()
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var name = Name.Trim();

        if (IsNew)
        {
            if (name.Length == 0)
            {
                errors.Add("Enter a name.");
            }
            else if (!(IsSubscription ? SubscriptionName : EntityName).IsMatch(name) || name.EndsWith('.') || name.EndsWith('/'))
            {
                errors.Add("Names use letters, digits, '.', '-' and '_'" + (IsSubscription ? "." : ", and '/' for folders."));
            }
            else if (name.Length > (IsSubscription ? 50 : 260))
            {
                errors.Add($"Names can be at most {(IsSubscription ? 50 : 260)} characters.");
            }
            else if (_graph.Find(Path) is not null || (!IsSubscription && _graph.Exists(name)))
            {
                errors.Add($"'{name}' already exists.");
            }
        }

        if (IsReceivable)
        {
            if (!int.TryParse(MaxDeliveryCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var max) || max < 1 || max > 2000)
            {
                errors.Add("Max delivery count must be a number from 1 to 2000.");
            }

            var lockDuration = ParseDuration(LockDuration);
            if (!string.IsNullOrWhiteSpace(LockDuration) && (lockDuration is null || lockDuration < TimeSpan.FromSeconds(5) || lockDuration > TimeSpan.FromMinutes(5)))
            {
                errors.Add("Lock duration must be between 5 seconds and 5 minutes (e.g. 30s, 1m).");
            }

            CheckTarget(ForwardTo, "Forward to", errors, warnings);
            CheckTarget(ForwardDeadLetteredTo, "Forward dead letters to", errors, warnings);
        }

        if (!string.IsNullOrWhiteSpace(DefaultTimeToLive) && ParseDuration(DefaultTimeToLive) is null)
        {
            errors.Add("Time to live must be a duration like 30s, 10m, 2h, 14d or PT1H.");
        }

        if (IsSubscription)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in Rules)
            {
                rule.Hint = null;
                if (string.IsNullOrWhiteSpace(rule.Name))
                {
                    errors.Add("Every rule needs a name.");
                }
                else if (!names.Add(rule.Name.Trim()))
                {
                    errors.Add($"There are two rules named '{rule.Name.Trim()}'.");
                }

                if (rule.IsSql)
                {
                    if (string.IsNullOrWhiteSpace(rule.SqlExpression))
                    {
                        errors.Add($"Rule '{rule.Name}' needs a SQL expression.");
                    }
                    else
                    {
                        try
                        {
                            SqlFilter.Parse(rule.SqlExpression);
                        }
                        catch (SqlFilterException ex)
                        {
                            rule.Hint = $"Can't check this locally: {ex.Message} Service Bus will validate it when you save.";
                        }
                    }
                }

                if (rule.IsCorrelation && string.IsNullOrWhiteSpace(rule.Subject) && string.IsNullOrWhiteSpace(rule.CorrelationId) && string.IsNullOrWhiteSpace(rule.Properties))
                {
                    errors.Add($"Rule '{rule.Name}' needs at least one correlation condition.");
                }

                if (!string.IsNullOrWhiteSpace(rule.Action))
                {
                    try
                    {
                        SqlFilter.ParseAction(rule.Action);
                    }
                    catch (SqlFilterException ex)
                    {
                        rule.Hint = $"Can't check this action locally: {ex.Message}";
                    }
                }
            }

            if (Rules.Count == 0)
            {
                warnings.Add("With no rules this subscription never receives messages.");
            }
            else if (Rules.All(r => r.Kind.Kind == FilterKind.False))
            {
                warnings.Add("Every rule is \"No messages\", so this subscription never receives anything.");
            }
        }

        Errors = errors;
        Warnings = warnings;
    }

    private void CheckTarget(string text, string label, List<string> errors, List<string> warnings)
    {
        var target = text.Trim();
        if (target.Length == 0)
        {
            return;
        }

        if (!IsSubscription && string.Equals(target, Name.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"{label}: a {KindName} can't forward to itself.");
        }
        else if (!_graph.Exists(target))
        {
            errors.Add($"{label}: '{target}' doesn't exist. Create it first.");
        }
        else if (label == "Forward to")
        {
            var chain = _graph.FollowFrom(target, IsSubscription ? null : Name.Trim());
            if (chain.End == ChainEnd.Loop)
            {
                warnings.Add($"Forwarding to '{target}' makes a loop: {string.Join(" → ", chain.Hops)}.");
            }
            else if (chain.End == ChainEnd.TooManyHops || chain.Hops.Count >= RoutingGraph.MaxHops)
            {
                warnings.Add($"The chain through '{target}' is {RoutingGraph.MaxHops} or more hops; Service Bus stops forwarding after {RoutingGraph.MaxHops}.");
            }
        }
    }

    private void Hook()
    {
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(Errors) or nameof(Warnings) or nameof(HasErrors) or nameof(HasWarnings)
                or nameof(SaveError) or nameof(HasSaveError) or nameof(IsSaving))
            {
                return;
            }

            Validate();
        };
        foreach (var row in Rules)
        {
            HookRule(row);
        }

        Rules.CollectionChanged += (_, e) =>
        {
            foreach (RuleEditorRow row in e.NewItems ?? Array.Empty<RuleEditorRow>())
            {
                HookRule(row);
            }

            Validate();
        };
    }

    private void HookRule(RuleEditorRow row) =>
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not (nameof(RuleEditorRow.Hint) or nameof(RuleEditorRow.HasHint)))
            {
                Validate();
            }
        };

    /// <summary>Parses 30s, 10m, 2h, 14d, 1.5h, hh:mm:ss or ISO 8601 (PT1H). Blank is null.</summary>
    public static TimeSpan? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var t = text.Trim();
        if (t.StartsWith('P') || t.StartsWith('p'))
        {
            try
            {
                return XmlConvert.ToTimeSpan(t.ToUpperInvariant());
            }
            catch (FormatException)
            {
                return null;
            }
        }

        var unit = char.ToLowerInvariant(t[^1]);
        if (unit is 's' or 'm' or 'h' or 'd' && double.TryParse(t[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            return unit switch
            {
                's' => TimeSpan.FromSeconds(n),
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                _ => TimeSpan.FromDays(n),
            };
        }

        return TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts) && ts > TimeSpan.Zero ? ts : null;
    }

    /// <summary>Compact form for the editor: 30s, 5m, 2h, 14d; blank for unset or "never".</summary>
    public static string FormatDuration(TimeSpan? value)
    {
        if (value is not { } v || v <= TimeSpan.Zero || v >= TimeSpan.FromDays(3650))
        {
            return string.Empty;
        }

        if (v.TotalDays >= 1 && v.TotalDays == Math.Floor(v.TotalDays)) return $"{v.TotalDays:0}d";
        if (v.TotalHours >= 1 && v.TotalHours == Math.Floor(v.TotalHours)) return $"{v.TotalHours:0}h";
        if (v.TotalMinutes >= 1 && v.TotalMinutes == Math.Floor(v.TotalMinutes)) return $"{v.TotalMinutes:0}m";
        return string.Create(CultureInfo.InvariantCulture, $"{v.TotalSeconds:0.###}s");
    }
}
