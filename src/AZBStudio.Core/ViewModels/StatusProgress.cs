namespace AZBStudio.Core.ViewModels;

/// <summary>
/// Progress that stops for good at <see cref="Finish"/>, so a late report can't replace the result shown after it.
/// The lock matters where there's no UI thread to put reports in order, since they then arrive on the thread pool.
/// </summary>
internal sealed class StatusProgress<T> : IProgress<T>
{
    private readonly Lock _lock = new();
    private readonly IProgress<T> _inner;
    private bool _finished;

    public StatusProgress(Action<T> show) => _inner = new Progress<T>(value =>
    {
        lock (_lock)
        {
            if (!_finished)
            {
                show(value);
            }
        }
    });

    public void Report(T value) => _inner.Report(value);

    /// <summary>Waits for a report being shown, then drops the rest.</summary>
    public void Finish()
    {
        lock (_lock)
        {
            _finished = true;
        }
    }
}
