using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Web;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost appHost)
    {
        serviceCollection.AddHttpClient(HttpNames.Atproto, c =>
            c.DefaultRequestHeaders.UserAgent.ParseAdd("AtmosphereSync-Jellyfin/" + typeof(Plugin).Assembly.GetName().Version));
        serviceCollection.AddHttpClient(HttpNames.BookHive, c =>
        {
            c.Timeout = System.TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("AtmosphereSync-Jellyfin/" + typeof(Plugin).Assembly.GetName().Version);
        });
        serviceCollection.AddHttpClient(HttpNames.PopFeed, c =>
        {
            c.Timeout = System.TimeSpan.FromSeconds(20);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("AtmosphereSync-Jellyfin/" + typeof(Plugin).Assembly.GetName().Version);
        });
        serviceCollection.AddHttpClient<TmdbService>();

        // Singletons: they hold the accounts, the token-refresh locks, the DPoP nonces and pending logins.
        serviceCollection.AddSingleton<AccountStore>();
        serviceCollection.AddSingleton<IdentityResolver>();
        serviceCollection.AddSingleton<OAuthClient>();
        serviceCollection.AddSingleton<PdsClient>();
        serviceCollection.AddSingleton<WatchRetryQueue>(sp =>
            new WatchRetryQueue(sp.GetRequiredService<ILogger<WatchRetryQueue>>()));
        serviceCollection.AddSingleton<EpisodeRetryQueue>(sp =>
            new EpisodeRetryQueue(sp.GetRequiredService<ILogger<EpisodeRetryQueue>>()));
        serviceCollection.AddSingleton<PlayRetryQueue>();
        serviceCollection.AddSingleton<TealRepository>();
        serviceCollection.AddSingleton<MusicService>();
        serviceCollection.AddSingleton<BookStateStore>();
        serviceCollection.AddSingleton<BookHiveCatalog>();
        serviceCollection.AddSingleton<BookHiveRepository>();
        serviceCollection.AddSingleton<BookService>();
        serviceCollection.AddSingleton<PopFeedScores>();
        serviceCollection.AddSingleton<RatingStore>();
        serviceCollection.AddSingleton<RatingRetryQueue>(sp =>
            new RatingRetryQueue(sp.GetRequiredService<ILogger<RatingRetryQueue>>()));
        serviceCollection.AddSingleton<RatingService>();
        serviceCollection.AddTransient<IStartupFilter, RatingScriptInjector>();
        serviceCollection.AddSingleton<WatchlistStore>();
        serviceCollection.AddSingleton<WatchlistService>();

        serviceCollection.AddScoped<PopFeedRepository>();
        serviceCollection.AddScoped<IPopFeedService, PopFeedService>();
        serviceCollection.AddScoped<WatchlistSyncer>();
        serviceCollection.AddHostedService<PlaybackMonitorService>();
        serviceCollection.AddHostedService<WatchRetryService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<WatchlistService>());
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<RatingService>());
    }
}
