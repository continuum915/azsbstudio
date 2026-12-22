using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Entities;
using AZBStudio.Core.Services;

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
    private readonly TimeProvider _time;
    private int _failures;
    private int _throttles;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;
    private bool _denied;

    public RuntimeCountsLoader(
        Func<EntityPath, CancellationToken, Task<EntityRuntimeCounts>> fetch,
        int maxInFlight = 8,
        TimeSpan? debounce = null,
        TimeSpan? staleAfter = null,
        TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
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
    public Task ForceRefreshVisibleAsync(CancellationToken cancellationToken = default)
    {
        _denied = false; // The user asked, and a right or role may have been granted since.
        return LoadAsync(force: true, cancellationToken);
    }

    /// <summary>
    /// True while automatic refreshes are held back: for a while after throttling (longer each time), and until the
    /// next manual refresh once the namespace has refused counts to this key or account.
    /// </summary>
    internal bool IsHeldBack => _denied || _time.GetUtcNow() < _pausedUntil;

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
        if (!force && IsHeldBack)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var due = _visible
            .Where(r => !_inFlight.Contains(r) && (force || r.Counts is null || now - r.Counts.FetchedAt > _staleAfter))
            .ToList();
        await Task.WhenAll(due.Select(row => FetchOneAsync(row, requireVisible: true, cancellationToken, automatic: !force))).ConfigureAwait(true);
    }

    private async Task FetchOneAsync(EntityRowViewModel row, bool requireVisible, CancellationToken cancellationToken, bool automatic = false)
    {
        _inFlight.Add(row);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(true);
            try
            {
                if ((requireVisible && !_visible.Contains(row)) || (automatic && IsHeldBack))
                {
                    return;
                }

                // Back off a little after repeated failures.
                if (_failures > 3)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(5000, 250 * _failures)), cancellationToken).ConfigureAwait(true);
                }

                row.Counts = await _fetch(row.Path, cancellationToken).ConfigureAwait(true);
                _failures = 0;
                _throttles = 0;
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
            switch (ServiceErrors.Classify(ex))
            {
                case ServiceErrorKind.NotFound:
                    EntityNotFound?.Invoke(this, row.Path);
                    break;
                case ServiceErrorKind.AccessDenied:
                    _denied = true;
                    AppLog.Failure("Counts were refused, so they stop until the next manual refresh", ex);
                    break;
                case ServiceErrorKind.Throttled:
                    // Requests already in flight fail together, so only the first of them lengthens the pause.
                    if (_time.GetUtcNow() >= _pausedUntil)
                    {
                        var pause = TimeSpan.FromSeconds(Math.Min(300, 30 * Math.Pow(2, _throttles++)));
                        _pausedUntil = _time.GetUtcNow() + pause;
                        AppLog.Failure($"Counts were throttled, so they pause for {pause.TotalSeconds:0} s", ex);
                    }

                    break;
                default:
                    _failures++;
                    AppLog.Failure($"Counting {row.Path} failed", ex);
                    break;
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
}
