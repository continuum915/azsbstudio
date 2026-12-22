using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AZBStudio.Core.Messaging;
using AZBStudio.Core.Routing;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>An application property in the resubmit editor.</summary>
public sealed partial class EditPropertyRow : ObservableObject
{
    [ObservableProperty]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Value { get; set; } = string.Empty;
}

/// <summary>
/// "Edit and resubmit": change one dead-lettered message (body, system and application properties) or several at
/// once (set or remove properties, replace the subject) before it goes back. The dialog is the confirmation, so it
/// names the target and the profile.
/// </summary>
public sealed partial class MessageEditorViewModel : ViewModelBase
{
    private readonly ServiceBusMessageView? _original;
    private readonly string _originalBody = string.Empty;

    /// <summary>Edits one message; every field starts with its current value.</summary>
    public MessageEditorViewModel(ServiceBusMessageView message, string target, string profileName, bool newMessageId)
    {
        ArgumentNullException.ThrowIfNull(message);
        _original = message;
        Count = 1;
        Target = target;
        ProfileName = profileName;
        NewMessageId = newMessageId;
        Subject = message.Subject ?? string.Empty;
        CorrelationId = message.CorrelationId ?? string.Empty;
        SessionId = message.SessionId ?? string.Empty;
        ContentType = message.ContentType ?? string.Empty;
        MessageId = message.MessageId ?? string.Empty;
        try
        {
            _originalBody = new UTF8Encoding(false, true).GetString(message.Body.Span);
            IsBodyEditable = true;
        }
        catch (DecoderFallbackException)
        {
            _originalBody = $"({message.Body.Length:N0} bytes of binary data; the body is sent unchanged)";
        }

        Body = IsBodyEditable ? MessagesViewModel.PrettyBody(message.Body) : _originalBody;
        _originalBody = Body;
        foreach (var (key, value) in message.ApplicationProperties.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (key is "DeadLetterReason" or "DeadLetterErrorDescription")
            {
                continue;
            }

            Properties.Add(new EditPropertyRow { Name = key, Value = Format(value) });
        }
    }

    /// <summary>Edits several messages: blank fields keep each message's own value.</summary>
    public MessageEditorViewModel(int count, string target, string profileName, bool newMessageId)
    {
        Count = count;
        Target = target;
        ProfileName = profileName;
        NewMessageId = newMessageId;
        Properties.Add(new EditPropertyRow());
    }

    public int Count { get; }

    public bool IsSingle => _original is not null;

    public bool IsBulk => !IsSingle;

    public string Target { get; }

    public string ProfileName { get; }

    /// <summary>Replaces the title, description and button when the editor serves another action (move or copy).</summary>
    public string? CustomTitle { get; init; }

    public string? CustomDescription { get; init; }

    public string? CustomConfirmLabel { get; init; }

    public string Title => CustomTitle ?? (IsSingle
        ? $"Edit and resubmit message {_original!.SequenceNumber.ToString(CultureInfo.InvariantCulture)}"
        : $"Edit and resubmit {Count} messages");

    public string Description => CustomDescription ?? (IsSingle
        ? $"Sends the edited copy to {Target} on {ProfileName}, then removes the original from the dead-letter queue."
        : $"Applies these changes to each copy, sends them to {Target} on {ProfileName}, then removes the originals from the dead-letter queue. Blank fields keep each message's own value.");

    public string ConfirmLabel => CustomConfirmLabel ?? (IsSingle ? "Resubmit" : $"Resubmit {Count}");

    public bool IsBodyEditable { get; }

