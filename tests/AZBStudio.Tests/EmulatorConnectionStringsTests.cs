using AZBStudio.Core.Profiles;

namespace AZBStudio.Tests;

public class EmulatorConnectionStringsTests
{
    [Fact]
    public void Messaging_uses_development_emulator_flag_without_port()
    {
        var profile = new EmulatorProfile { Name = "local" };

        var cs = EmulatorConnectionStrings.ForMessaging(profile, "key");

        Assert.Equal("Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=key;UseDevelopmentEmulator=true;", cs);
    }

    [Fact]
    public void Administration_targets_management_port()
    {
        var profile = new EmulatorProfile { Name = "local", Host = "devbox", ManagementPort = 5400 };

        var cs = EmulatorConnectionStrings.ForAdministration(profile, "key");

        Assert.StartsWith("Endpoint=sb://devbox:5400;", cs, StringComparison.Ordinal);
    }
}
