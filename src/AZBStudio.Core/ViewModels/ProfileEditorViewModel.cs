using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>Add or edit one connection profile, with "Test connection" before saving.</summary>
public sealed partial class ProfileEditorViewModel : ViewModelBase
{
    private readonly IConnectionService _connections;
    private readonly Guid _id;

    public ProfileEditorViewModel(IConnectionService connections, ConnectionProfile? existing = null, string? existingSecret = null)
    {
        _connections = connections;
        IsNew = existing is null;
        _id = existing?.Id ?? Guid.NewGuid();

        switch (existing)
        {
            case EmulatorProfile e:
                IsEmulator = true;
                Host = e.Host;
                ManagementPort = e.ManagementPort;
                SasKeyName = e.SasKeyName;
                SasKey = existingSecret ?? string.Empty;
                ConfigJsonPath = e.ConfigJsonPath ?? string.Empty;
                ContainerName = e.ContainerName ?? string.Empty;
                break;
            case AzureProfile a:
                IsEmulator = false;
                UseEntraId = a.AuthMode == AzureAuthMode.EntraId;
                ConnectionString = a.AuthMode == AzureAuthMode.ConnectionString ? existingSecret ?? string.Empty : string.Empty;
                FullyQualifiedNamespace = a.FullyQualifiedNamespace ?? string.Empty;
                UseAzureCli = a.EntraCredential == EntraCredentialKind.AzureCli;
                TenantId = a.TenantId ?? string.Empty;
                ReadOnly = a.ReadOnly;
                break;
        }

        if (existing is not null)
        {
            Name = existing.Name;
            BadgeColor = BadgeColors.FirstOrDefault(c => c.Hex == existing.BadgeColor) ?? BadgeColors[0];
            AutoRefresh = existing.AutoRefresh;
        }
    }

    public bool IsNew { get; }

    public string Title => IsNew ? "New connection profile" : $"Edit {Name}";

    public static IReadOnlyList<BadgeColorOption> BadgeColors { get; } =
    [
        new("Automatic", null),
        new("Green", "#12733A"),
        new("Blue", "#2457D6"),
        new("Orange", "#9C4705"),
        new("Purple", "#6A2BD0"),
        new("Red (production)", "#B42318"),
    ];

