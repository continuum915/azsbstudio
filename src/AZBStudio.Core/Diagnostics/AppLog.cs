using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace AZBStudio.Core.Diagnostics;

public enum LogLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// The app's diagnostic log. It does nothing until <see cref="Start"/> names a file, so tests stay quiet. Log names,
/// counts, timings and exceptions; never pass a message body, a connection string or a key. As a second line of
/// defence everything written goes through <see cref="LogRedactor"/>.
/// </summary>
public static class AppLog
{
    private static readonly ConditionalWeakTable<Exception, object> Logged = [];
    private static RollingLogFile? _file;

    public static void Start(RollingLogFile file) => _file = file;

    public static void Info(string text) => Write(LogLevel.Info, text);

    public static void Warning(string text) => Write(LogLevel.Warning, text);

    /// <summary>Logs an exception in full, once: showing the same failure on many rows adds one entry.</summary>
    public static void Failure(string text, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (_file is not null && Logged.TryAdd(exception, text))
        {
            Write(LogLevel.Error, $"{text}{Environment.NewLine}{Detail(exception)}");
        }
    }

    public static void Write(LogLevel level, string text)
    {
        if (_file is { } file)
        {
            var clean = LogRedactor.Redact(text);
            file.Write(level, clean);
            Trace.WriteLine(clean);
        }
    }

    /// <summary>
    /// The exception as text. Parse errors quote what they couldn't parse, which can be part of a message, so for
    /// those only the type and the stack are kept.
    /// </summary>
    private static string Detail(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is JsonException or FormatException)
            {
                return $"{exception.GetType().FullName} (text left out: it can quote a message){Environment.NewLine}{exception.StackTrace}";
            }
        }

        return exception.ToString();
    }
}
