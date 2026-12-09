using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Turns one Jellyfin user's finished movies and episodes into PopFeed records on their own account.
/// A finished movie is a log (one per viewing, so rewatches count) plus, the first time, a Watched Movies item.
/// </summary>
public class PopFeedService : IPopFeedService
{
    private static readonly TimeSpan ListRecheck = TimeSpan.FromHours(1);

    /// <summary>A movie finished again within this time is the same viewing (a replayed ending, a second stop event).</summary>
    public static readonly TimeSpan SameViewing = TimeSpan.FromHours(12);

    private readonly PopFeedRepository _repo;
    private readonly TmdbService _tmdb;
    private readonly AccountStore _store;
    private readonly WatchRetryQueue _retryQueue;
    private readonly ILogger<PopFeedService> _logger;

    public PopFeedService(PopFeedRepository repo, TmdbService tmdb, AccountStore store, WatchRetryQueue retryQueue, ILogger<PopFeedService> logger)
    {
        _repo = repo;
        _tmdb = tmdb;
        _store = store;
        _retryQueue = retryQueue;
        _logger = logger;
    }

    private static string TmdbKey => Plugin.Instance?.Configuration.TmdbApiKey ?? string.Empty;

    /// <summary>
    /// Finds the PopFeed lists if they are missing, at most once an hour. A user who opens PopFeed
    /// for the first time after connecting gets synced without touching Jellyfin again.
    /// </summary>
    public async Task<AtmosphereAccount?> EnsureListsAsync(AtmosphereAccount a, bool force = false)
    {
        var complete = a.HasMovieLists && a.HasTvLists && !string.IsNullOrEmpty(a.MovieWatchlistUri) && !string.IsNullOrEmpty(a.TvShowWatchlistUri);
        if (!force && (complete || DateTime.UtcNow - a.ListsCheckedAt < ListRecheck)) return a;

        var found = await _repo.DiscoverListsAsync(a);
        if (found == null) return a;

        return _store.Update(a.JellyfinUserId, x =>
        {
            x.WatchedMoviesListUri = found.WatchedMoviesListUri ?? x.WatchedMoviesListUri;
            x.CurrentlyWatchingTvShowsListUri = found.CurrentlyWatchingListUri ?? x.CurrentlyWatchingTvShowsListUri;
            x.WatchedTvShowsListUri = found.WatchedShowsListUri ?? x.WatchedTvShowsListUri;
            x.MovieWatchlistUri = found.MovieWatchlistUri ?? x.MovieWatchlistUri;
            x.TvShowWatchlistUri = found.TvShowWatchlistUri ?? x.TvShowWatchlistUri;
            x.ListsCheckedAt = DateTime.UtcNow;
        });
    }

    // ======================== MOVIES ========================

    public async Task OnMovieFinishedAsync(Guid userId, BaseItem item)
    {
        if (item is not Movie) return;

        var a = _store.Get(userId);
        if (a == null || !a.SyncMovies || a.NeedsReconnect) return;

        var tmdbId = item.ProviderIds.TryGetValue("Tmdb", out var id) ? id : null;
        if (string.IsNullOrEmpty(tmdbId))
        {
            _logger.LogWarning("No TMDb ID for {Title}, cannot log", item.Name);
            _store.AddActivity(userId, $"Skipped {item.Name}: no TMDb ID in Jellyfin", false);
            return;
        }

        a = await EnsureListsAsync(a) ?? a;

        var now = DateTime.UtcNow;
        var history = await _repo.MovieHistoryAsync(a, tmdbId);
        if (history.Completed && history.LastWatched is { } last && now - last < SameViewing)
        {
            _logger.LogInformation("{Title} was logged for {Handle} at {Last:u}, same viewing, skipping", item.Name, a.Handle, last);
            return;
        }

        string? posterUrl = null, backdropUrl = null, imdbId = null, director = null;
        if (!string.IsNullOrEmpty(TmdbKey))
        {
            var tmdb = await _tmdb.FetchTmdbMovieAsync(tmdbId, TmdbKey);
            if (tmdb != null)
            {
                posterUrl = tmdb.PosterUrl;
                backdropUrl = tmdb.BackdropUrl;
                imdbId = tmdb.ImdbId;
                director = tmdb.Director;
            }
        }

        var watch = new PendingMovieWatch
        {
            JellyfinUserId = userId,
            Title = item.Name,
            Year = item.ProductionYear,
            TmdbId = tmdbId,
            ReleaseDate = item.PremiereDate?.ToString("yyyy-MM-dd"),
            Genres = item.Genres?.ToList() ?? new List<string>(),
            Director = director,
            PosterUrl = posterUrl,
            BackdropUrl = backdropUrl,
            ImdbId = imdbId,
            WatchedAt = now,
            LogRkey = TealRepository.NewTid(now),
            IsRevisit = history.InList,
        };

        // Not completed: the PDS could not be read, so a post would likely fail too. Queue it.
        if (!history.Completed || !await PostMovieAsync(a, watch, history.InList))
        {
            _logger.LogError("Failed to log {Title} for {Handle}, queued for retry", item.Name, a.Handle);
            _retryQueue.Enqueue(watch);
            _store.AddActivity(userId, $"{item.Name}: could not post yet, will retry", false);
        }
    }

