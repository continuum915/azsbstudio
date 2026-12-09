using AZBStudio.Core.Entities;

namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Fetches live message counts for rows that are on screen only: debounced while scrolling, at most
/// a few requests in flight, and refreshed when they go stale. Start it from the UI thread; results
/// are applied on the captured context.
/// </summary>
public sealed class RuntimeCountsLoader : IDisposable
{
    private readonly Func<EntityPath, CancellationToken, Task<EntityRuntimeCounts>> _fetch;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _staleAfter;
    private readonly SemaphoreSlim _gate;
    private readonly HashSet<EntityRowViewModel> _visible = [];
    private readonly HashSet<EntityRowViewModel> _inFlight = [];
    private CancellationTokenSource _debounceCts = new();
    private int _failures;

    public RuntimeCountsLoader(
        Func<EntityPath, CancellationToken, Task<EntityRuntimeCounts>> fetch,
        int maxInFlight = 8,
        TimeSpan? debounce = null,
        TimeSpan? staleAfter = null)
    {
        _fetch = fetch;
        _gate = new SemaphoreSlim(maxInFlight);
        _debounce = debounce ?? TimeSpan.FromMilliseconds(150);
        _staleAfter = staleAfter ?? TimeSpan.FromSeconds(20);
    }

    /// <summary>Raised when a count fetch says the entity no longer exists.</summary>
    public event EventHandler<EntityPath>? EntityNotFound;

    public int VisibleCount => _visible.Count;

    public void RowShown(EntityRowViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (row.HasCounts && !row.IsRemoved && _visible.Add(row))
        {
            Schedule();
        }
    }

    public void RowHidden(EntityRowViewModel row) => _visible.Remove(row);

    public void Clear()
    {
        _visible.Clear();
        _debounceCts.Cancel();
    }

    /// <summary>Re-fetches stale counts for every visible row (the background refresh).</summary>
    public Task RefreshVisibleAsync(CancellationToken cancellationToken = default) => LoadAsync(force: false, cancellationToken);

    /// <summary>Re-fetches counts for every visible row, however fresh (F5).</summary>
    public Task ForceRefreshVisibleAsync(CancellationToken cancellationToken = default) => LoadAsync(force: true, cancellationToken);

    /// <summary>
    /// Re-fetches counts for these rows now, on screen or not (an entity's refresh), under the same limit on
    /// requests in flight and the same back-off as the background refresh. Rows already being fetched are left to it.
    /// </summary>
    public Task RefreshAsync(IEnumerable<EntityRowViewModel> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var due = rows.Where(r => r.HasCounts && !r.IsRemoved && !_inFlight.Contains(r)).Distinct().ToList();
        return Task.WhenAll(due.Select(row => FetchOneAsync(row, requireVisible: false, cancellationToken)));
    }

    private void Schedule()
    {
        _debounceCts.Cancel();
        _debounceCts.Dispose();
        _debounceCts = new CancellationTokenSource();
        var token = _debounceCts.Token;
        _ = DebouncedAsync(token);
    }

    private async Task DebouncedAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_debounce, token).ConfigureAwait(true);
            await LoadAsync(force: false, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer scrolling.
        }
    }

    private async Task LoadAsync(bool force, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var due = _visible
            .Where(r => !_inFlight.Contains(r) && (force || r.Counts is null || now - r.Counts.FetchedAt > _staleAfter))
            .ToList();
        await Task.WhenAll(due.Select(row => FetchOneAsync(row, requireVisible: true, cancellationToken))).ConfigureAwait(true);
    }

    private async Task FetchOneAsync(EntityRowViewModel row, bool requireVisible, CancellationToken cancellationToken)
    {
        _inFlight.Add(row);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                if (requireVisible && !_visible.Contains(row))
                {
                    return;
                }

                // Back off a little after repeated failures (throttling).
                if (_failures > 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 250 * _failures)), cancellationToken).ConfigureAwait(true);
                }

                row.Counts = await _fetch(row.Path, cancellationToken).ConfigureAwait(true);
                _failures = 0;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
#pragma warning disable CA1031 // A failed count is retried on the next refresh.
        catch (Exception ex)
        {
            if (IsNotFound(ex))
            {
                EntityNotFound?.Invoke(this, row.Path);
            }
            else
            {
                _failures++;
            }
        }
#pragma warning restore CA1031
        finally
        {
            _inFlight.Remove(row);
        }
    }

    public void Dispose()
    {
        _debounceCts.Cancel();
        _debounceCts.Dispose();
        _gate.Dispose();
    }

    internal static bool IsNotFound(Exception ex) =>
        ex.Message.Contains("404", StringComparison.Ordinal)
        || ex.GetType().Name.Contains("NotFound", StringComparison.Ordinal)
        || ex.Message.Contains("could not be found", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("MessagingEntityNotFound", StringComparison.Ordinal);
}
