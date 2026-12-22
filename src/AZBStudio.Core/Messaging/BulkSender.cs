using System.Globalization;
using AZBStudio.Core.Services;

namespace AZBStudio.Core.Messaging;

/// <summary>What a bulk send came to. <see cref="Error"/> is set when a failure stopped it part-way.</summary>
public sealed record BulkSendResult(int Sent, Exception? Error, bool Cancelled, TimeSpan Elapsed)
{
    /// <summary>
    /// The last request got no answer in time, so its messages may have arrived although they aren't in <see cref="Sent"/>.
    /// </summary>
    public bool LastBatchUncertain => Error is not null && ServiceErrors.Classify(Error) == ServiceErrorKind.Timeout;
}

/// <summary>Where a bulk send is: how many went, and whether it's waiting because the namespace is busy.</summary>
public readonly record struct BulkSendProgress(int Sent, TimeSpan? BusyWait = null);

/// <summary>
/// Sends numbered messages, composing each just before it goes so times in it are right. Paced when a rate is given,
/// otherwise batch after batch. A busy namespace is given time; any other failure stops the run, because the messages
/// come from one template and the next would most likely fail the same way.
/// </summary>
public sealed class BulkSender(IMessageSender sender, Func<int, OutgoingMessage> compose, TimeProvider time)
{
    public const int BatchSize = 100;

    public const int MaxCount = 100_000;

    public const double MaxRate = 10_000;

    /// <summary>How long to hold off each time in a row the namespace says it's busy, on top of the SDK's own retries.</summary>
    internal static readonly TimeSpan[] BusyWaits = [.. new[] { 2, 5, 10, 20, 30 }.Select(s => TimeSpan.FromSeconds(s))];

    /// <summary>Sends messages <paramref name="first"/> to <paramref name="last"/>, counting from 1.</summary>
    /// <param name="perSecond">Most messages a second, or null for no limit.</param>
    public async Task<BulkSendResult> RunAsync(int first, int last, double? perSecond, IProgress<BulkSendProgress>? progress, CancellationToken cancellationToken)
    {
        var started = time.GetTimestamp();
        var next = first;
        var busy = 0;

        // One message is due at once, then one every 1/rate seconds. What a slow send left behind is caught up, but
        // never more than a second's worth, so a pause doesn't end in a burst.
        var due = 1.0;
        var dueAt = started;

        BulkSendResult Result(Exception? error, bool cancelled) => new(next - first, error, cancelled, time.GetElapsedTime(started));

        while (next <= last)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Result(null, cancelled: true);
            }

            var size = Math.Min(BatchSize, last - next + 1);
            if (perSecond is { } rate)
            {
                var now = time.GetTimestamp();
                due = Math.Min(due + (time.GetElapsedTime(dueAt, now).TotalSeconds * rate), Math.Max(1, rate));
                dueAt = now;
                if (due < 1)
                {
                    if (!await WaitAsync(TimeSpan.FromSeconds((1 - due) / rate), cancellationToken).ConfigureAwait(false))
                    {
                        return Result(null, cancelled: true);
                    }

                    continue;
                }

                size = Math.Min(size, (int)due);
            }

            var sent = size;
            Exception? failure = null;
            try
            {
                var batch = Enumerable.Range(next, size).Select(compose).ToList();

                // Not cancellable: a send cut short would leave it unknown whether the batch arrived.
                await sender.SendAsync(batch, CancellationToken.None).ConfigureAwait(false);
            }
#pragma warning disable CA1031 // The result carries it.
            catch (Exception ex)
            {
                sent = ex is PartialSendException partial ? Math.Clamp(partial.SentCount, 0, size) : 0;
                failure = ex is PartialSendException { InnerException: { } inner } ? inner : ex;
            }
#pragma warning restore CA1031

            next += sent;
            due -= sent;
            busy = sent > 0 ? 0 : busy;
            if (failure is null)
            {
                progress?.Report(new BulkSendProgress(next - first));
                continue;
            }

            if (ServiceErrors.Classify(failure) != ServiceErrorKind.Throttled || busy == BusyWaits.Length)
            {
                return Result(failure, cancelled: false);
            }

            var wait = BusyWaits[busy++];
            progress?.Report(new BulkSendProgress(next - first, wait));
            if (!await WaitAsync(wait, cancellationToken).ConfigureAwait(false))
            {
                return Result(null, cancelled: true);
            }
        }

        return Result(null, cancelled: false);
    }

    /// <summary>False when it was stopped meanwhile.</summary>
    private async Task<bool> WaitAsync(TimeSpan wait, CancellationToken cancellationToken)
    {
        try
        {
            // Timers count whole milliseconds; rounding up keeps a high rate from spinning.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(wait.TotalMilliseconds)), time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Reads "1000" or "1,000". Returns null with an error when it isn't usable.</summary>
    public static int? ParseCount(string? text, out string? error)
    {
        var ok = int.TryParse((text ?? string.Empty).Trim(), NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var count)
            && count is >= 1 and <= MaxCount;
        error = ok ? null : $"How many? Type a number from 1 to {MaxCount:N0}.";
        return ok ? count : null;
    }

    /// <summary>Reads "50" or "0.5" (a comma works too); empty means no limit, which is null without an error.</summary>
    public static double? ParseRate(string? text, out string? error)
    {
        error = null;
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        if (double.TryParse(trimmed.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) && rate is >= 0.01 and <= MaxRate)
        {
            return rate;
        }

        error = $"Messages per second must be a number from 0.01 to {MaxRate.ToString("0", CultureInfo.InvariantCulture)}, or empty for no limit.";
        return null;
    }

    /// <summary>"45 s", "3 min 20 s", "2 h 5 min".</summary>
    public static string Describe(TimeSpan duration)
    {
        var s = (long)Math.Round(duration.TotalSeconds);
        return s switch
        {
            < 1 => "under 1 s",
            < 60 => $"{s} s",
            < 3600 => s % 60 == 0 ? $"{s / 60} min" : $"{s / 60} min {s % 60} s",
            _ => s % 3600 / 60 == 0 ? $"{s / 3600:N0} h" : $"{s / 3600:N0} h {s % 3600 / 60} min",
        };
    }
}