    public static IReadOnlyList<AutoRefreshOption> AutoRefreshOptions { get; } =
    [
        new("Off", AutoRefreshInterval.Off),
        new("Every minute", AutoRefreshInterval.OneMinute),
        new("Every 5 minutes", AutoRefreshInterval.FiveMinutes),
        new("Every 15 minutes", AutoRefreshInterval.FifteenMinutes),
    ];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAzure), nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial bool IsEmulator { get; set; } = true;

    public bool IsAzure
    {
        get => !IsEmulator;
        set => IsEmulator = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidationError), nameof(Title))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial string Name { get; set; } = string.Empty;

    [ObservableProperty]
    public partial BadgeColorOption BadgeColor { get; set; } = BadgeColors[0];

    [ObservableProperty]
    public partial AutoRefreshOption AutoRefreshChoice { get; set; } = AutoRefreshOptions[0];

    public AutoRefreshInterval AutoRefresh
    {
        get => AutoRefreshChoice.Value;
        set => AutoRefreshChoice = AutoRefreshOptions.First(o => o.Value == value);
    }

    // Emulator
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial string Host { get; set; } = EmulatorProfile.DefaultHost;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial int ManagementPort { get; set; } = EmulatorProfile.DefaultManagementPort;

    [ObservableProperty]
    public partial string SasKeyName { get; set; } = EmulatorProfile.DefaultSasKeyName;

    [ObservableProperty]
    public partial string SasKey { get; set; } = DefaultProfiles.EmulatorDefaultSasKey;

    [ObservableProperty]
    public partial string ConfigJsonPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ContainerName { get; set; } = "servicebus-emulator";

    // Azure
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseConnectionString), nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial bool UseEntraId { get; set; }

    public bool UseConnectionString
    {
        get => !UseEntraId;
        set => UseEntraId = !value;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial string ConnectionString { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ValidationError))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestConnectionCommand))]
    public partial string FullyQualifiedNamespace { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool UseAzureCli { get; set; }

    [ObservableProperty]
    public partial string TenantId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ReadOnly { get; set; }

    // Test connection
    [ObservableProperty]
    public partial string? TestResult { get; set; }

    [ObservableProperty]
    public partial bool? TestSucceeded { get; set; }

    /// <summary>Set by the dialog when the user saves; read by the caller after the dialog closes.</summary>
    public bool Saved { get; private set; }

    public event EventHandler? CloseRequested;

    /// <summary>The first problem that blocks saving, or null.</summary>
    public string? ValidationError
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Name))
            {
                return "Give the profile a name.";
            }

            if (IsEmulator)
            {
                if (string.IsNullOrWhiteSpace(Host))
                {
                    return "Enter the emulator host, usually localhost.";
                }

                return ManagementPort is < 1 or > 65535 ? "The management port must be between 1 and 65535." : null;
            }

            if (UseEntraId)
            {
                return FullyQualifiedNamespace.Contains('.', StringComparison.Ordinal)
                    ? null
                    : "Enter the namespace host name, such as contoso.servicebus.windows.net.";
            }

            return ConnectionStringInfo.Parse(ConnectionString).Validate();
        }
    }

    private bool IsValid() => ValidationError is null;

    /// <summary>Builds the profile and the secret to store (null for Entra ID).</summary>
    public (ConnectionProfile Profile, string? Secret) Build()
    {
        var badge = BadgeColor.Hex;
        if (IsEmulator)
        {
            return (new EmulatorProfile
            {
                Id = _id,
                Name = Name.Trim(),
                BadgeColor = badge,
                AutoRefresh = AutoRefresh,
                Host = Host.Trim(),
                ManagementPort = ManagementPort,
                SasKeyName = string.IsNullOrWhiteSpace(SasKeyName) ? EmulatorProfile.DefaultSasKeyName : SasKeyName.Trim(),
                ConfigJsonPath = NullIfBlank(ConfigJsonPath),
                ContainerName = NullIfBlank(ContainerName),
            }, SasKey);
        }

        var info = ConnectionStringInfo.Parse(ConnectionString);
        return (new AzureProfile
        {
            Id = _id,
            Name = Name.Trim(),
            BadgeColor = badge,
            AutoRefresh = AutoRefresh,
            AuthMode = UseEntraId ? AzureAuthMode.EntraId : AzureAuthMode.ConnectionString,
            FullyQualifiedNamespace = UseEntraId ? FullyQualifiedNamespace.Trim() : info.Host,
            EntityPath = UseEntraId ? null : info.EntityPath,
            EntraCredential = UseAzureCli ? EntraCredentialKind.AzureCli : EntraCredentialKind.InteractiveBrowser,
            TenantId = NullIfBlank(TenantId),
            ReadOnly = ReadOnly,
        }, UseEntraId ? null : ConnectionString.Trim());
    }

    [RelayCommand(CanExecute = nameof(IsValid), IncludeCancelCommand = true)]
    private async Task TestConnectionAsync(CancellationToken cancellationToken)
    {
        TestSucceeded = null;
        TestResult = "Testing…";
        var (profile, secret) = Build();
        var result = await _connections.TestAsync(profile, secret, cancellationToken).ConfigureAwait(true);
        TestSucceeded = result.Success;
        TestResult = result.Message;
    }

    [RelayCommand(CanExecute = nameof(IsValid))]
    private void Save()
    {
        Saved = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record AutoRefreshOption(string Name, AutoRefreshInterval Value)
{
    public override string ToString() => Name;
}

public sealed record BadgeColorOption(string Name, string? Hex)
{
    public override string ToString() => Name;
}