    /// <summary>
    /// Writes one viewing: the log first, then (when the movie is not in Watched Movies yet) the list
    /// item that points at it. On success, removes the movie from the Movie Watchlist.
    /// </summary>
    private async Task<bool> PostMovieAsync(AtmosphereAccount a, PendingMovieWatch w, bool inList)
    {
        if (string.IsNullOrEmpty(a.WatchedMoviesListUri) && !inList)
        {
            _logger.LogError("No Watched Movies list for {Handle}. Open PopFeed once so it creates the lists", a.Handle);
            return false;
        }

        Dictionary<string, object>? poster = null;
        if (!string.IsNullOrEmpty(w.PosterUrl)) poster = await _repo.UploadBlobAsync(a, w.PosterUrl);

        string? logUri = null;
        if (!string.IsNullOrEmpty(w.LogRkey))
        {
            if (!await _repo.WriteMovieLogAsync(a, w.LogRkey, w, w.IsRevisit, poster)) return false;
            logUri = _repo.LogUri(a, w.LogRkey);
        }

        if (!inList)
        {
            var ok = await _repo.LogMovieWatchAsync(a, w.Title, w.TmdbId, w.ReleaseDate, w.Genres, w.Director,
                w.PosterUrl, w.BackdropUrl, w.ImdbId, w.WatchedAt, poster, logUri);
            if (!ok) return false;
        }

        _logger.LogInformation("Logged {Title} ({Year}) for {Handle}{Again}", w.Title, w.Year, a.Handle, w.IsRevisit ? " (rewatch)" : string.Empty);
        _store.AddActivity(a.JellyfinUserId, w.IsRevisit ? $"Watched {w.Title} again" : $"Watched {w.Title}", true);

        if (!string.IsNullOrEmpty(a.MovieWatchlistUri))
            await RemoveFromWatchlistAsync(a, w.TmdbId, w.Title, a.MovieWatchlistUri, "movie_watchlist");

        return true;
    }

    public async Task RetryQueuedWatchesAsync()
    {
        if (_retryQueue.Count == 0) return;

        var stuck = new HashSet<Guid>();
        foreach (var watch in _retryQueue.GetDue())
        {
            if (stuck.Contains(watch.JellyfinUserId)) continue;

            var a = _store.Get(watch.JellyfinUserId);
            if (a == null || !a.SyncMovies)
            {
                _logger.LogInformation("Dropping {Title} from the retry queue: the user has no account or turned movies off", watch.Title);
                _retryQueue.Remove(watch.Id);
                continue;
            }

            if (a.NeedsReconnect)
            {
                // Keep it until the user connects again (or it ages out).
                stuck.Add(a.JellyfinUserId);
                continue;
            }

            a = await EnsureListsAsync(a) ?? a;

            var history = await _repo.MovieHistoryAsync(a, watch.TmdbId);

            // Queued before 2.3: no log key. The list item is all it wrote, so if it is there, it landed.
            if (history.Completed && string.IsNullOrEmpty(watch.LogRkey) && history.InList)
            {
                _logger.LogInformation("{Title} is already on the PDS, dropping it from the retry queue", watch.Title);
                _retryQueue.Remove(watch.Id);
                continue;
            }

            // With a log key the writes are safe to repeat: the log has a fixed key, and the list item
            // is only made when the movie is not in the list yet.
            if (history.Completed && await PostMovieAsync(a, watch, history.InList))
            {
                _retryQueue.Remove(watch.Id);
                continue;
            }

            // This user's PDS is probably still down: count the attempt and try their other watches later.
            _retryQueue.MarkFailed(watch.Id);
            stuck.Add(a.JellyfinUserId);
        }
    }

