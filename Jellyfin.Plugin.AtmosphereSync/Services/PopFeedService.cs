using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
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
/// A finished episode is a log plus the episode in the show's watchedEpisodes.
/// </summary>
public class PopFeedService : IPopFeedService
{
    private static readonly TimeSpan ListRecheck = TimeSpan.FromHours(1);

    /// <summary>A movie finished again within this time is the same viewing (a replayed ending, a second stop event),
    /// unless the user started it again from the beginning in between (see FreshStarts).</summary>
    public static readonly TimeSpan SameViewing = TimeSpan.FromHours(12);

    private readonly PopFeedRepository _repo;
    private readonly TmdbService _tmdb;
    private readonly AccountStore _store;
    private readonly WatchRetryQueue _retryQueue;
    private readonly EpisodeRetryQueue _episodeQueue;
    private readonly ILogger<PopFeedService> _logger;

    public PopFeedService(PopFeedRepository repo, TmdbService tmdb, AccountStore store, WatchRetryQueue retryQueue,
        EpisodeRetryQueue episodeQueue, ILogger<PopFeedService> logger)
    {
        _repo = repo;
        _tmdb = tmdb;
        _store = store;
        _retryQueue = retryQueue;
        _episodeQueue = episodeQueue;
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
        if (history.Completed && history.LastWatched is { } last && now - last < SameViewing && !FreshStarts.StartedSince(userId, item.Id, last))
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

    /// <summary>Retries queued movie watches, then queued episodes.</summary>
    public async Task RetryQueuedWatchesAsync()
    {
        await RetryQueuedMoviesAsync();
        await RetryQueuedEpisodesAsync();
    }

    private async Task RetryQueuedMoviesAsync()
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
    //
    // Like the PopFeed app: every finished episode is a log (tv_episode) and is added to the show's
    // watchedEpisodes. The show itself sits in Currently Watching, and moves to Watched TV Shows when the
    // last aired episode of a season is finished. A move copies the whole record, so nothing the app
    // stored on it is lost.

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

        // The show's IMDb id, not the episode's (each episode has its own).
        var seriesImdbId = episode.Series?.ProviderIds.TryGetValue("Imdb", out var imdb) == true ? imdb : null;
        var genres = episode.Series?.Genres?.ToList() ?? episode.Genres?.ToList() ?? new List<string>();

        _logger.LogDebug("TV detection for {Handle}: {Show} S{Season}E{Episode} isFinished={IsFinished}",
            a.Handle, showName, episode.ParentIndexNumber, episode.IndexNumber, isFinished);

        if (!isFinished)
        {
            await HandleEpisodeStartedAsync(a, tmdbId, showName, seriesImdbId, genres);
            return;
        }

        if (episode.IndexNumber == null)
        {
            _logger.LogWarning("{Show}: the episode has no number in Jellyfin, cannot log it", showName);
            return;
        }

        var now = DateTime.UtcNow;
        var watch = new PendingEpisodeWatch
        {
            JellyfinUserId = a.JellyfinUserId,
            ShowName = showName,
            SeriesTmdbId = tmdbId,
            SeriesImdbId = seriesImdbId,
            Genres = genres,
            SeasonNumber = episode.ParentIndexNumber ?? 1,
            EpisodeNumber = episode.IndexNumber.Value,
            EpisodeTmdbId = episode.ProviderIds.TryGetValue("Tmdb", out var epTmdb) ? epTmdb : null,
            EpisodeName = episode.Name,
            AirDate = episode.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            WatchedAt = now,
            LogRkey = TealRepository.NewTid(now),
        };

        var history = await _repo.EpisodeHistoryAsync(a, watch);
        if (history.Completed && history.LastWatched is { } last && now - last < SameViewing && !FreshStarts.StartedSince(a.JellyfinUserId, episode.Id, last))
        {
            _logger.LogInformation("{Episode} was logged for {Handle} at {Last:u}, same viewing, skipping", watch.Label, a.Handle, last);
            return;
        }

        watch.IsRevisit = history.SeenBefore;

        // Not completed: the PDS could not be read, so a post would likely fail too. Queue it.
        if (!history.Completed || !await PostEpisodeAsync(a, watch, history))
        {
            _logger.LogError("Failed to log {Episode} for {Handle}, queued for retry", watch.Label, a.Handle);
            _episodeQueue.Enqueue(watch);
            _store.AddActivity(a.JellyfinUserId, $"{watch.Label}: could not post yet, will retry", false);
        }
    }

