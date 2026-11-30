using System.Globalization;
using System.Text.RegularExpressions;

namespace AZBStudio.Core.Scheduling;

/// <summary>
/// Reads the "Send later" box: a delay (<c>+10m</c>, <c>in 2 hours</c>, <c>1h30m</c>), a time today
/// (<c>14:30</c>, tomorrow if it has passed), <c>tomorrow 09:00</c>, a local date and time
/// (<c>2026-12-01 09:00</c>), or an ISO time with an offset (<c>2026-12-01T09:00:00Z</c>).
/// Local times are in <paramref name="zone"/>; the result is always in the future.
/// </summary>
public static partial class ScheduleTime
{
    public const string Help = "A delay like +10m, 2h or 1d, a time like 14:30 or tomorrow 09:00, or a date and time like 2026-12-01 09:00.";

    private static readonly string[] LocalFormats =
    [
        "yyyy-MM-dd HH:mm",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd'T'HH:mm:ss",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF",
    ];

    private static readonly string[] TimeFormats = ["H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"];

    public static bool TryParse(string? text, DateTimeOffset now, TimeZoneInfo zone, out DateTimeOffset at, out string? error)
    {
        ArgumentNullException.ThrowIfNull(zone);
        at = default;
        error = null;
        var input = (text ?? string.Empty).Trim();
        if (input.Length == 0)
        {
            error = "Enter when to send. " + Help;
            return false;
        }

        if (TryParseDelay(input, out var delay))
        {
            if (delay <= TimeSpan.Zero)
            {
                error = "The delay must be more than zero.";
                return false;
            }

            at = now + delay;
            return true;
        }

        var localNow = TimeZoneInfo.ConvertTime(now, zone);
        var tomorrow = false;
        var timeText = input;
        if (input.StartsWith("tomorrow", StringComparison.OrdinalIgnoreCase))
        {
            tomorrow = true;
            timeText = input["tomorrow".Length..].Trim();
        }
        else if (input.StartsWith("today", StringComparison.OrdinalIgnoreCase))
        {
            timeText = input["today".Length..].Trim();
        }

        if (DateTime.TryParseExact(timeText, TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var timeOfDay))
        {
            var day = localNow.Date.AddDays(tomorrow ? 1 : 0);
            if (!TryLocal(day + timeOfDay.TimeOfDay, zone, out at, out error))
            {
                return false;
            }

            // A bare time that has passed today means the same time tomorrow.
            if (at <= now && !tomorrow && timeText.Length == input.Length)
            {
                if (!TryLocal(day.AddDays(1) + timeOfDay.TimeOfDay, zone, out at, out error))
                {
                    return false;
                }
            }

            return Future(at, now, out error);
        }

        if (tomorrow)
        {
            error = "Write a time after “tomorrow”, like tomorrow 09:00.";
            return false;
        }

        if (DateTime.TryParseExact(input, LocalFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return TryLocal(local, zone, out at, out error) && Future(at, now, out error);
        }

        if (HasOffset(input) && DateTimeOffset.TryParse(input, CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
        {
            at = exact;
            return Future(at, now, out error);
        }

        error = "That isn't a time AZBStudio understands. " + Help;
        return false;
    }

    /// <summary>"in 45 s", "in 10 min", "in 2 h 5 min", "in 3 d 4 h"; "due now" once the time has passed.</summary>
    public static string Relative(DateTimeOffset at, DateTimeOffset now)
    {
        var span = at - now;
        if (span <= TimeSpan.Zero)
        {
            return "due now";
        }

        if (span < TimeSpan.FromMinutes(1))
        {
            return $"in {Math.Max(1, (int)Math.Round(span.TotalSeconds))} s";
        }

        // Round up to the minute, so "+10m" reads "in 10 min" rather than "in 9 min" a moment later.
        var minutes = (long)Math.Ceiling(span.TotalMinutes - 0.01);
        if (minutes < 60)
        {
            return $"in {minutes} min";
        }

        var days = minutes / (60 * 24);
        var hours = minutes / 60 % 24;
        var mins = minutes % 60;
        if (days > 0)
        {
            return hours > 0 ? $"in {days} d {hours} h" : $"in {days} d";
        }

        return mins > 0 ? $"in {hours} h {mins} min" : $"in {hours} h";
    }

    /// <summary>The time as the app shows it: local, to the second.</summary>
    public static string Format(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture);

    /// <summary>A value for the box that reads back as exactly <paramref name="at"/> (to the second).</summary>
    public static string ToInput(DateTimeOffset at, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(at, zone).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    internal static bool TryParseDelay(string input, out TimeSpan delay)
    {
        delay = TimeSpan.Zero;
        var text = input.Trim();
        if (text.StartsWith('+'))
        {
            text = text[1..];
        }
        else if (text.StartsWith("in ", StringComparison.OrdinalIgnoreCase))
        {
            text = text[3..];
        }

        var matches = DelayPart().Matches(text);
        if (matches.Count == 0 || string.Concat(matches.Select(m => m.Value)).Length != text.Length)
        {
            return false;
        }

        foreach (Match m in matches)
        {
            if (!double.TryParse(m.Groups["n"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            {
                return false;
            }

            var unit = m.Groups["u"].Value.ToUpperInvariant();
            var part = unit[0] switch
            {
                'S' => TimeSpan.FromSeconds(n),
                'M' => TimeSpan.FromMinutes(n),
                'H' => TimeSpan.FromHours(n),
                'D' => TimeSpan.FromDays(n),
                'W' => TimeSpan.FromDays(7 * n),
                _ => TimeSpan.Zero,
            };
            delay += part;
        }

        return true;
    }

    private static bool TryLocal(DateTime local, TimeZoneInfo zone, out DateTimeOffset at, out string? error)
    {
        at = default;
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
        {
            error = "That time doesn't exist here (the clocks go forward then).";
            return false;
        }

        // An ambiguous time (clocks going back) takes the first, earlier occurrence.
        var offset = zone.IsAmbiguousTime(unspecified) ? zone.GetAmbiguousTimeOffsets(unspecified).Max() : zone.GetUtcOffset(unspecified);
        at = new DateTimeOffset(unspecified, offset);
        error = null;
        return true;
    }

    private static bool Future(DateTimeOffset at, DateTimeOffset now, out string? error)
    {
        error = at > now ? null : "That time has already passed.";
        return error is null;
    }

    private static bool HasOffset(string input) =>
        input.EndsWith('Z') || input.EndsWith('z') || OffsetSuffix().IsMatch(input);

    [GeneratedRegex(@"\s*(?<n>\d+(?:\.\d+)?)\s*(?<u>seconds?|secs?|s|minutes?|mins?|m|hours?|hrs?|h|days?|d|weeks?|w)(?![a-z])\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DelayPart();

    [GeneratedRegex(@"[+-]\d{2}:?\d{2}$", RegexOptions.CultureInvariant)]
    private static partial Regex OffsetSuffix();
}
