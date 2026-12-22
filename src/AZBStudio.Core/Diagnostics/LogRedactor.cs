using System.Text.RegularExpressions;

namespace AZBStudio.Core.Diagnostics;

/// <summary>Takes keys, signatures and tokens out of text on its way to the log.</summary>
public static partial class LogRedactor
{
    private const string Hidden = "[redacted]";

    public static string Redact(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = SharedAccessToken().Replace(text, $"SharedAccessSignature {Hidden}");
        text = NamedSecret().Replace(text, m => $"{m.Groups["name"].Value}{Hidden}");
        text = Bearer().Replace(text, $"Bearer {Hidden}");
        text = Jwt().Replace(text, Hidden);
        return SasKey().Replace(text, Hidden);
    }

    // "SharedAccessSignature sr=...&sig=...&se=...&skn=..."
    [GeneratedRegex(@"SharedAccessSignature\s+s[a-z]{1,2}=[^\s;""']+", RegexOptions.IgnoreCase)]
    private static partial Regex SharedAccessToken();

    // "SharedAccessKey=..." but not "SharedAccessKeyName=...", which is worth keeping.
    [GeneratedRegex(@"(?<name>\b(?:SharedAccessKey|SharedAccessSignature|AccountKey|sig|password|pwd|client_secret|access_token|refresh_token|id_token)\b[""']?\s*[=:]\s*[""']?)[^\s;&""',]+", RegexOptions.IgnoreCase)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"\bBearer\s+[A-Za-z0-9._~+/=-]+", RegexOptions.IgnoreCase)]
    private static partial Regex Bearer();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(?:\.[A-Za-z0-9_-]*)?")]
    private static partial Regex Jwt();

    // A bare Service Bus key: 32 bytes in base64.
    [GeneratedRegex(@"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{43}=(?!=)")]
    private static partial Regex SasKey();
}
