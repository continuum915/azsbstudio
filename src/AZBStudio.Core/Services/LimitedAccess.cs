using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.Services;

/// <summary>
/// Tells "this key or account can't list entities" from "this key is wrong". Listing needs the Manage right (or the Data
/// Owner role), while reading and sending need only Listen or Send, so a refused listing alone doesn't end a connection.
/// </summary>
public static class LimitedAccess
{
    /// <param name="namespaceKnown">
    /// Whether the namespace answered with its properties. It does for any right on a namespace key, so a namespace key
    /// refused there too is a bad key. A key for one entity and an Entra ID account without a management role are refused
    /// there even when they work for messages.
    /// </param>
    public static bool CanStillConnect(Exception exception, ConnectionProfile? profile, bool namespaceKnown) =>
        ServiceErrors.Classify(exception) == ServiceErrorKind.AccessDenied
        && profile is AzureProfile azure
        && (namespaceKnown || azure.AuthMode == AzureAuthMode.EntraId || azure.EntityPath is not null);
}
