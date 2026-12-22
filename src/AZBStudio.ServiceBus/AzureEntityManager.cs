using System.Runtime.CompilerServices;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Thin wrapper over <see cref="ServiceBusAdministrationClient"/>. Also used for emulator 2.0+.</summary>
public sealed class AzureEntityManager : IEntityManager
{
    private readonly ServiceBusAdministrationClient _admin;
    private readonly RequestPacer? _pacer;

    public AzureEntityManager(ServiceBusAdministrationClient admin)
        : this(admin, null)
    {
    }

    internal AzureEntityManager(ServiceBusAdministrationClient admin, RequestPacer? pacer)
    {
        _admin = admin;
        _pacer = pacer;
    }

    /// <summary>Subscription count listings in flight at once when counts are fetched in bulk.</summary>
    private const int BulkConcurrency = 16;

    /// <summary>Below this many entities, counts are fetched one by one rather than by listing every entity.</summary>
    private const int BulkThreshold = 8;

    public async Task<NamespaceInfo?> GetNamespaceAsync(CancellationToken cancellationToken = default)
    {
        var properties = (await _admin.GetNamespacePropertiesAsync(cancellationToken).ConfigureAwait(false)).Value;
        var tier = properties.MessagingSku.ToString() switch
        {
            "Basic" => NamespaceTier.Basic,
            "Standard" => NamespaceTier.Standard,
            "Premium" => NamespaceTier.Premium,
            _ => NamespaceTier.Unknown,
        };
        _pacer?.IsUnlimited = tier == NamespaceTier.Premium;
        return new NamespaceInfo(properties.Name, tier);
    }

