using System.Text.Json;

namespace AZBStudio.App;

/// <summary>Small window layout preferences remembered between runs.</summary>
public sealed class UiSettings
{
    public double? SidebarWidth { get; set; }

    /// <summary>Look for new versions of the app while it's open.</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Reads the settings file, or returns defaults when it is missing or unreadable.</summary>
    public static UiSettings Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(path)) ?? new UiSettings();
            }
        }
#pragma warning disable CA1031 // Layout preferences are optional: a bad file just means defaults.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
        return new UiSettings();
    }

    /// <summary>Writes the settings file, ignoring failures so closing the window never breaks.</summary>
    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this));
        }
#pragma warning disable CA1031 // Layout preferences are optional: never fail a window close over them.
        catch (Exception)
        {
        }
#pragma warning restore CA1031
    }
}
