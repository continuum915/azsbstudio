using System.Globalization;
using System.Text;

namespace AZBStudio.Core.Diagnostics;

/// <summary>
/// A text log that starts a new file at a size limit and keeps a few old ones (azbstudio.log, azbstudio.1.log, ...).
/// Logging must never break the app, so a file that can't be written is skipped.
/// </summary>
public sealed class RollingLogFile(string path, long maxBytes = 2 * 1024 * 1024, int keep = 4, TimeProvider? time = null)
{
    private readonly Lock _lock = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string FilePath { get; } = path;

    public void Write(LogLevel level, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var at = _time.GetUtcNow().ToString("yyyy-MM-dd HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        var name = level switch
        {
            LogLevel.Error => "ERROR",
            LogLevel.Warning => "WARN ",
            _ => "INFO ",
        };

        // Later lines of an entry are indented, so every line that starts with a date is a new entry.
        var line = $"{at} {name} {text.ReplaceLineEndings("\n").Replace("\n", $"{Environment.NewLine}    ", StringComparison.Ordinal)}{Environment.NewLine}";
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
                if (new FileInfo(FilePath) is { Exists: true } current && current.Length > 0 && current.Length + Encoding.UTF8.GetByteCount(line) > maxBytes)
                {
                    Roll();
                }

                // Shared, so the log can be open in an editor (or a second copy of the app) meanwhile.
                using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                stream.Write(Encoding.UTF8.GetBytes(line));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Nowhere left to report it.
            }
        }
    }

    private void Roll()
    {
        File.Delete(Numbered(keep));
        for (var i = keep - 1; i >= 1; i--)
        {
            if (File.Exists(Numbered(i)))
            {
                File.Move(Numbered(i), Numbered(i + 1), overwrite: true);
            }
        }

        File.Move(FilePath, Numbered(1), overwrite: true);
    }

    private string Numbered(int number) => Path.ChangeExtension(FilePath, $".{number}{Path.GetExtension(FilePath)}");
}
