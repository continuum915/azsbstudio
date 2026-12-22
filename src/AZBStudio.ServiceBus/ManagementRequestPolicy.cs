using System.Diagnostics;
using AZBStudio.Core.Diagnostics;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;

namespace AZBStudio.ServiceBus;

/// <summary>
/// Spaces out management requests. A Basic or Standard namespace has 1,000 credits a second for everything that uses it
/// and each management request costs 10, so an unpaced sync of a large namespace can spend the lot and get the
/// namespace's own applications throttled too. After a throttled answer every request waits, not just the refused one.
/// </summary>
internal sealed class RequestPacer(TimeProvider time)
{
    /// <summary>700 of the 1,000 credits, leaving the rest to the applications.</summary>
    public const int RequestsPerSecond = 70;

    /// <summary>This many can go at once after a quiet spell, so everyday clicks never wait.</summary>
    public const int Burst = 70;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1) / RequestsPerSecond;

    private readonly Lock _lock = new();
    private DateTimeOffset _next = DateTimeOffset.MinValue;
    private DateTimeOffset _pausedUntil = DateTimeOffset.MinValue;

    /// <summary>Premium has its own capacity and no credit limit, so only the pause applies there.</summary>
    public bool IsUnlimited { get; set; }

    /// <summary>Takes a place in the queue and says how long to wait for it.</summary>
    public TimeSpan Reserve()
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();
            var start = now;
            if (_pausedUntil > now)
            {
                start = _pausedUntil;
            }

            if (!IsUnlimited)
            {
                var earliest = start - (Interval * (Burst - 1));
                _next = (_next > earliest ? _next : earliest) + Interval;
                var slot = _next - Interval;
                start = slot > start ? slot : start;
            }

            return start - now;
        }
    }

    /// <summary>Holds every request back for <paramref name="delay"/>. The burst is spent, so they resume one by one.</summary>
    public void Pause(TimeSpan delay)
    {
        lock (_lock)
        {
            var until = time.GetUtcNow() + delay;
            if (until > _pausedUntil)
            {
                _pausedUntil = until;
                _next = _next > until ? _next : until;
            }
        }
    }
}

/// <summary>Paces each try of a management request, and logs the ones that fail or are slow (never their headers or content).</summary>
internal sealed class ManagementRequestPolicy(RequestPacer pacer, TimeProvider time) : HttpPipelinePolicy
{
    /// <summary>What the service asks for: "Please wait 2 seconds and try again".</summary>
    internal static readonly TimeSpan ThrottlePause = TimeSpan.FromSeconds(2);

    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(5);

    public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        ArgumentNullException.ThrowIfNull(message);
        var wait = pacer.Reserve();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, time, message.CancellationToken).ConfigureAwait(false);
        }

        var started = Stopwatch.GetTimestamp();
        try
        {
            await ProcessNextAsync(message, pipeline).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppLog.Warning($"{Name(message)} failed after {Elapsed(started)}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }

        After(message, started);
    }

    public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
    {
        ArgumentNullException.ThrowIfNull(message);
        var wait = pacer.Reserve();
        if (wait > TimeSpan.Zero)
        {
            Task.Delay(wait, time, message.CancellationToken).GetAwaiter().GetResult();
        }

        var started = Stopwatch.GetTimestamp();
        ProcessNext(message, pipeline);
        After(message, started);
    }

    private void After(HttpMessage message, long started)
    {
        var response = message.Response;
        if (IsThrottled(response))
        {
            var pause = response.Headers.TryGetValue("Retry-After", out var text) && int.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 30))
                : ThrottlePause;
            pacer.Pause(pause);
        }

        if (response.Status >= 400 || Stopwatch.GetElapsedTime(started) > Slow)
        {
            AppLog.Warning($"{Name(message)} answered {response.Status} {response.ReasonPhrase} in {Elapsed(started)}");
        }
    }

    internal static bool IsThrottled(Response response) => response.Status is 429 or 503;

    /// <summary>Method, host and path: the query only holds paging, and headers hold the token.</summary>
    private static string Name(HttpMessage message)
    {
        var uri = message.Request.Uri.ToUri();
        var retry = message.ProcessingContext.RetryNumber;
        return $"{message.Request.Method} {uri.Host}{uri.AbsolutePath}{(retry > 0 ? $" (retry {retry})" : string.Empty)}";
    }

    private static string Elapsed(long started) => $"{Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms";
}

/// <summary>
/// Two quick retries for most failures, so an unreachable namespace is reported within seconds, but five for a
/// throttled one, which only needs time.
/// </summary>
internal sealed class ManagementRetryPolicy(DelayStrategy? delays = null) : RetryPolicy(ThrottledRetries, delays ?? new Delays())
{
    public const int OtherRetries = 2;
    public const int ThrottledRetries = 5;

    protected override bool ShouldRetry(HttpMessage message, Exception? exception) =>
        Allows(message) && base.ShouldRetry(message, exception);

    protected override async ValueTask<bool> ShouldRetryAsync(HttpMessage message, Exception? exception) =>
        Allows(message) && await base.ShouldRetryAsync(message, exception).ConfigureAwait(false);

    private static bool Allows(HttpMessage message) =>
        message.ProcessingContext.RetryNumber < OtherRetries || (message.HasResponse && ManagementRequestPolicy.IsThrottled(message.Response));

    private sealed class Delays() : DelayStrategy(TimeSpan.FromSeconds(10))
    {
        protected override TimeSpan GetNextDelayCore(Response? response, int retryNumber) =>
            response is not null && ManagementRequestPolicy.IsThrottled(response)
                ? TimeSpan.FromSeconds(Math.Pow(2, Math.Max(0, retryNumber - 1)))
                : TimeSpan.FromMilliseconds(400 * Math.Pow(2, Math.Max(0, retryNumber - 1)));
    }
}
