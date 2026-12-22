using System.Collections.Concurrent;

namespace AZBStudio.Tests.Fakes;

/// <summary>Runs a test on one thread that every await comes back to, as view models have in the app.</summary>
internal static class UiThread
{
    public static Task RunAsync(Func<Task> test) => Task.Factory.StartNew(() =>
    {
        using var context = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(context);
        context.Run(test());
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private sealed class PumpContext : SynchronizationContext, IDisposable
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _work = [];

        public override void Post(SendOrPostCallback d, object? state)
        {
            try
            {
                _work.Add((d, state));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Posted after the test ended.
            }
        }

        public void Run(Task test)
        {
            test.ContinueWith(_ => _work.CompleteAdding(), TaskScheduler.Default);
            foreach (var (callback, state) in _work.GetConsumingEnumerable())
            {
                callback(state);
            }

            test.GetAwaiter().GetResult();
        }

        public void Dispose() => _work.Dispose();
    }
}
