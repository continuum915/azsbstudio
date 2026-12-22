using System.Runtime.InteropServices;
using Avalonia;
using AZBStudio.Core.Diagnostics;
using AZBStudio.ServiceBus;

namespace AZBStudio.App;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        using var sdkLog = StartLog();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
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
        var version = typeof(Program).Assembly.GetName().Version;
        AppLog.Info($"AZBStudio {version} on {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}), {RuntimeInformation.FrameworkDescription}");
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