    // ======================== TV SHOWS ========================

    public async Task OnTvPlaybackDetectedAsync(Guid userId, BaseItem item, bool isFinished)
    {
        if (item is not Episode episode) return;

        var a = _store.Get(userId);
        if (a == null || !a.SyncTvShows || a.NeedsReconnect) return;

        var showName = episode.SeriesName ?? episode.Series?.Name ?? "Unknown";
        // The TMDb ID lives on the Series, not the Episode
        var tmdbId = episode.Series?.ProviderIds.TryGetValue("Tmdb", out var seriesId) == true ? seriesId : null;
        if (string.IsNullOrEmpty(tmdbId))
        {
            _logger.LogWarning("No TMDb ID for TV show {Series}, skipping", showName);
            return;
        }

        a = await EnsureListsAsync(a) ?? a;
        if (!a.HasTvLists)
        {
            _logger.LogWarning("TV lists not found for {Handle}. Open PopFeed once so it creates them", a.Handle);
            return;
        }

        var seasonNumber = episode.ParentIndexNumber ?? 0;
        var episodeNumber = episode.IndexNumber ?? 0;
        var imdbId = episode.ProviderIds.TryGetValue("Imdb", out var imdb) ? imdb : null;
        var genres = episode.Series?.Genres?.ToList() ?? episode.Genres?.ToList() ?? new List<string>();

        _logger.LogDebug("TV detection for {Handle}: {Show} S{Season}E{Episode} isFinished={IsFinished}",
            a.Handle, showName, seasonNumber, episodeNumber, isFinished);

        if (isFinished)
            await HandleEpisodeFinishedAsync(a, tmdbId, showName, imdbId, genres, seasonNumber, episodeNumber);
        else
            await HandleEpisodeStartedAsync(a, tmdbId, showName, imdbId, genres);
    }

    private async Task HandleEpisodeStartedAsync(AtmosphereAccount a, string tmdbId, string showName, string? imdbId, List<string> genres)
    {
        // In the watched list: a new season or a rewatch. Move it back to currently watching.
        var watchedRecordUri = await _repo.FindItemInListAsync(a, tmdbId, a.WatchedTvShowsListUri);
        if (!string.IsNullOrEmpty(watchedRecordUri))
        {
            _logger.LogInformation("{Show} is in {Handle}'s watched list, moving back to currently watching", showName, a.Handle);

            // Create in currently watching FIRST, then delete the old watched record
            if (await CreateShowItemAsync(a, a.CurrentlyWatchingTvShowsListUri, "currently_watching_tv_shows", showName, tmdbId, imdbId, genres))
            {
                await _repo.DeleteListItemAsync(a, watchedRecordUri);
                _store.AddActivity(a.JellyfinUserId, $"Watching {showName} again", true);
                if (!string.IsNullOrEmpty(a.TvShowWatchlistUri))
                    await RemoveFromWatchlistAsync(a, tmdbId, showName, a.TvShowWatchlistUri, "tv_show_watchlist");
            }
            else
            {
                _logger.LogError("Failed to create currently_watching entry for {Show}, watched record kept", showName);
            }

            return;
        }

        if (!string.IsNullOrEmpty(await _repo.FindItemInListAsync(a, tmdbId, a.CurrentlyWatchingTvShowsListUri)))
        {
            _logger.LogDebug("{Show} already in currently watching", showName);
            return;
        }

        _logger.LogInformation("{Show} is new for {Handle}, adding to currently watching", showName, a.Handle);
        if (await CreateShowItemAsync(a, a.CurrentlyWatchingTvShowsListUri, "currently_watching_tv_shows", showName, tmdbId, imdbId, genres))
            _store.AddActivity(a.JellyfinUserId, $"Started {showName}", true);

        if (!string.IsNullOrEmpty(a.TvShowWatchlistUri))
            await RemoveFromWatchlistAsync(a, tmdbId, showName, a.TvShowWatchlistUri, "tv_show_watchlist");
    }

