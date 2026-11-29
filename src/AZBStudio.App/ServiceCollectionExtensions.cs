using AZBStudio.App.Views;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Services;
using AZBStudio.Core.ViewModels;
using AZBStudio.Emulator;
using AZBStudio.ServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace AZBStudio.App;

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAzbStudio(this IServiceCollection services)
    {
        services.AddSingleton<IProfileStore>(_ => new JsonProfileStore(AppPaths.ProfilesFile));

        // TODO(M1): replace with OS secret stores (Credential Manager, Keychain, libsecret).
        services.AddSingleton<ISecretStore, InMemorySecretStore>();

        services.AddSingleton<ServiceBusClientFactory>();
        services.AddSingleton<IConnectionService, ServiceBusConnectionService>();
        services.AddSingleton<IEmulatorControl, DockerEmulatorControl>();

        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
        return services;
    }
}
