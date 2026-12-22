using System.Runtime.InteropServices;
using Avalonia;
using AZBStudio.Core.Diagnostics;
using AZBStudio.ServiceBus;
using Velopack;

namespace AZBStudio.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        using var sdkLog = StartLog();
        try
        {
            // First of all: the installer and updater start the app with arguments that this handles before exiting.
            // A downloaded update is installed here too, unless another copy is running from the files it replaces.
            VelopackApp.Build()
                .SetLogger(new UpdateLog())
                .SetAutoApplyOnStartup(!AppUpdater.AnotherCopyIsRunning)
                .Run();

            if (args is ["--update"])
            {
                return AppUpdater.UpdateFromCommandLine();
            }

            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            AppLog.Failure("The app stopped on an unexpected error", ex);
            throw;
        }
    }

    private static IDisposable StartLog()
    {
        AppLog.Start(new RollingLogFile(AppPaths.LogFile));
        AppLog.Info($"AZBStudio {AppUpdater.Version} on {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}), {RuntimeInformation.FrameworkDescription}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                AppLog.Failure("Unhandled error", ex);
            }
        };
        TaskScheduler.UnobservedTaskException += (_, e) => AppLog.Failure("Error in the background", e.Exception);
        return AzureSdkLog.Start();
    }

    // Also used by the visual designer.
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