    private async Task HandleEpisodeFinishedAsync(
        AtmosphereAccount a, string tmdbId, string showName, string? imdbId, List<string> genres, int seasonNumber, int episodeNumber)
    {
        var currentRecordUri = await _repo.FindItemInListAsync(a, tmdbId, a.CurrentlyWatchingTvShowsListUri);
        if (string.IsNullOrEmpty(currentRecordUri))
        {
            _logger.LogDebug("{Show} not in currently watching, nothing to do", showName);
            return;
        }

        var seasonData = await _tmdb.FetchTmdbSeasonAsync(tmdbId, seasonNumber, TmdbKey);
        if (seasonData == null)
        {
            _logger.LogWarning("Could not fetch season data for {Show} S{Season}", showName, seasonNumber);
            return;
        }

        if (episodeNumber != seasonData.EpisodeCount)
        {
            _logger.LogDebug("Episode {E} not last (season has {Count} eps)", episodeNumber, seasonData.EpisodeCount);
            return;
        }

        var airedEpisode = seasonData.Episodes.FirstOrDefault(e => e.EpisodeNumber == episodeNumber);
        if (airedEpisode?.AirDate != null && DateTime.TryParse(airedEpisode.AirDate, out var airedDate) && airedDate > DateTime.UtcNow)
        {
            _logger.LogInformation("Last episode of {Show} S{Season} has not aired yet ({AirDate}), keeping", showName, seasonNumber, airedEpisode.AirDate);
            return;
        }

        _logger.LogInformation("{Handle} finished {Show} S{Season}, moving to watched", a.Handle, showName, seasonNumber);

        // Create in watched FIRST, then delete the old currently_watching record
        if (await CreateShowItemAsync(a, a.WatchedTvShowsListUri, "watched_tv_shows", showName, tmdbId, imdbId, genres))
        {
            await _repo.DeleteListItemAsync(a, currentRecordUri);
            _store.AddActivity(a.JellyfinUserId, $"Finished {showName} season {seasonNumber}", true);
        }
        else
        {
            _logger.LogError("Failed to create watched entry for {Show}, currently_watching record kept", showName);
        }
    }

    private async Task<bool> CreateShowItemAsync(
        AtmosphereAccount a, string listUri, string listType, string showName, string tmdbId, string? imdbId, List<string> genres)
    {
        var tmdb = await _tmdb.FetchTmdbTvShowAsync(tmdbId, TmdbKey);
        Dictionary<string, object>? posterBlob = null;
        if (tmdb?.PosterUrl != null)
            posterBlob = await _repo.UploadBlobAsync(a, tmdb.PosterUrl);

        return await _repo.CreateTvShowListItemAsync(
            a, listUri, listType, showName, tmdbId, imdbId,
            tmdb?.FirstAirDate, genres, tmdb?.MainCredit, tmdb?.MainCreditRole,
            tmdb?.PosterUrl, tmdb?.BackdropUrl, posterBlob);
    }

    // ======================== WATCHLIST HELPERS ========================

    private async Task RemoveFromWatchlistAsync(AtmosphereAccount a, string tmdbId, string itemName, string watchlistUri, string watchlistName)
    {
        try
        {
            var recordUri = await _repo.FindItemInListAsync(a, tmdbId, watchlistUri);
            if (!string.IsNullOrEmpty(recordUri))
            {
                await _repo.DeleteListItemAsync(a, recordUri);
                _logger.LogInformation("Removed {Item} from {List}", itemName, watchlistName);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove {Item} from {List} (non-critical)", itemName, watchlistName);
        }
    }
}
