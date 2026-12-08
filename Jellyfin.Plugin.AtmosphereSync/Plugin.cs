using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Jellyfin.Plugin.AtmosphereSync.Configuration;

namespace Jellyfin.Plugin.AtmosphereSync;

/// <summary>
/// Atmosphere Sync: syncs what Jellyfin users watch to their own Atmosphere (AT Protocol) account.
/// Formerly Jellyfin2PopFeed; the GUID is unchanged so existing installs update in place.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        ImportFromJellyfin2PopFeed();
    }

    /// <summary>The 1.x file names, from when the assembly was Jellyfin.Plugin.Jellyfin2PopFeed.dll.</summary>
    private const string LegacyAssemblyName = "Jellyfin.Plugin.Jellyfin2PopFeed";

    /// <summary>
    /// Jellyfin names the settings file and data folder after the DLL, so the rename hides the 1.x
    /// settings and retry queue. Copy them over once, then rename the old files to *.migrated.
    /// LegacyMigration later turns the copied account into a per-user account.
    /// </summary>
    private void ImportFromJellyfin2PopFeed()
    {
        try
        {
            var oldConfig = Path.Combine(ApplicationPaths.PluginConfigurationsPath, LegacyAssemblyName + ".xml");
            if (File.Exists(oldConfig))
            {
                var old = (PluginConfiguration)XmlSerializer.DeserializeFromFile(typeof(PluginConfiguration), oldConfig);
                var cfg = Configuration;
                if (string.IsNullOrEmpty(cfg.AtProtocolDid) && !string.IsNullOrEmpty(old.AtProtocolDid))
                {
                    cfg.AtProtocolHandle = old.AtProtocolHandle;
                    cfg.AtProtocolPassword = old.AtProtocolPassword;
                    cfg.AtProtocolPdsHost = old.AtProtocolPdsHost;
                    cfg.AtProtocolDid = old.AtProtocolDid;
                    cfg.AtProtocolAccessToken = old.AtProtocolAccessToken;
                    cfg.AtProtocolRefreshToken = old.AtProtocolRefreshToken;
                    cfg.AutoPostMovies = old.AutoPostMovies;
                    cfg.AutoPostTvShows = old.AutoPostTvShows;
                    cfg.WatchedMoviesListUri = old.WatchedMoviesListUri;
                    cfg.CurrentlyWatchingTvShowsListUri = old.CurrentlyWatchingTvShowsListUri;
                    cfg.WatchedTvShowsListUri = old.WatchedTvShowsListUri;
                    cfg.MovieWatchlistUri = old.MovieWatchlistUri;
                    cfg.TvShowWatchlistUri = old.TvShowWatchlistUri;
                }

                if (string.IsNullOrEmpty(cfg.TmdbApiKey)) cfg.TmdbApiKey = old.TmdbApiKey;
                SaveConfiguration();
                File.Move(oldConfig, oldConfig + ".migrated", overwrite: true);
            }

            var oldQueue = Path.Combine(ApplicationPaths.PluginsPath, LegacyAssemblyName, "retry-queue.json");
            var newQueue = Path.Combine(DataFolderPath, "retry-queue.json");
            if (File.Exists(oldQueue))
            {
                if (!File.Exists(newQueue))
                {
                    Directory.CreateDirectory(DataFolderPath);
                    File.Copy(oldQueue, newQueue);
                }

                File.Move(oldQueue, oldQueue + ".migrated", overwrite: true);
            }
        }
        catch (Exception)
        {
            // No logger this early. Worst case the admin connects again; nothing is lost on the PDS.
        }
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Atmosphere Sync";

    public override Guid Id => Guid.Parse("5f3e8a1c-2b7d-4e9f-a6c3-d1e4f8a2b9c5");

    public override string Description =>
        "Sync what you watch in Jellyfin to your Atmosphere account (Bluesky, Eurosky and other AT Protocol servers), for apps like PopFeed.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = "AtmosphereSync",
                EmbeddedResourcePath = GetType().Namespace + ".Web.Configuration.html",
            },
            new PluginPageInfo
            {
                Name = "AtmosphereSyncjs",
                EmbeddedResourcePath = GetType().Namespace + ".Web.Configuration.js",
            }
        };
    }
}
