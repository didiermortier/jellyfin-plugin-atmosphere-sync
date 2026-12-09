using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public sealed class WatchlistResult
{
    public bool Completed { get; set; }
    public int Added { get; set; }
    public int Removed { get; set; }
    public int Dismissed { get; set; }

    /// <summary>Titles still to add: the run stopped at the write limit or on a failed write.</summary>
    public int Left { get; set; }

    public override string ToString() => $"added {Added}, removed {Removed}, kept off {Dismissed}, left {Left}";
}

/// <summary>
/// One watchlist sync for one account: compares the Jellyfin library with the PopFeed lists and adds or removes
/// watchlist items (see WatchlistPlanner). Writes are paced and capped per run; the next run carries on.
/// </summary>
public class WatchlistSyncer
{
    /// <summary>Between two writes, to stay far below a PDS's write limit (Bluesky's: about 1,600 records an hour).</summary>
    public static TimeSpan WriteGap { get; set; } = TimeSpan.FromMilliseconds(400);

    /// <summary>A first run on a big library spreads over a few days instead of one burst.</summary>
    public static int MaxWritesPerRun { get; set; } = 400;

    private readonly PopFeedRepository _repo;
    private readonly TmdbService _tmdb;
    private readonly AccountStore _store;
    private readonly WatchlistStore _tracked;
    private readonly ILogger<WatchlistSyncer> _logger;

    public WatchlistSyncer(PopFeedRepository repo, TmdbService tmdb, AccountStore store, WatchlistStore tracked, ILogger<WatchlistSyncer> logger)
    {
        _repo = repo;
        _tmdb = tmdb;
        _store = store;
        _tracked = tracked;
        _logger = logger;
    }

    private static string TmdbKey => Plugin.Instance?.Configuration.TmdbApiKey ?? string.Empty;

    public async Task<WatchlistResult> SyncAsync(AtmosphereAccount a, IReadOnlyList<LibraryTitle> library, CancellationToken ct)
    {
        var result = new WatchlistResult();
        var kinds = new HashSet<string>();
        if (a.SyncMovies && !string.IsNullOrEmpty(a.MovieWatchlistUri)) kinds.Add(WatchlistKinds.Movie);
        if (a.SyncTvShows && !string.IsNullOrEmpty(a.TvShowWatchlistUri)) kinds.Add(WatchlistKinds.TvShow);
        if (kinds.Count == 0)
        {
            _logger.LogInformation("Watchlist sync for {Handle}: no watchlist found or movies and TV switched off", a.Handle);
            return result;
        }

        var lists = await _repo.ReadListStateAsync(a);
        if (lists == null)
        {
            _logger.LogWarning("Watchlist sync for {Handle}: could not read the PopFeed lists, trying again next run", a.Handle);
            return result;
        }

        var plan = WatchlistPlanner.Plan(library, lists, _tracked.Get(a.JellyfinUserId, a.Did), kinds);
        foreach (var t in plan.Forget) _tracked.Forget(a.JellyfinUserId, a.Did, t.Key);
        foreach (var t in plan.Dismiss)
        {
            _tracked.Dismiss(a.JellyfinUserId, a.Did, t.Key);
            _logger.LogInformation("{Title} was taken off the watchlist in PopFeed; it stays off", t.Title);
        }

        result.Dismissed = plan.Dismiss.Count;
        var writes = 0;
        var stopped = false;

        foreach (var t in plan.Remove)
        {
            if (writes >= MaxWritesPerRun) { stopped = true; break; }
            ct.ThrowIfCancellationRequested();
            if (writes++ > 0) await Task.Delay(WriteGap, ct);
            if (!await _repo.DeleteListItemByKeyAsync(a, t.Rkey)) { stopped = true; break; }
            _tracked.Forget(a.JellyfinUserId, a.Did, t.Key);
            result.Removed++;
        }

        var added = 0;
        if (!stopped)
        {
            foreach (var t in plan.Add)
            {
                if (writes >= MaxWritesPerRun) break;
                ct.ThrowIfCancellationRequested();
                if (writes++ > 0) await Task.Delay(WriteGap, ct);
                if (!await AddAsync(a, t)) break; // probably rate limited: the next run carries on
                added++;
            }
        }

        result.Added = added;
        result.Left = plan.Add.Count - added;
        result.Completed = true;

        if (result.Added > 0 || result.Removed > 0)
        {
            var text = result.Added > 0 && result.Removed > 0
                ? $"Watchlist: added {result.Added}, removed {result.Removed}"
                : result.Added > 0 ? $"Watchlist: added {result.Added} from your library" : $"Watchlist: removed {result.Removed}";
            if (result.Left > 0) text += $" ({result.Left} more next time)";
            _store.AddActivity(a.JellyfinUserId, text, true);
        }

        _logger.LogInformation("Watchlist sync for {Handle}: {Result}", a.Handle, result);
        return result;
    }

    private async Task<bool> AddAsync(AtmosphereAccount a, LibraryTitle t)
    {
        string? imdbId = t.ImdbId, credit = null, role = null, poster = null, backdrop = null;
        if (!string.IsNullOrEmpty(TmdbKey))
        {
            if (t.Kind == WatchlistKinds.Movie)
            {
                var m = await _tmdb.FetchTmdbMovieAsync(t.TmdbId, TmdbKey);
                if (m != null)
                {
                    imdbId = m.ImdbId ?? imdbId;
                    poster = m.PosterUrl;
                    backdrop = m.BackdropUrl;
                    if (!string.IsNullOrEmpty(m.Director)) { credit = m.Director; role = "director"; }
                }
            }
            else
            {
                var s = await _tmdb.FetchTmdbTvShowAsync(t.TmdbId, TmdbKey);
                if (s != null)
                {
                    imdbId = s.ImdbId ?? imdbId;
                    poster = s.PosterUrl;
                    backdrop = s.BackdropUrl;
                    credit = s.MainCredit;
                    role = s.MainCreditRole;
                }
            }
        }

        var movie = t.Kind == WatchlistKinds.Movie;
        var rkey = TealRepository.NewTid(DateTime.UtcNow);
        if (!await _repo.CreateWatchlistItemAsync(a, rkey, movie ? a.MovieWatchlistUri : a.TvShowWatchlistUri,
                movie ? "movie_watchlist" : "tv_show_watchlist", t, imdbId, credit, role, poster, backdrop))
            return false;

        _tracked.Track(a.JellyfinUserId, a.Did, new TrackedWatchlistItem { Key = t.Key, Rkey = rkey, Title = t.Title, AddedAt = DateTime.UtcNow });
        return true;
    }
}
