using Jellyfin.Plugin.SnugTV.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.SnugTV;

public class ServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Store>();
        serviceCollection.AddSingleton<Jf>();
        serviceCollection.AddSingleton<Mail>();
        serviceCollection.AddSingleton<Houses>();
        serviceCollection.AddSingleton<Catalog>();
        serviceCollection.AddSingleton<Requests>();
        serviceCollection.AddHostedService<LibrarySync>();
    }
}
