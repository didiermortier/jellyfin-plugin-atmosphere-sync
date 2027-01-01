using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AtmosphereSync.Configuration;

public static class AuthMethods
{
    public const string OAuth = "oauth";
    public const string AppPassword = "app-password";
}

/// <summary>One Atmosphere account, owned by one Jellyfin user.</summary>
public class AtmosphereAccount
{
    public Guid JellyfinUserId { get; set; }

    public string Did { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;

    /// <summary>Full PDS base URL, e.g. https://morel.us-east.host.bsky.network.</summary>
    public string PdsUrl { get; set; } = string.Empty;

    public string AuthMethod { get; set; } = AuthMethods.OAuth;
    public string AccessToken { get; set; } = string.Empty;
    public string RefreshToken { get; set; } = string.Empty;
    public DateTime AccessExpiresAt { get; set; }
    public DateTime ConnectedAt { get; set; }
    public DateTime LastRefreshAt { get; set; }

    /// <summary>True when the session is dead and the user has to connect again.</summary>
    public bool NeedsReconnect { get; set; }
    public string? LastError { get; set; }

    // --- OAuth only ---
    public string Issuer { get; set; } = string.Empty;
    public string TokenEndpoint { get; set; } = string.Empty;
    public string RevocationEndpoint { get; set; } = string.Empty;

    /// <summary>The DPoP key of this session, base64 PKCS#8. One key per session, as the spec asks.</summary>
    public string DpopKey { get; set; } = string.Empty;
    public string Scope { get; set; } = string.Empty;

    // --- App password only. Kept so a dead refresh token can log in again without the user. ---
    public string AppPassword { get; set; } = string.Empty;

    // --- What to sync ---
    public bool SyncMovies { get; set; } = true;
    public bool SyncTvShows { get; set; } = true;

    /// <summary>Songs to teal.fm. On by default, also for accounts connected before 2.1.</summary>
    public bool SyncMusic { get; set; } = true;

    /// <summary>Show the song playing right now on teal.fm. Needs SyncMusic.</summary>
    public bool ShareNowPlaying { get; set; } = true;

    /// <summary>Audiobooks to BookHive. On by default, also for accounts connected before 2.2.</summary>
    public bool SyncBooks { get; set; } = true;

    /// <summary>Keep the PopFeed watchlists equal to what is unseen in the Jellyfin library. Off by default (2.4).</summary>
    public bool SyncWatchlist { get; set; }

    /// <summary>Stars given in Jellyfin to PopFeed, and written reviews. Off by default: an opinion is public (2.5).</summary>
    public bool SyncRatings { get; set; }

    /// <summary>
    /// Whether this sign-in may write reviews. Sign-ins from before 2.5 were not asked for it; an app
    /// password has no scopes and may write everything.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanWriteReviews => AuthMethod == AuthMethods.AppPassword ||
        System.Array.IndexOf(Scope.Split(' '), "repo:social.popfeed.feed.review") >= 0;

    // --- PopFeed lists, found on the PDS ---
    public string WatchedMoviesListUri { get; set; } = string.Empty;
    public string CurrentlyWatchingTvShowsListUri { get; set; } = string.Empty;
    public string WatchedTvShowsListUri { get; set; } = string.Empty;
    public string MovieWatchlistUri { get; set; } = string.Empty;
    public string TvShowWatchlistUri { get; set; } = string.Empty;
    public DateTime ListsCheckedAt { get; set; }

    /// <summary>The last few things this account synced, newest first.</summary>
    public List<ActivityEntry> RecentActivity { get; set; } = new();

    public bool HasMovieLists => !string.IsNullOrEmpty(WatchedMoviesListUri);
    public bool HasTvLists => !string.IsNullOrEmpty(CurrentlyWatchingTvShowsListUri) && !string.IsNullOrEmpty(WatchedTvShowsListUri);
}

public class ActivityEntry
{
    public DateTime At { get; set; }
    public string Text { get; set; } = string.Empty;
    public bool Ok { get; set; }
}