    /// <summary>
    /// Writes one finished episode: the log, the episode on the show, and the move to Watched TV Shows
    /// after the last aired episode of a season. Every step can run again safely, so a retry redoes it whole.
    /// </summary>
    private async Task<bool> PostEpisodeAsync(AtmosphereAccount a, PendingEpisodeWatch w, EpisodeHistory history)
    {
        TmdbTvShowResult? show = null;
        TmdbSeasonResult? season = null;
        if (!string.IsNullOrEmpty(TmdbKey))
        {
            show = await _tmdb.FetchTmdbTvShowAsync(w.SeriesTmdbId, TmdbKey);
            season = await _tmdb.FetchTmdbSeasonAsync(w.SeriesTmdbId, w.SeasonNumber, TmdbKey);
            var info = season?.Episodes.FirstOrDefault(e => e.EpisodeNumber == w.EpisodeNumber);
            if (info != null)
            {
                w.EpisodeTmdbId ??= info.TmdbId;
                w.AirDate ??= info.AirDate;
                if (!string.IsNullOrEmpty(info.Name)) w.EpisodeName = info.Name;
            }
        }

        Dictionary<string, object>? poster = null;
        if (!string.IsNullOrEmpty(show?.PosterUrl)) poster = await _repo.UploadBlobAsync(a, show.PosterUrl);

        if (!await _repo.WriteEpisodeLogAsync(a, w, show?.MainCredit, show?.MainCreditRole, poster)) return false;
        var logUri = _repo.LogUri(a, w.LogRkey);

        if (!await MarkEpisodeAsync(a, w, history, logUri, show, poster)) return false;

        _logger.LogInformation("Logged {Episode} for {Handle}{Again}", w.Label, a.Handle, w.IsRevisit ? " (rewatch)" : string.Empty);
        _store.AddActivity(a.JellyfinUserId, w.IsRevisit ? $"Watched {w.Label} again" : $"Watched {w.Label}", true);

        return await FinishSeasonIfLastAsync(a, w, season, logUri);
    }

