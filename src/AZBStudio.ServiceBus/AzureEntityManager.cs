using System.Runtime.CompilerServices;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using Azure;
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

    // TODO(M4): map settings JSON to Create*Options / *Properties.
    public Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Entity create lands in milestone M4.");

    public Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default) =>
        throw new NotImplementedException("Entity update lands in milestone M4.");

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