    public async IAsyncEnumerable<EntityDescriptor> ListQueuesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var queue in _admin.GetQueuesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(EntityPath.Queue(queue.Name), EntitySettingsMapper.ToSettings(queue).ToJson());
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListTopicsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var topic in _admin.GetTopicsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(EntityPath.TopicPath(topic.Name), EntitySettingsMapper.ToSettings(topic).ToJson());
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(
        string topic,
        bool includeRules,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var sub in _admin.GetSubscriptionsAsync(topic, cancellationToken).ConfigureAwait(false))
        {
            var rules = includeRules
                ? await GetRulesAsync(topic, sub.SubscriptionName, cancellationToken).ConfigureAwait(false)
                : [];
            yield return new EntityDescriptor(
                EntityPath.SubscriptionPath(topic, sub.SubscriptionName),
                EntitySettingsMapper.ToSettings(sub, rules).ToJson());
        }
    }

    public Task<IReadOnlyList<RuleSettings>> GetRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default) =>
        GetRuleSettingsAsync(topic, subscription, cancellationToken);

    public async IAsyncEnumerable<EntityDescriptor> ListRulesAsync(
        string topic,
        string subscription,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        foreach (var rule in await GetRuleSettingsAsync(topic, subscription, cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(
                EntityPath.RulePath(topic, subscription, rule.Name),
                System.Text.Json.JsonSerializer.Serialize(rule));
        }
    }

    private async Task<IReadOnlyList<RuleSettings>> GetRuleSettingsAsync(string topic, string subscription, CancellationToken cancellationToken)
    {
        var rules = new List<RuleSettings>();
        await foreach (var rule in _admin.GetRulesAsync(topic, subscription, cancellationToken).ConfigureAwait(false))
        {
            rules.Add(EntitySettingsMapper.ToSettings(rule));
        }

        return rules;
    }

    public async Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        try
        {
            return path.Kind switch
            {
                EntityKind.Queue => new EntityDescriptor(path, EntitySettingsMapper.ToSettings(
                    (await _admin.GetQueueAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value).ToJson()),
                EntityKind.Topic => new EntityDescriptor(path, EntitySettingsMapper.ToSettings(
                    (await _admin.GetTopicAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value).ToJson()),
                EntityKind.Subscription => new EntityDescriptor(path, EntitySettingsMapper.ToSettings(
                    (await _admin.GetSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value,
                    await GetRuleSettingsAsync(path.Topic!, path.Name, cancellationToken).ConfigureAwait(false)).ToJson()),
                EntityKind.Rule => new EntityDescriptor(path, System.Text.Json.JsonSerializer.Serialize(EntitySettingsMapper.ToSettings(
                    (await _admin.GetRuleAsync(path.Topic, path.Subscription, path.Name, cancellationToken).ConfigureAwait(false)).Value))),
                _ => throw new ArgumentOutOfRangeException(nameof(path)),
            };
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
        catch (ServiceBusException ex) when (ex.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return null;
        }
    }

    public async Task<EntityRuntimeCounts> GetRuntimeCountsAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        switch (path.Kind)
        {
            case EntityKind.Queue:
                {
                    var r = (await _admin.GetQueueRuntimePropertiesAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, r.ScheduledMessageCount, r.TransferDeadLetterMessageCount, now);
                }

            case EntityKind.Topic:
                {
                    var r = (await _admin.GetTopicRuntimePropertiesAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(0, 0, r.ScheduledMessageCount, 0, now);
                }

            case EntityKind.Subscription:
                {
                    var r = (await _admin.GetSubscriptionRuntimePropertiesAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, 0, r.TransferDeadLetterMessageCount, now);
                }

            default:
                throw new NotSupportedException($"{path.Kind} entities have no runtime counts.");
        }
    }

    /// <summary>
    /// Lists runtime properties in pages of 100 (queues, topics, and each topic's subscriptions) instead of
    /// asking for every entity separately. Small batches still go one by one.
    /// </summary>
    public async Task<IReadOnlyList<RuntimeCountsResult>> GetRuntimeCountsAsync(IReadOnlyCollection<EntityPath> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count < BulkThreshold)
        {
            return await RuntimeCountsBatch.EachAsync(GetRuntimeCountsAsync, paths, RuntimeCountsBatch.DefaultParallelism, cancellationToken).ConfigureAwait(false);
        }

        var results = new System.Collections.Concurrent.ConcurrentDictionary<EntityPath, RuntimeCountsResult>();
        var tasks = new List<Task>();
        var queues = paths.Where(p => p.Kind == EntityKind.Queue).ToList();
        var topics = paths.Where(p => p.Kind == EntityKind.Topic).ToList();
        if (queues.Count > 0)
        {
            tasks.Add(CollectAsync(queues, ListQueueCountsAsync(cancellationToken), results));
        }

        if (topics.Count > 0)
        {
            tasks.Add(CollectAsync(topics, ListTopicCountsAsync(cancellationToken), results));
        }

        using var gate = new SemaphoreSlim(BulkConcurrency);
        foreach (var group in paths.Where(p => p.Kind == EntityKind.Subscription).GroupBy(p => p.Topic!, StringComparer.Ordinal))
        {
            var wanted = group.ToList();
            tasks.Add(Task.Run(async () =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await CollectAsync(wanted, ListSubscriptionCountsAsync(group.Key, cancellationToken), results).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }, cancellationToken));
        }

        foreach (var other in paths.Where(p => p.Kind is not (EntityKind.Queue or EntityKind.Topic or EntityKind.Subscription)))
        {
            results[other] = new RuntimeCountsResult(other, null, new NotSupportedException($"{other.Kind} entities have no runtime counts."));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return [.. paths.Select(p => results[p])];
    }

    /// <summary>Matches a listing against the wanted paths. A failed listing fails all of them; a missing entity is "not found".</summary>
    private static async Task CollectAsync(
        IReadOnlyList<EntityPath> wanted,
        IAsyncEnumerable<(EntityPath Path, EntityRuntimeCounts Counts)> listing,
        System.Collections.Concurrent.ConcurrentDictionary<EntityPath, RuntimeCountsResult> results)
    {
        try
        {
            var listed = new Dictionary<EntityPath, EntityRuntimeCounts>();
            await foreach (var (path, counts) in listing.ConfigureAwait(false))
            {
                listed[path] = counts;
            }

            foreach (var path in wanted)
            {
                results[path] = listed.TryGetValue(path, out var counts)
                    ? new RuntimeCountsResult(path, counts, null)
                    : new RuntimeCountsResult(path, null, new InvalidOperationException($"The messaging entity '{path}' could not be found."));
            }
        }
#pragma warning disable CA1031 // Reported per entity, like a single failed fetch.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var path in wanted)
            {
                results[path] = new RuntimeCountsResult(path, null, ex);
            }
        }
#pragma warning restore CA1031
    }

    private async IAsyncEnumerable<(EntityPath, EntityRuntimeCounts)> ListQueueCountsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var r in _admin.GetQueuesRuntimePropertiesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return (EntityPath.Queue(r.Name), new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, r.ScheduledMessageCount, r.TransferDeadLetterMessageCount, DateTimeOffset.UtcNow));
        }
    }

    private async IAsyncEnumerable<(EntityPath, EntityRuntimeCounts)> ListTopicCountsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var r in _admin.GetTopicsRuntimePropertiesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return (EntityPath.TopicPath(r.Name), new EntityRuntimeCounts(0, 0, r.ScheduledMessageCount, 0, DateTimeOffset.UtcNow));
        }
    }

    private async IAsyncEnumerable<(EntityPath, EntityRuntimeCounts)> ListSubscriptionCountsAsync(string topic, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var r in _admin.GetSubscriptionsRuntimePropertiesAsync(topic, cancellationToken).ConfigureAwait(false))
        {
            yield return (EntityPath.SubscriptionPath(topic, r.SubscriptionName), new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, 0, r.TransferDeadLetterMessageCount, DateTimeOffset.UtcNow));
        }
    }

    public async Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var path = entity.Path;
        switch (entity.Settings)
        {
            case QueueSettings q when path.Kind == EntityKind.Queue:
                await _admin.CreateQueueAsync(EntitySettingsMapper.ToCreateOptions(path.Name, q), cancellationToken).ConfigureAwait(false);
                break;
            case TopicSettings t when path.Kind == EntityKind.Topic:
                await _admin.CreateTopicAsync(EntitySettingsMapper.ToCreateOptions(path.Name, t), cancellationToken).ConfigureAwait(false);
                break;
            case SubscriptionSettings s when path.Kind == EntityKind.Subscription:
                var options = EntitySettingsMapper.ToCreateOptions(path.Topic!, path.Name, s);
                if (s.Rules.Count == 0)
                {
                    // No rules means the subscription receives nothing, as the user asked: drop $Default.
                    await _admin.CreateSubscriptionAsync(options, cancellationToken).ConfigureAwait(false);
                    await _admin.DeleteRuleAsync(path.Topic, path.Name, "$Default", cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await _admin.CreateSubscriptionAsync(options, EntitySettingsMapper.ToCreateOptions(s.Rules[0]), cancellationToken).ConfigureAwait(false);
                    foreach (var rule in s.Rules.Skip(1))
                    {
                        await _admin.CreateRuleAsync(path.Topic, path.Name, EntitySettingsMapper.ToCreateOptions(rule), cancellationToken).ConfigureAwait(false);
                    }
                }

                break;
            default:
                throw new ArgumentException($"No settings to create {path}.", nameof(entity));
        }

        return await GetAsync(path, cancellationToken).ConfigureAwait(false) ?? entity;
    }

    public async Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var path = entity.Path;
        switch (entity.Settings)
        {
            case QueueSettings q:
                {
                    var current = (await _admin.GetQueueAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, q);
                    await _admin.UpdateQueueAsync(current, cancellationToken).ConfigureAwait(false);
                    break;
                }

            case TopicSettings t:
                {
                    var current = (await _admin.GetTopicAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, t);
                    await _admin.UpdateTopicAsync(current, cancellationToken).ConfigureAwait(false);
                    break;
                }

            case SubscriptionSettings s:
                {
                    var current = (await _admin.GetSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, s);
                    await _admin.UpdateSubscriptionAsync(current, cancellationToken).ConfigureAwait(false);
                    await SyncRulesAsync(path.Topic!, path.Name, s.Rules, cancellationToken).ConfigureAwait(false);
                    break;
                }

            default:
                throw new ArgumentException($"No settings to update {path}.", nameof(entity));
        }

        return await GetAsync(path, cancellationToken).ConfigureAwait(false) ?? entity;
    }

    /// <summary>Makes the subscription's rules match <paramref name="wanted"/>: adds first, then updates, then deletes.</summary>
    private async Task SyncRulesAsync(string topic, string subscription, IReadOnlyList<RuleSettings> wanted, CancellationToken cancellationToken)
    {
        var existing = (await GetRuleSettingsAsync(topic, subscription, cancellationToken).ConfigureAwait(false))
            .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var rule in wanted)
        {
            if (!existing.TryGetValue(rule.Name, out var old))
            {
                await _admin.CreateRuleAsync(topic, subscription, EntitySettingsMapper.ToCreateOptions(rule), cancellationToken).ConfigureAwait(false);
            }
            else if (!Same(old, rule))
            {
                var props = (await _admin.GetRuleAsync(topic, subscription, rule.Name, cancellationToken).ConfigureAwait(false)).Value;
                props.Filter = EntitySettingsMapper.ToSdkFilter(rule.Filter);
                props.Action = string.IsNullOrWhiteSpace(rule.Action) ? null : new SqlRuleAction(rule.Action);
                await _admin.UpdateRuleAsync(topic, subscription, props, cancellationToken).ConfigureAwait(false);
            }
        }

        var keep = wanted.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in existing.Keys.Where(n => !keep.Contains(n)))
        {
            await _admin.DeleteRuleAsync(topic, subscription, name, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool Same(RuleSettings a, RuleSettings b) =>
        a.Filter.Kind == b.Filter.Kind
        && a.Filter.Describe() == b.Filter.Describe()
        && string.Equals(a.Action?.Trim(), b.Action?.Trim(), StringComparison.Ordinal);

    public async Task DeleteAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        switch (path.Kind)
        {
            case EntityKind.Queue:
                await _admin.DeleteQueueAsync(path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Topic:
                await _admin.DeleteTopicAsync(path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Subscription:
                await _admin.DeleteSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Rule:
                await _admin.DeleteRuleAsync(path.Topic, path.Subscription, path.Name, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path));
        }
    }
}
