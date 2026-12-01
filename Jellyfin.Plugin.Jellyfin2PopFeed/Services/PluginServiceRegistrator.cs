using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MediaBrowser.Controller;

namespace Jellyfin.Plugin.Jellyfin2PopFeed.Services;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost appHost)
    {
        serviceCollection.AddHttpClient<IAtProtocolService, AtProtocolService>();
        serviceCollection.AddSingleton<WatchRetryQueue>(sp =>
            new WatchRetryQueue(sp.GetRequiredService<ILogger<WatchRetryQueue>>()));
        serviceCollection.AddScoped<IPopFeedService, PopFeedService>();
        serviceCollection.AddHostedService<PlaybackMonitorService>();
        serviceCollection.AddHostedService<WatchRetryService>();
    }
}