    /// <summary>
    /// Adds the episode to the show's watchedEpisodes and points sourceLogUri at its log. The show goes
    /// into Currently Watching if it is in neither TV list. A change made meanwhile (swapRecord conflict)
    /// is read again and the episode added to that, never overwritten.
    /// </summary>
    private async Task<bool> MarkEpisodeAsync(AtmosphereAccount a, PendingEpisodeWatch w, EpisodeHistory history, string logUri,
        TmdbTvShowResult? show, Dictionary<string, object>? poster)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0)
            {
                history = await _repo.EpisodeHistoryAsync(a, w, w.LogRkey);
                if (!history.Completed) return false;
            }

            var item = history.Current ?? history.Watched;
            if (item == null)
            {
                var entry = new Dictionary<string, object> { ["seasonNumber"] = w.SeasonNumber, ["episodeNumber"] = w.EpisodeNumber };
                if (!string.IsNullOrEmpty(w.EpisodeTmdbId)) entry["tmdbId"] = w.EpisodeTmdbId;

                var created = await _repo.CreateTvShowListItemAsync(a, a.CurrentlyWatchingTvShowsListUri, "currently_watching_tv_shows",
                    w.ShowName, w.SeriesTmdbId, w.SeriesImdbId ?? show?.ImdbId, show?.FirstAirDate, w.Genres, show?.MainCredit,
                    show?.MainCreditRole, show?.PosterUrl, show?.BackdropUrl, poster, new List<object> { entry }, logUri);
                if (!created) return false;

                _store.AddActivity(a.JellyfinUserId, $"Started {w.ShowName}", true);
                if (!string.IsNullOrEmpty(a.TvShowWatchlistUri))
                    await RemoveFromWatchlistAsync(a, w.SeriesTmdbId, w.ShowName, a.TvShowWatchlistUri, "tv_show_watchlist");
                return true;
            }

            var value = (JsonObject)item.Value.DeepClone();
            var added = ShowItem.AddEpisode(value, w.SeasonNumber, w.EpisodeNumber, w.EpisodeTmdbId);
            if (!added && value["sourceLogUri"]?.ToString() == logUri) return true; // done by an earlier try
            value["sourceLogUri"] = logUri;

            var (ok, conflict) = await _repo.PutListItemAsync(a, item, value);
            if (ok) return true;
            if (!conflict) return false;
            _logger.LogInformation("{Show} changed on the PDS while marking {Episode}, reading it again", w.ShowName, w.Label);
        }

        return false;
    }

    /// <summary>After the last aired episode of a season, moves the show from Currently Watching to Watched TV Shows.</summary>
    private async Task<bool> FinishSeasonIfLastAsync(AtmosphereAccount a, PendingEpisodeWatch w, TmdbSeasonResult? season, string logUri)
    {
        if (season == null)
        {
            _logger.LogDebug("No season data for {Show} S{Season}, cannot tell if it is finished", w.ShowName, w.SeasonNumber);
            return true;
        }

        if (w.EpisodeNumber != season.EpisodeCount)
        {
            _logger.LogDebug("Episode {E} not last (season has {Count} eps)", w.EpisodeNumber, season.EpisodeCount);
            return true;
        }

        var aired = season.Episodes.FirstOrDefault(e => e.EpisodeNumber == w.EpisodeNumber);
        if (aired?.AirDate != null && DateTime.TryParse(aired.AirDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var airedDate) && airedDate > DateTime.UtcNow)
        {
            _logger.LogInformation("Last episode of {Show} S{Season} has not aired yet ({AirDate}), keeping", w.ShowName, w.SeasonNumber, aired.AirDate);
            return true;
        }

        var (found, current, watched) = await _repo.FindShowAsync(a, w.SeriesTmdbId);
        if (!found) return false;
        if (current == null) return true; // not in Currently Watching (already moved by an earlier try)

        _logger.LogInformation("{Handle} finished {Show} S{Season}, moving to watched", a.Handle, w.ShowName, w.SeasonNumber);
        if (!await MoveShowAsync(a, current, watched, a.WatchedTvShowsListUri, "watched_tv_shows", logUri))
        {
            _logger.LogError("Failed to create watched entry for {Show}, currently_watching record kept", w.ShowName);
            return false;
        }

        _store.AddActivity(a.JellyfinUserId, $"Finished {w.ShowName} season {w.SeasonNumber}", true);
        return true;
    }

    private async Task HandleEpisodeStartedAsync(AtmosphereAccount a, string tmdbId, string showName, string? imdbId, List<string> genres)
    {
        var (found, current, watched) = await _repo.FindShowAsync(a, tmdbId);
        if (!found)
        {
            _logger.LogWarning("Could not read {Handle}'s TV lists, {Show} not updated", a.Handle, showName);
            return;
        }

        // In the watched list: a new season or a rewatch. Move it back to currently watching.
        if (watched != null)
        {
            _logger.LogInformation("{Show} is in {Handle}'s watched list, moving back to currently watching", showName, a.Handle);
            if (await MoveShowAsync(a, watched, current, a.CurrentlyWatchingTvShowsListUri, "currently_watching_tv_shows", null))
            {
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

        if (current != null)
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

    /// <summary>
    /// Moves a show to another TV list: a copy of the whole record (watchedEpisodes and all) is created
    /// there first, then the old one is deleted. If the show is already in the target list (an earlier
    /// try, or the PopFeed app), the episodes are merged into that item and the old one is deleted.
    /// </summary>
    private async Task<bool> MoveShowAsync(AtmosphereAccount a, ShowItem from, ShowItem? existing, string toListUri, string toListType, string? sourceLogUri)
    {
        var now = PopFeedRepository.Timestamp(DateTime.UtcNow);

        if (existing != null)
        {
            var merged = (JsonObject)existing.Value.DeepClone();
            var changed = false;
            foreach (var (s, e, id) in ShowItem.EpisodesOf(from.Value))
                changed |= ShowItem.AddEpisode(merged, s, e, id);
            if (sourceLogUri != null && merged["sourceLogUri"]?.ToString() != sourceLogUri)
            {
                merged["sourceLogUri"] = sourceLogUri;
                changed = true;
            }

            if (changed && !(await _repo.PutListItemAsync(a, existing, merged)).Ok) return false;
            return await _repo.DeleteListItemAsync(a, from.Uri);
        }

        var value = (JsonObject)from.Value.DeepClone();
        value["listUri"] = toListUri;
        value["listType"] = toListType;
        value["addedAt"] = now;
        // No completedAt on a finished show: PopFeed's diary would list it as an extra entry next to the episode logs.
        value.Remove("completedAt");
        if (toListType != "watched_tv_shows") value["startedAt"] = now;
        if (sourceLogUri != null) value["sourceLogUri"] = sourceLogUri;

        // Create in the new list FIRST, then delete the old record
        if (!await _repo.CreateListItemAsync(a, value)) return false;
        await _repo.DeleteListItemAsync(a, from.Uri); // if this fails, the next move merges the two
        return true;
    }

    private async Task<bool> CreateShowItemAsync(
        AtmosphereAccount a, string listUri, string listType, string showName, string tmdbId, string? imdbId, List<string> genres)
    {
        var tmdb = string.IsNullOrEmpty(TmdbKey) ? null : await _tmdb.FetchTmdbTvShowAsync(tmdbId, TmdbKey);
        Dictionary<string, object>? posterBlob = null;
        if (tmdb?.PosterUrl != null)
            posterBlob = await _repo.UploadBlobAsync(a, tmdb.PosterUrl);

        return await _repo.CreateTvShowListItemAsync(
            a, listUri, listType, showName, tmdbId, imdbId ?? tmdb?.ImdbId,
            tmdb?.FirstAirDate, genres, tmdb?.MainCredit, tmdb?.MainCreditRole,
            tmdb?.PosterUrl, tmdb?.BackdropUrl, posterBlob);
    }

    public async Task<EpisodeFillResult> FillWatchedEpisodesAsync(AtmosphereAccount a, Func<string, IReadOnlyList<PlayedEpisode>> playedEpisodes, CancellationToken token)
    {
        var result = new EpisodeFillResult();
        a = await EnsureListsAsync(a) ?? a;
        if (!a.HasTvLists) return result;

        var (read, items) = await _repo.ListTvShowItemsAsync(a);
        if (!read)
        {
            _logger.LogWarning("Could not read {Handle}'s TV lists, episodes not filled in", a.Handle);
            return result;
        }

        foreach (var first in items)
        {
            token.ThrowIfCancellationRequested();
            var tmdbId = first.Value["identifiers"]?["tmdbId"]?.ToString();
            if (string.IsNullOrEmpty(tmdbId)) continue;

            result.ShowsChecked++;
            var played = playedEpisodes(tmdbId);
            if (played.Count == 0) continue;

            var item = first;
            var done = false;
            for (var attempt = 0; attempt < 3 && !done; attempt++)
            {
                var value = (JsonObject)item.Value.DeepClone();
                var added = played.Count(p => ShowItem.AddEpisode(value, p.Season, p.Episode, p.TmdbId));
                if (added == 0) { done = true; break; }

                var (ok, conflict) = await _repo.PutListItemAsync(a, item, value);
                if (ok)
                {
                    result.ShowsUpdated++;
                    result.EpisodesAdded += added;
                    done = true;
                    break;
                }

                if (!conflict) break;

                // Changed meanwhile (the PopFeed app): read this item again and add to that.
                var (again, fresh) = await _repo.ListTvShowItemsAsync(a);
                var same = again ? fresh.FirstOrDefault(x => x.Uri == item.Uri) : null;
                if (same == null) { done = again; break; } // read and gone (moved or deleted): nothing to fill
                item = same;
            }

            if (!done) result.ShowsFailed++;
        }

        result.Completed = true;
        _logger.LogInformation("Filled in watched episodes for {Handle}: {Added} episodes on {Updated} of {Checked} shows, {Failed} failed",
            a.Handle, result.EpisodesAdded, result.ShowsUpdated, result.ShowsChecked, result.ShowsFailed);
        if (result.EpisodesAdded > 0)
            _store.AddActivity(a.JellyfinUserId, $"Filled in {result.EpisodesAdded} watched episodes on {result.ShowsUpdated} shows", true);
        return result;
    }

    public async Task RetryQueuedEpisodesAsync()
    {
        if (_episodeQueue.Count == 0) return;

        var stuck = new HashSet<Guid>();
        foreach (var watch in _episodeQueue.GetDue())
        {
            if (stuck.Contains(watch.JellyfinUserId)) continue;

            var a = _store.Get(watch.JellyfinUserId);
            if (a == null || !a.SyncTvShows)
            {
                _logger.LogInformation("Dropping {Episode} from the retry queue: the user has no account or turned TV off", watch.Label);
                _episodeQueue.Remove(watch.Id);
                continue;
            }

            if (a.NeedsReconnect)
            {
                stuck.Add(a.JellyfinUserId);
                continue;
            }

            a = await EnsureListsAsync(a) ?? a;
            if (a.HasTvLists)
            {
                var history = await _repo.EpisodeHistoryAsync(a, watch, watch.LogRkey);
                if (history.Completed && await PostEpisodeAsync(a, watch, history))
                {
                    _episodeQueue.Remove(watch.Id);
                    continue;
                }
            }

            _episodeQueue.MarkFailed(watch.Id);
            stuck.Add(a.JellyfinUserId);
        }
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
