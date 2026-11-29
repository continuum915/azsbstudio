using System.Runtime.CompilerServices;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using Azure;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;

namespace AZBStudio.ServiceBus;

/// <summary>Thin wrapper over <see cref="ServiceBusAdministrationClient"/>. Also used for emulator 2.0+.</summary>
public sealed class AzureEntityManager(ServiceBusAdministrationClient admin) : IEntityManager
{
    public async IAsyncEnumerable<EntityDescriptor> ListQueuesAndTopicsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var queue in admin.GetQueuesAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(EntityPath.Queue(queue.Name), EntitySettingsMapper.ToSettings(queue).ToJson());
        }

        await foreach (var topic in admin.GetTopicsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(EntityPath.TopicPath(topic.Name), EntitySettingsMapper.ToSettings(topic).ToJson());
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(
        string topic,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Rules travel with their subscription, so routing and search work from the cache alone.
        await foreach (var sub in admin.GetSubscriptionsAsync(topic, cancellationToken).ConfigureAwait(false))
        {
            var rules = await GetRuleSettingsAsync(topic, sub.SubscriptionName, cancellationToken).ConfigureAwait(false);
            yield return new EntityDescriptor(
                EntityPath.SubscriptionPath(topic, sub.SubscriptionName),
                EntitySettingsMapper.ToSettings(sub, rules).ToJson());
        }
    }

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
        await foreach (var rule in admin.GetRulesAsync(topic, subscription, cancellationToken).ConfigureAwait(false))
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
                    (await admin.GetQueueAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value).ToJson()),
                EntityKind.Topic => new EntityDescriptor(path, EntitySettingsMapper.ToSettings(
                    (await admin.GetTopicAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value).ToJson()),
                EntityKind.Subscription => new EntityDescriptor(path, EntitySettingsMapper.ToSettings(
                    (await admin.GetSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value,
                    await GetRuleSettingsAsync(path.Topic!, path.Name, cancellationToken).ConfigureAwait(false)).ToJson()),
                EntityKind.Rule => new EntityDescriptor(path, System.Text.Json.JsonSerializer.Serialize(EntitySettingsMapper.ToSettings(
                    (await admin.GetRuleAsync(path.Topic, path.Subscription, path.Name, cancellationToken).ConfigureAwait(false)).Value))),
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
                    var r = (await admin.GetQueueRuntimePropertiesAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, r.ScheduledMessageCount, r.TransferDeadLetterMessageCount, now);
                }

            case EntityKind.Topic:
                {
                    var r = (await admin.GetTopicRuntimePropertiesAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(0, 0, r.ScheduledMessageCount, 0, now);
                }

            case EntityKind.Subscription:
                {
                    var r = (await admin.GetSubscriptionRuntimePropertiesAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    return new EntityRuntimeCounts(r.ActiveMessageCount, r.DeadLetterMessageCount, 0, r.TransferDeadLetterMessageCount, now);
                }

            default:
                throw new NotSupportedException($"{path.Kind} entities have no runtime counts.");
        }
    }

    public async Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var path = entity.Path;
        switch (entity.Settings)
        {
            case QueueSettings q when path.Kind == EntityKind.Queue:
                await admin.CreateQueueAsync(EntitySettingsMapper.ToCreateOptions(path.Name, q), cancellationToken).ConfigureAwait(false);
                break;
            case TopicSettings t when path.Kind == EntityKind.Topic:
                await admin.CreateTopicAsync(EntitySettingsMapper.ToCreateOptions(path.Name, t), cancellationToken).ConfigureAwait(false);
                break;
            case SubscriptionSettings s when path.Kind == EntityKind.Subscription:
                var options = EntitySettingsMapper.ToCreateOptions(path.Topic!, path.Name, s);
                if (s.Rules.Count == 0)
                {
                    // No rules means the subscription receives nothing, as the user asked: drop $Default.
                    await admin.CreateSubscriptionAsync(options, cancellationToken).ConfigureAwait(false);
                    await admin.DeleteRuleAsync(path.Topic, path.Name, "$Default", cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    await admin.CreateSubscriptionAsync(options, EntitySettingsMapper.ToCreateOptions(s.Rules[0]), cancellationToken).ConfigureAwait(false);
                    foreach (var rule in s.Rules.Skip(1))
                    {
                        await admin.CreateRuleAsync(path.Topic, path.Name, EntitySettingsMapper.ToCreateOptions(rule), cancellationToken).ConfigureAwait(false);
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
                    var current = (await admin.GetQueueAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, q);
                    await admin.UpdateQueueAsync(current, cancellationToken).ConfigureAwait(false);
                    break;
                }

            case TopicSettings t:
                {
                    var current = (await admin.GetTopicAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, t);
                    await admin.UpdateTopicAsync(current, cancellationToken).ConfigureAwait(false);
                    break;
                }

            case SubscriptionSettings s:
                {
                    var current = (await admin.GetSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value;
                    EntitySettingsMapper.Apply(current, s);
                    await admin.UpdateSubscriptionAsync(current, cancellationToken).ConfigureAwait(false);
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
                await admin.CreateRuleAsync(topic, subscription, EntitySettingsMapper.ToCreateOptions(rule), cancellationToken).ConfigureAwait(false);
            }
            else if (!Same(old, rule))
            {
                var props = (await admin.GetRuleAsync(topic, subscription, rule.Name, cancellationToken).ConfigureAwait(false)).Value;
                props.Filter = EntitySettingsMapper.ToSdkFilter(rule.Filter);
                props.Action = string.IsNullOrWhiteSpace(rule.Action) ? null : new SqlRuleAction(rule.Action);
                await admin.UpdateRuleAsync(topic, subscription, props, cancellationToken).ConfigureAwait(false);
            }
        }

        var keep = wanted.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in existing.Keys.Where(n => !keep.Contains(n)))
        {
            await admin.DeleteRuleAsync(topic, subscription, name, cancellationToken).ConfigureAwait(false);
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
                await admin.DeleteQueueAsync(path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Topic:
                await admin.DeleteTopicAsync(path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Subscription:
                await admin.DeleteSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false);
                break;
            case EntityKind.Rule:
                await admin.DeleteRuleAsync(path.Topic, path.Subscription, path.Name, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(path));
        }
    }
}
