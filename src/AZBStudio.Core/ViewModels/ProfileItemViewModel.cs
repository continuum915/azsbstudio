using AZBStudio.Core.Profiles;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AZBStudio.Core.ViewModels;

/// <summary>A profile in the top bar's profile menu.</summary>
public sealed partial class ProfileItemViewModel(ConnectionProfile profile) : ViewModelBase
{
    public const string EmulatorColor = "#12733A";
    public const string AzureColor = "#2457D6";
    public const string ReadOnlyColor = "#B42318";

    public ConnectionProfile Profile { get; } = profile;

    public string Name => Profile.Name;

    /// <summary>Dot colour: the profile's badge colour, else green for the emulator, red for read-only, blue otherwise.</summary>
    public string DotColor => Profile.BadgeColor ?? Profile switch
    {
        EmulatorProfile => EmulatorColor,
        { IsReadOnly: true } => ReadOnlyColor,
        _ => AzureColor,
    };

    public string KindLabel => Profile switch
    {
        EmulatorProfile e => $"Local emulator · {e.Host}",
        AzureProfile { AuthMode: AzureAuthMode.EntraId } a => $"Entra ID · {a.FullyQualifiedNamespace}",
        AzureProfile a => $"Connection string · {a.FullyQualifiedNamespace ?? "Azure"}",
        _ => string.Empty,
    };

    public bool IsReadOnly => Profile.IsReadOnly;

    [ObservableProperty]
    public partial bool IsActive { get; set; }
}