    /// <summary>Placeholder for the text fields: in bulk, blank keeps each message's own value.</summary>
    public string FieldHint => IsBulk ? "Keep each message's own" : string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BodyWarning), nameof(HasBodyWarning))]
    public partial string Body { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Subject { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string CorrelationId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SessionId { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BodyWarning), nameof(HasBodyWarning))]
    public partial string ContentType { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string MessageId { get; set; } = string.Empty;

    /// <summary>Give each copy a new MessageId (on by default when the target has duplicate detection).</summary>
    [ObservableProperty]
    public partial bool NewMessageId { get; set; }

    public ObservableCollection<EditPropertyRow> Properties { get; } = [];

    /// <summary>Bulk only: property names to remove, separated by commas or spaces.</summary>
    [ObservableProperty]
    public partial string RemoveProperties { get; set; } = string.Empty;

    /// <summary>A warning, not a block: the body claims to be JSON but doesn't parse.</summary>
    public string? BodyWarning
    {
        get
        {
            if (!IsSingle || !IsBodyEditable || !ContentType.Contains("json", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(Body))
            {
                return null;
            }

            try
            {
                using var _ = JsonDocument.Parse(Body);
                return null;
            }
            catch (JsonException ex)
            {
                return $"The content type says JSON, but the body isn't valid JSON: {ex.Message}";
            }
        }
    }

    public bool HasBodyWarning => BodyWarning is not null;

    public bool Saved { get; private set; }

    [RelayCommand]
    private void AddProperty() => Properties.Add(new EditPropertyRow());

    [RelayCommand]
    private void RemoveProperty(EditPropertyRow? row)
    {
        if (row is not null)
        {
            Properties.Remove(row);
        }
    }

    /// <summary>Called by the dialog's confirm button.</summary>
    [RelayCommand]
    private void Save() => Saved = true;

    /// <summary>The changes to apply, compared with the original (single) or as typed (bulk).</summary>
    public MessageEdit Build()
    {
        if (_original is null)
        {
            static string? Blank(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            return new MessageEdit
            {
                Subject = Blank(Subject),
                CorrelationId = Blank(CorrelationId),
                SessionId = Blank(SessionId),
                ContentType = Blank(ContentType),
                NewMessageId = NewMessageId,
                SetProperties = Properties.Where(p => !string.IsNullOrWhiteSpace(p.Name))
                    .GroupBy(p => p.Name.Trim(), StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => TestMessage.ParseValue(g.Last().Value), StringComparer.Ordinal),
                RemoveProperties = [.. RemoveProperties.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal)],
            };
        }

        var o = _original;
        static string? Changed(string value, string? original) => value == (original ?? string.Empty) ? null : value;

        var set = new Dictionary<string, object?>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Properties.Where(p => !string.IsNullOrWhiteSpace(p.Name)))
        {
            var name = row.Name.Trim();
            kept.Add(name);
            if (o.ApplicationProperties.TryGetValue(name, out var before))
            {
                if (Format(before) != row.Value)
                {
                    set[name] = ConvertLike(before, row.Value);
                }
            }
            else
            {
                set[name] = TestMessage.ParseValue(row.Value);
            }
        }

        var removed = o.ApplicationProperties.Keys
            .Where(k => k is not ("DeadLetterReason" or "DeadLetterErrorDescription") && !kept.Contains(k))
            .ToList();

        return new MessageEdit
        {
            Body = IsBodyEditable && Body != _originalBody ? new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(Body)) : (ReadOnlyMemory<byte>?)null,
            Subject = Changed(Subject, o.Subject),
            CorrelationId = Changed(CorrelationId, o.CorrelationId),
            SessionId = Changed(SessionId, o.SessionId),
            ContentType = Changed(ContentType, o.ContentType),
            MessageId = NewMessageId ? null : Changed(MessageId, o.MessageId),
            NewMessageId = NewMessageId,
            SetProperties = set,
            RemoveProperties = removed,
        };
    }

    internal static string Format(object? value) => value switch
    {
        null => string.Empty,
        bool b => b ? "true" : "false",
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>Keeps an edited property's type: a string stays a string, a number stays a number when it parses.</summary>
    internal static object? ConvertLike(object? original, string text)
    {
        var inv = CultureInfo.InvariantCulture;
        return original switch
        {
            string => text,
            int when int.TryParse(text, NumberStyles.Integer, inv, out var i) => i,
            long when long.TryParse(text, NumberStyles.Integer, inv, out var l) => l,
            double when double.TryParse(text, NumberStyles.Float, inv, out var d) => d,
            bool when bool.TryParse(text, out var b) => b,
            Guid when Guid.TryParse(text, out var g) => g,
            DateTimeOffset when DateTimeOffset.TryParse(text, inv, DateTimeStyles.AssumeUniversal, out var t) => t,
            _ => TestMessage.ParseValue(text),
        };
    }
}
