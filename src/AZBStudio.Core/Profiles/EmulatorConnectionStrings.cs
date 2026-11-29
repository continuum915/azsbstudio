namespace AZBStudio.Core.Profiles;

/// <summary>
/// Builds the two connection strings an emulator profile needs. Messaging goes through
/// the AMQP endpoint with <c>UseDevelopmentEmulator=true</c>; the administration client
/// needs the management port explicitly.
/// </summary>
public static class EmulatorConnectionStrings
{
    public static string ForMessaging(EmulatorProfile profile, string sasKey)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return $"Endpoint=sb://{profile.Host};SharedAccessKeyName={profile.SasKeyName};SharedAccessKey={sasKey};UseDevelopmentEmulator=true;";
    }

    public static string ForAdministration(EmulatorProfile profile, string sasKey)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return $"Endpoint=sb://{profile.Host}:{profile.ManagementPort};SharedAccessKeyName={profile.SasKeyName};SharedAccessKey={sasKey};UseDevelopmentEmulator=true;";
    }
}
