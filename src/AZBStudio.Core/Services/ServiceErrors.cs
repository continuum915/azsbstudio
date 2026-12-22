using System.Text.RegularExpressions;

namespace AZBStudio.Core.Services;

/// <summary>What went wrong with a Service Bus call, as far as the app needs to tell cases apart.</summary>
public enum ServiceErrorKind
{
    Other,

    /// <summary>The key or account is valid as far as we know, but lacks a right (or a role).</summary>
    AccessDenied,

    /// <summary>The key itself was refused: a wrong or regenerated key, or an expired signature.</summary>
    BadKey,

    /// <summary>Entra ID sign-in failed before Service Bus was asked anything.</summary>
    SignInFailed,

    /// <summary>The namespace's network rules refuse this computer.</summary>
    NetworkBlocked,

    /// <summary>The namespace can't be reached at all.</summary>
    Unreachable,

    NotFound,
    AlreadyExists,
    Conflict,
    Throttled,
    QuotaExceeded,
    MessageTooLarge,
    EntityDisabled,
    Timeout,

    /// <summary>The namespace's pricing tier doesn't have the feature.</summary>
    TierUnsupported,
}

/// <summary>
/// Sorts Service Bus failures into kinds. Core has no Azure reference, so this reads the fixed parts the SDK puts in its
/// messages: "(ServiceBusy)" from a ServiceBusException, "Status: 503" and "SubCode=40000" from an HTTP failure. It never
/// looks for a bare number, because every Azure message ends in a tracking ID and a time that can contain any digits.
/// The tests build the SDK's own exceptions, so a change of wording in an update shows up there.
/// </summary>
public static partial class ServiceErrors
{
    public static ServiceErrorKind Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (var e = exception; e is not null; e = e is AggregateException { InnerExceptions.Count: > 0 } many ? many.InnerExceptions[0] : e.InnerException)
        {
            if (ClassifyOne(e) is var kind and not ServiceErrorKind.Other)
            {
                return kind;
            }
        }

        return ServiceErrorKind.Other;
    }

    /// <summary>The right the service said was missing ("Listen", "Send" or "Manage"), when it said.</summary>
    public static string? MissingRight(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (MissingRightPattern().Match(e.Message) is { Success: true } match)
            {
                return match.Groups["right"].Value;
            }
        }

        return null;
    }

    private static ServiceErrorKind ClassifyOne(Exception e)
    {
        var text = e.Message;
        bool Has(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

        if (e.GetType().Name is "AuthenticationFailedException" or "CredentialUnavailableException" or "AuthenticationRequiredException")
        {
            return ServiceErrorKind.SignInFailed;
        }

        // Before the general cases: these arrive as ordinary 401s.
        if (Has("prevented to connect to the endpoint") || Has("PublicNetworkAccess") || Has("public network access"))
        {
            return ServiceErrorKind.NetworkBlocked;
        }

        if (Has("InvalidSignature") || Has("ExpiredToken") || Has("signature is invalid") || Has("invalid signature") || Has("token is expired"))
        {
            return ServiceErrorKind.BadKey;
        }

        if (Has("Connection refused") || Has("actively refused") || Has("No such host") || Has("Name or service not known")
            || Has("nodename nor servname") || Has("Temporary failure in name resolution"))
        {
            return ServiceErrorKind.Unreachable;
        }

        if (Has("'Basic' tier"))
        {
            return ServiceErrorKind.TierUnsupported;
        }

        if (Has("SubCode=40900") || Has("SubCode=40901"))
        {
            return ServiceErrorKind.Conflict; // Sent as 429 as well as 409, but it isn't throttling.
        }

        if (StatusPattern().Match(text) is { Success: true } status)
        {
            var kind = status.Groups["code"].Value switch
            {
                "401" => ServiceErrorKind.AccessDenied,
                "403" => ServiceErrorKind.QuotaExceeded, // What the service means by it, except for SubCode 40301.
                "404" => ServiceErrorKind.NotFound,
                "409" => ServiceErrorKind.AlreadyExists,
                "429" or "503" => ServiceErrorKind.Throttled,
                "408" or "504" => ServiceErrorKind.Timeout,
                _ => ServiceErrorKind.Other,
            };
            if (kind != ServiceErrorKind.Other && !Has("SubCode=40301"))
            {
                return kind;
            }
        }

        if (e.GetType().Name == "ServiceBusException" && ReasonPattern().Match(text) is { Success: true } reason)
        {
            return reason.Groups["reason"].Value switch
            {
                "MessagingEntityNotFound" => ServiceErrorKind.NotFound,
                "MessagingEntityAlreadyExists" => ServiceErrorKind.AlreadyExists,
                "MessagingEntityDisabled" => ServiceErrorKind.EntityDisabled,
                "MessageSizeExceeded" => ServiceErrorKind.MessageTooLarge,
                "QuotaExceeded" => ServiceErrorKind.QuotaExceeded,
                "ServiceBusy" => ServiceErrorKind.Throttled,
                "ServiceTimeout" => ServiceErrorKind.Timeout,
                _ => ServiceErrorKind.Other,
            };
        }

        // The same type is thrown for local files, whose message names the path.
        if (e is UnauthorizedAccessException && !Has("Access to the path"))
        {
            return ServiceErrorKind.AccessDenied;
        }

        return (Has("messaging entity") && Has("could not be found")) ? ServiceErrorKind.NotFound : ServiceErrorKind.Other;
    }

    [GeneratedRegex(@"^Status:\s*(?<code>\d{3})\b", RegexOptions.Multiline)]
    private static partial Regex StatusPattern();

    [GeneratedRegex(@"\((?:[^()]* - )?(?<reason>[A-Z][A-Za-z]+)\)\. For troubleshooting")]
    private static partial Regex ReasonPattern();

    // "'Listen' claim(s) are required", "Unauthorized access for 'Send' operation", "Manage,EntityRead claims required".
    [GeneratedRegex(@"'(?<right>Listen|Send|Manage)'|\b(?<right>Listen|Send|Manage)\b[\w,]*\s+claim")]
    private static partial Regex MissingRightPattern();
}
