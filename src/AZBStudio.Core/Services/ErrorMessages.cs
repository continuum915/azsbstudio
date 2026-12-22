using System.Text.RegularExpressions;
using AZBStudio.Core.Diagnostics;
using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Services;

/// <summary>Turns SDK exceptions into one short sentence for a banner.</summary>
public static partial class ErrorMessages
{
    /// <summary>
    /// One sentence for the user. Every failure shown in the app goes through here, so this is also where it's logged in
    /// full, tracking ID included (once per exception, however many rows show it).
    /// </summary>
    public static string Describe(Exception exception, ConnectionProfile? profile)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var text = Explain(exception, profile);
        AppLog.Failure($"Shown to the user: {text}", exception);
        return text;
    }

    private static string Explain(Exception exception, ConnectionProfile? profile)
    {
        if (exception is SessionException)
        {
            return exception.Message; // Already one sentence, and a session ID in it could look like an error code below.
        }

        var all = Flatten(exception);
        if (all.Contains("SessionId was not set", StringComparison.OrdinalIgnoreCase))
        {
            return "This entity requires sessions, so every message sent to it needs a Session ID.";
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

        return ServiceErrors.Classify(exception) switch
        {
            ServiceErrorKind.Unreachable when !IsRefused(all) => "The namespace host name could not be found. Check the profile's endpoint.",
            ServiceErrorKind.Unreachable => profile is EmulatorProfile e
                ? $"Can't reach the emulator at {e.Host}:{e.ManagementPort}. Is it running? (podman compose up -d or docker compose up -d in the emulator folder)"
                : "The namespace refused the connection.",
            ServiceErrorKind.AccessDenied => AccessDenied(ServiceErrors.MissingRight(exception), profile),
            ServiceErrorKind.BadKey => "Access denied: the namespace didn't accept this key. It may have been regenerated or expired, so copy the connection string again.",
            ServiceErrorKind.SignInFailed => $"Sign-in failed. {Tidy(exception.Message)}",
            ServiceErrorKind.NetworkBlocked => "The namespace's network rules don't allow this computer. Ask for your IP address to be added to its firewall, or connect through its private network.",
            ServiceErrorKind.Throttled => "Azure is limiting requests to this namespace because it's busy. Wait a few seconds and try again.",
            ServiceErrorKind.MessageTooLarge => "The message is too large for this namespace. Basic and Standard allow 256 KB, and Premium 1 MB unless the entity's limit was raised.",
            ServiceErrorKind.EntityDisabled => "This entity is disabled for that operation. Change its status in the Azure portal.",
            ServiceErrorKind.TierUnsupported => "The Basic pricing tier doesn't support this. It needs a Standard or Premium namespace.",
            ServiceErrorKind.Conflict => "Another change to this entity is still in progress. Try again in a moment.",
            _ => Tidy(exception.Message),
        };
    }

    private static bool IsRefused(string text) =>
        text.Contains("Connection refused", StringComparison.OrdinalIgnoreCase) || text.Contains("actively refused", StringComparison.OrdinalIgnoreCase);

    private static string AccessDenied(string? right, ConnectionProfile? profile)
    {
        var use = right switch
        {
            "Listen" => "reading messages",
            "Send" => "sending messages",
            "Manage" => "listing, counting and changing entities",
            _ => null,
        };
        if (use is null)
        {
            return "Access denied. Check the key, or that your account has a Service Bus data or owner role.";
        }

        if (profile is AzureProfile { AuthMode: AzureAuthMode.EntraId })
        {
            var role = right switch
            {
                "Listen" => "Azure Service Bus Data Receiver",
                "Send" => "Azure Service Bus Data Sender",
                _ => "Azure Service Bus Data Owner",
            };
            return $"Access denied. Your account needs the {role} role for {use}. A new role can take a few minutes to work.";
        }

        return $"Access denied. This key doesn't have the {right} right, which {use} needs.";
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

    /// <summary>The first line, without the tracking ID and the documentation link Azure adds. The log keeps both.</summary>
    private static string Tidy(string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        var line = end < 0 ? message : message[..end];
        var tidy = Noise().Replace(line, string.Empty).Trim();
        return tidy.Length == 0 ? line : tidy;
    }

    [GeneratedRegex(@"\s*(?:\(?TrackingId:|To know (?:more )?visit https?://|For troubleshooting information, see https?://|For more information (?:please )?(?:see|visit) https?://aka\.ms).*$", RegexOptions.IgnoreCase)]
    private static partial Regex Noise();
}
