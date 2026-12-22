namespace AZBStudio.App;

/// <summary>Where AZBStudio keeps its files in the user's app-data folder.</summary>
internal static class AppPaths
{
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create),
        "AZBStudio");

    public static string ProfilesFile => Path.Combine(DataDirectory, "profiles.json");

    /// <summary>Saved send templates for every profile.</summary>
    public static string TemplatesFile => Path.Combine(DataDirectory, "templates.json");

    /// <summary>Messages scheduled from AZBStudio, so a topic's can be listed and cancelled later.</summary>
    public static string ScheduledFile => Path.Combine(DataDirectory, "scheduled.json");

    /// <summary>Each profile's sidebar filter: types, queue roles, name patterns and hidden entities.</summary>
    public static string ViewFiltersFile => Path.Combine(DataDirectory, "view-filters.json");

    /// <summary>Each profile's sidebar layout: tree or flat, which groups are open, and pinned entities.</summary>
    public static string SidebarLayoutsFile => Path.Combine(DataDirectory, "sidebar-layouts.json");

    /// <summary>Captured messages: a folder per profile, a file per capture.</summary>
    public static string CapturesDirectory => Path.Combine(DataDirectory, "captures");

    /// <summary>Window layout preferences, such as the sidebar width.</summary>
    public static string UiSettingsFile => Path.Combine(DataDirectory, "ui-settings.json");

    /// <summary>The diagnostic log; older ones sit beside it as azbstudio.1.log and so on.</summary>
    public static string LogFile => Path.Combine(DataDirectory, "logs", "azbstudio.log");

    /// <summary>One SQLite entity cache per profile.</summary>
    public static string EntityCacheFile(Guid profileId) => Path.Combine(DataDirectory, "cache", $"{profileId:N}.db");
}
