using AZBStudio.App.Views;
using AZBStudio.Core.Cache;
using AZBStudio.Core.Profiles;
using AZBStudio.Core.Scheduling;
using AZBStudio.Core.Secrets;
using AZBStudio.Core.Services;
using AZBStudio.Core.Templates;
using AZBStudio.Core.ViewModels;
using AZBStudio.Core.Visibility;
using AZBStudio.Emulator;
using AZBStudio.ServiceBus;
using Microsoft.Extensions.DependencyInjection;

namespace AZBStudio.App;

internal static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAzbStudio(this IServiceCollection services)
    {
        services.AddSingleton<IProfileStore>(_ => new JsonProfileStore(AppPaths.ProfilesFile));

        var secrets = SecretStoreFactory.Create(out var warning);
        services.AddSingleton(secrets);
        services.AddSingleton(new SecretStoreStatus(warning));

        services.AddSingleton<IEntityCache>(_ => new SqliteEntityCache(AppPaths.EntityCacheFile));
        services.AddSingleton<ServiceBusClientFactory>();
        services.AddSingleton<IConnectionService, ServiceBusConnectionService>();
        services.AddSingleton<IEmulatorControl, DockerEmulatorControl>();
        services.AddSingleton<IDialogService, DialogService>();
        services.AddSingleton<ISendTemplateStore>(_ => new JsonSendTemplateStore(AppPaths.TemplatesFile));
        services.AddSingleton<IScheduledLog>(_ => new JsonScheduledLog(AppPaths.ScheduledFile));
        services.AddSingleton<IHiddenEntityStore>(_ => new JsonHiddenEntityStore(AppPaths.HiddenEntitiesFile));

        services.AddSingleton<MainWindowViewModel>();
        services.AddSingleton<MainWindow>();
        return services;
    }
}
