using System.Text.Json.Serialization;

namespace AZBStudio.Core.Profiles;

/// <summary>
/// An Azure Service Bus namespace, reached either by connection string (SAS)
/// or by Entra ID sign-in against <see cref="FullyQualifiedNamespace"/>.
/// </summary>
public sealed record AzureProfile : ConnectionProfile
{
    public AzureAuthMode AuthMode { get; init; } = AzureAuthMode.ConnectionString;

    /// <summary>
    /// The namespace host name, e.g. "contoso.servicebus.windows.net".
    /// Required for Entra ID; for connection strings it is derived from the string and kept for display.
    /// </summary>
    public string? FullyQualifiedNamespace { get; init; }

    /// <summary>The one entity the connection string is for (its EntityPath), or null for a namespace-wide key.</summary>
    public string? EntityPath { get; init; }

    public EntraCredentialKind EntraCredential { get; init; } = EntraCredentialKind.InteractiveBrowser;

    /// <summary>Optional tenant for Entra ID sign-in. Null uses the account's home tenant.</summary>
    public string? TenantId { get; init; }

    /// <summary>Guards production namespaces: disables send, receive-and-delete, purge, create, edit and delete.</summary>
    public bool ReadOnly { get; init; }

    [JsonIgnore]
    public override ProfileKind Kind => ProfileKind.Azure;

    [JsonIgnore]
    public override bool IsReadOnly => ReadOnly;
}

public enum AzureAuthMode
{
    /// <summary>SAS connection string, stored in the OS secret store.</summary>
    ConnectionString,

    /// <summary>Entra ID token credential against the namespace host name.</summary>
    EntraId,
}

public enum EntraCredentialKind
{
    InteractiveBrowser,
    AzureCli,
}
