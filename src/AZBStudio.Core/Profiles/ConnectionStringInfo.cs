namespace AZBStudio.Core.Profiles;

/// <summary>Reads the parts of a Service Bus connection string the UI needs, without the Azure SDK.</summary>
public sealed record ConnectionStringInfo(string? Endpoint, string? SharedAccessKeyName, bool HasKey, string? EntityPath, bool UseDevelopmentEmulator)
{
    /// <summary>The namespace host name, e.g. "contoso.servicebus.windows.net".</summary>
    public string? Host => Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) ? uri.Host : null;

    public static ConnectionStringInfo Parse(string? connectionString)
    {
        var parts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in (connectionString ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = segment.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0)
            {
                parts[segment[..eq].Trim()] = segment[(eq + 1)..].Trim();
            }
        }

        return new ConnectionStringInfo(
            parts.GetValueOrDefault("Endpoint"),
            parts.GetValueOrDefault("SharedAccessKeyName"),
            parts.ContainsKey("SharedAccessKey") || parts.ContainsKey("SharedAccessSignature"),
            parts.GetValueOrDefault("EntityPath"),
            bool.TryParse(parts.GetValueOrDefault("UseDevelopmentEmulator"), out var emu) && emu);
    }

    /// <summary>Returns a problem to show the user, or null when the string looks usable for a whole namespace.</summary>
    public string? Validate()
    {
        if (Host is null)
        {
            return "The connection string needs an Endpoint such as sb://contoso.servicebus.windows.net/.";
        }

        if (!HasKey)
        {
            return "The connection string needs a SharedAccessKey or SharedAccessSignature.";
        }

        return EntityPath is not null
            ? "This connection string is scoped to one entity (EntityPath). Use a namespace-level policy to browse the namespace."
            : null;
    }
}
