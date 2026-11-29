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
            yield return new EntityDescriptor(EntityPath.Queue(queue.Name), EntitySettingsSerializer.Serialize(queue));
        }

        await foreach (var topic in admin.GetTopicsAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(EntityPath.TopicPath(topic.Name), EntitySettingsSerializer.Serialize(topic));
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(
        string topic,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var sub in admin.GetSubscriptionsAsync(topic, cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(
                EntityPath.SubscriptionPath(topic, sub.SubscriptionName),
                EntitySettingsSerializer.Serialize(sub));
        }
    }

    public async IAsyncEnumerable<EntityDescriptor> ListRulesAsync(
        string topic,
        string subscription,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var rule in admin.GetRulesAsync(topic, subscription, cancellationToken).ConfigureAwait(false))
        {
            yield return new EntityDescriptor(
                EntityPath.RulePath(topic, subscription, rule.Name),
                EntitySettingsSerializer.Serialize(rule));
        }
    }

    public async Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        try
        {
            return path.Kind switch
            {
                EntityKind.Queue => new EntityDescriptor(path, EntitySettingsSerializer.Serialize(
                    (await admin.GetQueueAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value)),
                EntityKind.Topic => new EntityDescriptor(path, EntitySettingsSerializer.Serialize(
                    (await admin.GetTopicAsync(path.Name, cancellationToken).ConfigureAwait(false)).Value)),
                EntityKind.Subscription => new EntityDescriptor(path, EntitySettingsSerializer.Serialize(
                    (await admin.GetSubscriptionAsync(path.Topic, path.Name, cancellationToken).ConfigureAwait(false)).Value)),
                EntityKind.Rule => new EntityDescriptor(path, EntitySettingsSerializer.Serialize(
                    (await admin.GetRuleAsync(path.Topic, path.Subscription, path.Name, cancellationToken).ConfigureAwait(false)).Value)),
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
