using AZBStudio.Core.Cache;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;

namespace AZBStudio.Core.Comparison;

/// <summary>
/// Reads a profile's namespace for a comparison. It lists afresh, over the app's own connection when that profile is the
/// connected one, and falls back to the saved list when the namespace can't be read. It never writes to the cache, so
/// the profile's "new" and "removed" marks are still there the next time it's opened.
/// </summary>
/// <param name="connected">The open connection for a profile, or null when it isn't the connected one.</param>
public sealed class NamespaceReader(
    IConnectionService connections, IEntityCache cache, Func<Guid, IProfileConnection?> connected, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public async Task<NamespaceSnapshot> ReadAsync(ConnectionProfile profile, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        IProfileConnection? own = null;
        var namespaceKnown = false;
        try
        {
            var connection = connected(profile.Id) ?? (own = await connections.ConnectAsync(profile, cancellationToken).ConfigureAwait(false));
            var info = await NamespaceInfoAsync(connection.Entities, cancellationToken).ConfigureAwait(false);
            namespaceKnown = info is not null;
            var listing = await EntitySyncService.ListAsync(connection.Entities, info?.IsBasic != true, progress, cancellationToken).ConfigureAwait(false);
            return new NamespaceSnapshot(profile, listing.Entities, _time.GetUtcNow())
            {
                UnreadTopics = listing.FailedTopics,
                Problem = listing.FailedTopics.Count == 0 ? null : UnreadText(profile, listing.FailedTopics),
            };
        }
#pragma warning disable CA1031 // Any failure to read is shown beside the result, or instead of it.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return await SavedAsync(profile, ex, namespaceKnown, cancellationToken).ConfigureAwait(false);
        }
#pragma warning restore CA1031
        finally
        {
            if (own is not null)
            {
                await own.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Not every key may read the namespace's properties; what matters is whether the listing works.</summary>
    private static async Task<NamespaceInfo?> NamespaceInfoAsync(IEntityManager entities, CancellationToken cancellationToken)
    {
        try
        {
            return await entities.GetNamespaceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ServiceErrors.Classify(ex) == ServiceErrorKind.AccessDenied)
        {
            return null;
        }
    }

    private async Task<NamespaceSnapshot> SavedAsync(ConnectionProfile profile, Exception error, bool namespaceKnown, CancellationToken cancellationToken)
    {
        var problem = $"Couldn't read {profile.Name}. {ErrorMessages.Describe(error, profile)}";
        var saved = (await cache.LoadAsync(profile.Id, cancellationToken).ConfigureAwait(false)).Where(e => !e.IsRemoved).ToList();
        if (saved.Count == 0)
        {
            return new NamespaceSnapshot(profile, [], _time.GetUtcNow()) { HasData = false, IsComplete = false, Problem = problem };
        }

        return new NamespaceSnapshot(profile, [.. saved.Select(e => e.Descriptor)], saved.Max(e => e.LastSeen))
        {
            IsSaved = true,
            Problem = problem,

            // A key that can't list has only what was added by name, on top of anything an earlier key had listed.
            IsComplete = !LimitedAccess.CanStillConnect(error, profile, namespaceKnown)
                && !saved.Any(e => e.Descriptor.Settings?.AddedByName == true),
        };
    }

    private static string UnreadText(ConnectionProfile profile, IReadOnlyList<string> topics) =>
        $"Couldn't read the subscriptions of {string.Join(", ", topics.Take(3))}"
        + (topics.Count > 3 ? $" and {topics.Count - 3} more" : string.Empty)
        + $" in {profile.Name}, so they're left out.";
}
