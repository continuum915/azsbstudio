using AZBStudio.Core.Entities;

namespace AZBStudio.Core.Services;

/// <summary>One entity's counts from a batch fetch, or why they couldn't be fetched.</summary>
public sealed record RuntimeCountsResult(EntityPath Path, EntityRuntimeCounts? Counts, Exception? Error);

/// <summary>Helpers for fetching counts for many entities.</summary>
public static class RuntimeCountsBatch
{
    /// <summary>How many single-entity count requests run at once.</summary>
    public const int DefaultParallelism = 8;

    /// <summary>Fetches each entity's counts with <paramref name="fetch"/>, <paramref name="parallelism"/> at a time.</summary>
    public static async Task<IReadOnlyList<RuntimeCountsResult>> EachAsync(
        Func<EntityPath, CancellationToken, Task<EntityRuntimeCounts>> fetch,
        IReadOnlyCollection<EntityPath> paths,
        int parallelism,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fetch);
        ArgumentNullException.ThrowIfNull(paths);
        using var gate = new SemaphoreSlim(parallelism);
        return await Task.WhenAll(paths.Select(async path =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return new RuntimeCountsResult(path, await fetch(path, cancellationToken).ConfigureAwait(false), null);
            }
#pragma warning disable CA1031 // One entity failing shouldn't stop the others.
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new RuntimeCountsResult(path, null, ex);
            }
#pragma warning restore CA1031
            finally
            {
                gate.Release();
            }
        })).ConfigureAwait(false);
    }

    /// <summary>Wraps a single-entity fetch as a batch fetch.</summary>
    public static Func<IReadOnlyCollection<EntityPath>, CancellationToken, Task<IReadOnlyList<RuntimeCountsResult>>> FromSingle(
        Func<EntityPath, CancellationToken, Task<EntityRuntimeCounts>> fetch,
        int parallelism = DefaultParallelism) =>
        (paths, cancellationToken) => EachAsync(fetch, paths, parallelism, cancellationToken);
}
