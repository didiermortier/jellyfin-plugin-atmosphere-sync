using System.Collections.Generic;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public class ListDiscoveryResult
{
    public string? WatchedMoviesListUri { get; set; }
    public string? CurrentlyWatchingListUri { get; set; }
    public string? WatchedShowsListUri { get; set; }
    public string? MovieWatchlistUri { get; set; }
    public string? TvShowWatchlistUri { get; set; }
}

public class TmdbMovieResult
{
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public string? ImdbId { get; set; }
    public string? Director { get; set; }
}

public class TmdbTvShowResult
{
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public string? ImdbId { get; set; }
    public string? MainCredit { get; set; }  // Network or Creator
    public string? MainCreditRole { get; set; } // "Network" or "Creator"
    public string? FirstAirDate { get; set; }
}

public class TmdbSeasonResult
{
    public int EpisodeCount { get; set; }
    public List<TmdbEpisodeInfo> Episodes { get; set; } = new();
}

public class TmdbEpisodeInfo
{
    public int EpisodeNumber { get; set; }
    public string? AirDate { get; set; }
}
