using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.AtmosphereSync.Configuration;

/// <summary>
/// Server-wide settings only. Accounts and tokens live in accounts.json in the plugin data folder
/// (see AccountStore), never here: the dashboard saves this whole object, and an OAuth refresh token
/// is single-use, so a stale copy written back would end the session.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Public https address of this Jellyfin server, e.g. https://media.example.com.
    /// Needed for OAuth: the client_id and the callback live under it. Empty = app passwords only.
    /// </summary>
    public string PublicServerUrl { get; set; } = string.Empty;

    /// <summary>TMDb API key for posters, director and season data. Shared by all users.</summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>Show the stars on movie and show pages in the Jellyfin web client.</summary>
    public bool ShowRatingStars { get; set; } = true;

    /// <summary>Show PopFeed's average next to the other scores there.</summary>
    public bool ShowPopFeedScore { get; set; } = true;

    // --- Pre-2.0 single-account fields. Read once by AccountStore.MigrateLegacy, then cleared. ---

    public string AtProtocolHandle { get; set; } = string.Empty;
    public string AtProtocolPassword { get; set; } = string.Empty;
    public string AtProtocolPdsHost { get; set; } = string.Empty;
    public string AtProtocolDid { get; set; } = string.Empty;
    public string AtProtocolAccessToken { get; set; } = string.Empty;
    public string AtProtocolRefreshToken { get; set; } = string.Empty;
    public bool AutoPostMovies { get; set; } = true;
    public bool AutoPostTvShows { get; set; } = true;
    public string WatchedMoviesListUri { get; set; } = string.Empty;
    public string CurrentlyWatchingTvShowsListUri { get; set; } = string.Empty;
    public string WatchedTvShowsListUri { get; set; } = string.Empty;
    public string MovieWatchlistUri { get; set; } = string.Empty;
    public string TvShowWatchlistUri { get; set; } = string.Empty;
}
