using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using AZBStudio.App.Views;
using AZBStudio.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace AZBStudio.App;

public partial class App : Application
{
    private ServiceProvider? _services;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        _services = new ServiceCollection().AddAzbStudio().BuildServiceProvider();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = _services.GetRequiredService<MainWindow>();
            desktop.Exit += (_, _) =>
            {
                _services.GetRequiredService<AppUpdater>().InstallIfAsked();
                DisposeServices(_services);
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Closes the connection and ends background work, without letting an unreachable namespace hold up the exit.</summary>
    private static void DisposeServices(ServiceProvider services)
    {
        // The UI thread waits here, so nothing may come back to it.
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            services.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        }
#pragma warning disable CA1031 // Exiting anyway.
        catch (Exception ex)
        {
            AppLog.Failure("Closing the connection failed", ex);
        }
#pragma warning restore CA1031
    }
}
