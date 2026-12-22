using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Services;

/// <summary>Turns SDK exceptions into one short sentence for a banner.</summary>
public static class ErrorMessages
{
    public static string Describe(Exception exception, ConnectionProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is SessionException)
        {
            return exception.Message; // Already one sentence, and a session ID in it could look like an error code below.
        }

        var all = Flatten(exception);

        if (all.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || all.Contains("actively refused", StringComparison.OrdinalIgnoreCase))
        {
            return profile is EmulatorProfile e
                ? $"Can't reach the emulator at {e.Host}:{e.ManagementPort}. Is it running? (podman compose up -d or docker compose up -d in the emulator folder)"
                : "The namespace refused the connection.";
        }

        if (all.Contains("No such host", StringComparison.OrdinalIgnoreCase)
            || all.Contains("Name or service not known", StringComparison.OrdinalIgnoreCase))
        {
            return "The namespace host name could not be found. Check the profile's endpoint.";
        }

        if (all.Contains("SessionId was not set", StringComparison.OrdinalIgnoreCase))
        {
            return "This entity requires sessions, so every message sent to it needs a Session ID.";
        }

        if (all.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) || all.Contains("401", StringComparison.Ordinal))
        {
            return "Access denied. Check the key, or that your account has a Service Bus data or owner role.";
        }

        if (all.Contains("Absolute URI must be provided", StringComparison.OrdinalIgnoreCase))
        {
            return "The emulator can't list entities whose ForwardTo in Config.json is a bare name. "
                + "Write forward targets as sb://sbemulatorns.servicebus.onebox.windows-int.net/<name> and restart the emulator.";
        }

        if (all.Contains("auto-forwarding enabled", StringComparison.OrdinalIgnoreCase))
        {
            return "Messages here are forwarded on as soon as they arrive, so there's nothing to read.";
        }

        return FirstLine(exception.Message);
    }

    private static string Flatten(Exception exception)
    {
        var parts = new List<string>();
        for (var e = exception; e is not null; e = e.InnerException)
        {
            parts.Add(e.Message);
        }

        return string.Join(" | ", parts);
    }

    private static string FirstLine(string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        return end < 0 ? message : message[..end];
    }
}
