using Jellyfin.Plugin.AtmosphereSync.Atproto;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost appHost)
    {
        serviceCollection.AddHttpClient(HttpNames.Atproto, c =>
            c.DefaultRequestHeaders.UserAgent.ParseAdd("AtmosphereSync-Jellyfin/" + typeof(Plugin).Assembly.GetName().Version));
        serviceCollection.AddHttpClient<TmdbService>();

        // Singletons: they hold the accounts, the token-refresh locks, the DPoP nonces and pending logins.
        serviceCollection.AddSingleton<AccountStore>();
        serviceCollection.AddSingleton<IdentityResolver>();
        serviceCollection.AddSingleton<OAuthClient>();
        serviceCollection.AddSingleton<PdsClient>();
        serviceCollection.AddSingleton<WatchRetryQueue>(sp =>
            new WatchRetryQueue(sp.GetRequiredService<ILogger<WatchRetryQueue>>()));
        serviceCollection.AddSingleton<PlayRetryQueue>();
        serviceCollection.AddSingleton<TealRepository>();
        serviceCollection.AddSingleton<MusicService>();

        serviceCollection.AddScoped<PopFeedRepository>();
        serviceCollection.AddScoped<IPopFeedService, PopFeedService>();
        serviceCollection.AddHostedService<PlaybackMonitorService>();
        serviceCollection.AddHostedService<WatchRetryService>();
    }
}
