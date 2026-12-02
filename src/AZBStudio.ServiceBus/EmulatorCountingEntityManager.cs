using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;
using Azure.Messaging.ServiceBus;

namespace AZBStudio.ServiceBus;

/// <summary>
/// The emulator answers runtime-properties calls but always reports zero messages. This wrapper
/// counts active, scheduled and dead-lettered messages by peeking instead, up to <see cref="MaxCounted"/>
/// each, which is cheap at emulator scale. A topic's scheduled messages can't be peeked, so topics keep
/// what the emulator reports. Everything else passes through.
/// </summary>
internal sealed class EmulatorCountingEntityManager(IEntityManager inner, ServiceBusClient client) : IEntityManager
{
    public const int MaxCounted = 5000;

    public IAsyncEnumerable<EntityDescriptor> ListQueuesAsync(CancellationToken cancellationToken = default) => inner.ListQueuesAsync(cancellationToken);

    public IAsyncEnumerable<EntityDescriptor> ListTopicsAsync(CancellationToken cancellationToken = default) => inner.ListTopicsAsync(cancellationToken);

    public IAsyncEnumerable<EntityDescriptor> ListSubscriptionsAsync(string topic, bool includeRules, CancellationToken cancellationToken = default) =>
        inner.ListSubscriptionsAsync(topic, includeRules, cancellationToken);

    public Task<IReadOnlyList<RuleSettings>> GetRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default) =>
        inner.GetRulesAsync(topic, subscription, cancellationToken);

    public IAsyncEnumerable<EntityDescriptor> ListRulesAsync(string topic, string subscription, CancellationToken cancellationToken = default) =>
        inner.ListRulesAsync(topic, subscription, cancellationToken);

    public Task<EntityDescriptor?> GetAsync(EntityPath path, CancellationToken cancellationToken = default) => inner.GetAsync(path, cancellationToken);

    public Task<EntityDescriptor> CreateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default) => inner.CreateAsync(entity, cancellationToken);

    public Task<EntityDescriptor> UpdateAsync(EntityDescriptor entity, CancellationToken cancellationToken = default) => inner.UpdateAsync(entity, cancellationToken);

    public Task DeleteAsync(EntityPath path, CancellationToken cancellationToken = default) => inner.DeleteAsync(path, cancellationToken);

    public async Task<EntityRuntimeCounts> GetRuntimeCountsAsync(EntityPath path, CancellationToken cancellationToken = default)
    {
        var reported = await inner.GetRuntimeCountsAsync(path, cancellationToken).ConfigureAwait(false);
        if (path.Kind is not (EntityKind.Queue or EntityKind.Subscription))
        {
            return reported;
        }

        var (all, scheduled) = await CountAsync(path, SubQueue.None, cancellationToken).ConfigureAwait(false);
        var (dead, _) = await CountAsync(path, SubQueue.DeadLetter, cancellationToken).ConfigureAwait(false);
        return reported with
        {
            Active = Math.Max(all - scheduled, reported.Active),
            DeadLetter = Math.Max(dead, reported.DeadLetter),
            Scheduled = Math.Max(scheduled, reported.Scheduled),
        };
    }

    /// <summary>Counts every message peeked, and how many of them are still waiting for their scheduled time.</summary>
    private async Task<(long All, long Scheduled)> CountAsync(EntityPath path, SubQueue subQueue, CancellationToken cancellationToken)
    {
        var options = new ServiceBusReceiverOptions { SubQueue = subQueue };
        var receiver = path.Kind == EntityKind.Queue
            ? client.CreateReceiver(path.Name, options)
            : client.CreateReceiver(path.Topic, path.Name, options);
        await using (receiver.ConfigureAwait(false))
        {
            long count = 0;
            long scheduled = 0;
            long? from = null;
            var now = DateTimeOffset.UtcNow;
            try
            {
                while (count < MaxCounted)
                {
                    var page = await receiver.PeekMessagesAsync(250, from, cancellationToken).ConfigureAwait(false);
                    if (page.Count == 0)
                    {
                        break;
                    }

                    count += page.Count;
                    // The emulator keeps the scheduled state after enqueueing, so the time decides.
                    scheduled += page.Count(m => m.State == ServiceBusMessageState.Scheduled && m.ScheduledEnqueueTime > now);
                    from = page[^1].SequenceNumber + 1;
                }
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("auto-forwarding", StringComparison.OrdinalIgnoreCase))
            {
                return (0, 0); // Forwarded on arrival, so nothing is held here.
            }

            return (count, scheduled);
        }
    }
}
