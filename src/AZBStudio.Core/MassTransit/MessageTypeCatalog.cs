using AZBStudio.Core.Entities;
using AZBStudio.Core.Messaging;

namespace AZBStudio.Core.MassTransit;

/// <summary>Where a message type was learned from, most reliable first.</summary>
public enum MessageTypeSource
{
    /// <summary>Read from the "messageType" of a peeked message (dead letters included).</summary>
    Peeked,

    /// <summary>Derived from a topic named "Namespace/TypeName".</summary>
    TopicName,

    /// <summary>Found in a contracts DLL.</summary>
    Contracts,
}

/// <summary>A message type offered in the send panel, with a payload template when one is known.</summary>
public sealed record MessageTypeSuggestion(string Urn, string DisplayName, MessageTypeSource Source, string SourceText, string? Template, bool IsCaseKnown = true)
{
    public bool HasTemplate => Template is not null;

    public override string ToString() => DisplayName;
}

/// <summary>
/// Message types known for one connection, from peeked messages, topic names and a contracts DLL.
/// Lives for the connection; peeks anywhere in the app feed it.
/// </summary>
public sealed class MessageTypeCatalog
{
    private readonly Dictionary<string, Peeked> _peeked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ContractType> _contracts = new(StringComparer.OrdinalIgnoreCase);
    private MassTransitTopology _topology = MassTransitTopology.Empty;

    /// <summary>Raised when types are added from any source.</summary>
    public event EventHandler? Changed;

    public MassTransitTopology Topology
    {
        get => _topology;
        set
        {
            _topology = value ?? MassTransitTopology.Empty;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The contracts DLL in use, if one was loaded.</summary>
    public string? ContractsPath { get; private set; }

    public int PeekedCount => _peeked.Count;

    /// <summary>Records the message types of peeked messages. Returns how many envelopes were read.</summary>
    public int Record(EntityPath source, IEnumerable<ServiceBusMessageView> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var read = 0;
        var changed = false;
        foreach (var m in messages)
        {
            if (MassTransitEnvelope.TryRead(m.Body, m.ContentType) is not { MessageType: { } type } envelope)
            {
                continue;
            }

            read++;
            var dead = m.DeadLetterReason is not null;
            if (!_peeked.TryGetValue(type, out var existing) || m.EnqueuedTime >= existing.Enqueued)
            {
                _peeked.Remove(type);
                _peeked[type] = new Peeked(envelope.Payload, source, m.EnqueuedTime, dead);
                changed = true;
            }
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return read;
    }

    /// <summary>Remembers a type and payload sent from AZBStudio, so the next send offers them with the casing typed.</summary>
    public void RecordSent(EntityPath target, string urn, string payload, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(urn);
        var key = urn.Trim();
        _peeked.Remove(key);
        _peeked[key] = new Peeked(payload, target, at, DeadLetter: false, Sent: true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Replaces the contracts DLL's types.</summary>
    public void SetContracts(ContractsScanResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _contracts.Clear();
        foreach (var type in result.Types)
        {
            _contracts[type.Urn.Value] = type;
        }

        ContractsPath = result.AssemblyPath;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The URN with its real casing when a peeked message or the contracts DLL has it, e.g. for a type guessed
    /// from a lowercased topic name. Returns <paramref name="urn"/> unchanged otherwise.
    /// </summary>
    public string Resolve(string urn)
    {
        ArgumentNullException.ThrowIfNull(urn);
        var key = urn.Trim();
        foreach (var known in _peeked.Keys.Concat(_contracts.Keys))
        {
            if (string.Equals(known, key, StringComparison.OrdinalIgnoreCase))
            {
                return known;
            }
        }

        return key;
    }

    /// <summary>True when the casing of a URN is confirmed by a peeked message or the contracts DLL, or has capitals.</summary>
    public bool IsCaseConfirmed(string urn) =>
        urn.Any(char.IsUpper) || _peeked.Keys.Concat(_contracts.Keys).Any(k => string.Equals(k, urn.Trim(), StringComparison.Ordinal));

    /// <summary>The template for a type: a peeked payload first, then the contracts skeleton.</summary>
    public string? TemplateFor(string urn) =>
        _peeked.TryGetValue(urn, out var p) ? p.Payload : _contracts.TryGetValue(urn, out var c) ? c.Template : null;

    /// <summary>
    /// Every known type, one entry each. <paramref name="preferred"/> (e.g. the type a topic carries) come first,
    /// then the rest by source reliability and name.
    /// </summary>
    public IReadOnlyList<MessageTypeSuggestion> Suggestions(IReadOnlyList<MessageUrn>? preferred = null)
    {
        var all = new Dictionary<string, MessageTypeSuggestion>(StringComparer.OrdinalIgnoreCase);

        void Add(MessageTypeSuggestion s)
        {
            if (all.TryGetValue(s.Urn, out var existing))
            {
                // Keep the most reliable source, but borrow a template from a weaker one, and the casing
                // from whichever knows it (a lowercased topic name doesn't).
                var best = existing.Source <= s.Source ? existing : s;
                var cased = existing.IsCaseKnown ? existing : s;
                all[s.Urn] = best with
                {
                    Urn = cased.Urn,
                    DisplayName = cased.IsCaseKnown ? cased.DisplayName : best.DisplayName,
                    IsCaseKnown = existing.IsCaseKnown || s.IsCaseKnown,
                    Template = best.Template ?? existing.Template ?? s.Template,
                };
            }
            else
            {
                all[s.Urn] = s;
            }
        }

        foreach (var (urn, p) in _peeked)
        {
            var where = p.Source.Kind == EntityKind.Subscription ? $"{p.Source.Topic} / {p.Source.Name}" : p.Source.Name;
            var text = p.Sent ? $"sent from here to {where}" : $"seen in {(p.DeadLetter ? "dead letters of " : string.Empty)}{where}";
            Add(new MessageTypeSuggestion(urn, Display(urn), MessageTypeSource.Peeked, text, p.Payload));
        }

        foreach (var topic in _topology.MessageTopics)
        {
            Add(new MessageTypeSuggestion(topic.Urn.Value, topic.Urn.FullName, MessageTypeSource.TopicName, $"from topic {topic.Topic.Name}", null, topic.Urn.IsCaseKnown));
        }

        foreach (var (urn, c) in _contracts)
        {
            Add(new MessageTypeSuggestion(urn, c.FullName.Replace('+', '.'), MessageTypeSource.Contracts, $"from {Path.GetFileName(ContractsPath)}", c.Template));
        }

        var first = (preferred ?? []).ToList();
        foreach (var urn in first.Where(u => !all.ContainsKey(u.Value)))
        {
            Add(new MessageTypeSuggestion(urn.Value, urn.FullName, MessageTypeSource.TopicName, "from routing", null, urn.IsCaseKnown));
        }

        int Rank(MessageTypeSuggestion s) => first.FindIndex(u => string.Equals(u.Value, s.Urn, StringComparison.OrdinalIgnoreCase)) is var i && i >= 0 ? i : int.MaxValue;

        return [.. all.Values
            .OrderBy(Rank)
            .ThenBy(s => s.Source)
            .ThenBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)];
    }

    private static string Display(string urn) => MessageUrn.TryParse(urn, out var parsed) ? parsed.FullName : urn;

    private sealed record Peeked(string Payload, EntityPath Source, DateTimeOffset Enqueued, bool DeadLetter, bool Sent = false);
}
