using AZBStudio.Core.Profiles;

namespace AZBStudio.Core.ViewModels;

/// <summary>A row in the sidebar's profile list.</summary>
public sealed class ProfileItemViewModel(ConnectionProfile profile) : ViewModelBase
{
    public ConnectionProfile Profile { get; } = profile;

    public string Name => Profile.Name;

    public string KindLabel => Profile switch
    {
        EmulatorProfile e => $"Emulator · {e.Host}",
        AzureProfile { AuthMode: AzureAuthMode.EntraId } a => $"Azure · Entra ID · {a.FullyQualifiedNamespace}",
        AzureProfile => "Azure · Connection string",
        _ => string.Empty,
    };

    public bool IsReadOnly => Profile.IsReadOnly;
}
