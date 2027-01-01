using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Reads and writes PopFeed records (social.popfeed.feed.list / listItem / log) in one user's repo.
/// All network calls go through PdsClient, which owns auth, DPoP and the refresh-and-retry loop.
/// </summary>
public partial class PopFeedRepository
{
    private const string ListCollection = "social.popfeed.feed.list";
    private const string ListItemCollection = "social.popfeed.feed.listItem";
    public const string LogCollection = "social.popfeed.feed.log";
    private const int ListRecordsPageSize = 100;
    private const int MaxListRecordsPages = 100; // 10,000 records, a safety stop

    private readonly PdsClient _pds;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<PopFeedRepository> _logger;

    public PopFeedRepository(PdsClient pds, IHttpClientFactory http, ILogger<PopFeedRepository> logger)
    {
        _pds = pds;
        _http = http;
        _logger = logger;
    }

    // ======================== LIST DISCOVERY ========================

    /// <summary>Finds the user's five PopFeed lists. Null if the PDS could not be read.</summary>
    public async Task<ListDiscoveryResult?> DiscoverListsAsync(AtmosphereAccount a)
    {
        var lists = await ListAllRecordsAsync(a, ListCollection);
        if (lists == null) return null;

        var result = new ListDiscoveryResult();
        foreach (var record in lists)
        {
            if (!record.TryGetProperty("value", out var value) || !value.TryGetProperty("listType", out var lt)) continue;
            var uri = record.TryGetProperty("uri", out var u) ? u.GetString() : null;
            if (uri == null) continue;

            switch (lt.GetString())
            {
                case "watched_movies": result.WatchedMoviesListUri ??= uri; break;
                case "currently_watching_tv_shows": result.CurrentlyWatchingListUri ??= uri; break;
                case "watched_tv_shows": result.WatchedShowsListUri ??= uri; break;
                case "movie_watchlist": result.MovieWatchlistUri ??= uri; break;
                case "tv_show_watchlist": result.TvShowWatchlistUri ??= uri; break;
            }
        }

        _logger.LogInformation(
            "PopFeed lists for {Handle}: watchedMovies={WM}, currentlyWatching={CW}, watchedShows={WS}, movieWatchlist={MW}, showWatchlist={TW}",
            a.Handle, result.WatchedMoviesListUri != null, result.CurrentlyWatchingListUri != null, result.WatchedShowsListUri != null,
            result.MovieWatchlistUri != null, result.TvShowWatchlistUri != null);
        return result;
    }

    // ======================== MOVIES ========================

    /// <summary>
    /// One dated viewing (social.popfeed.feed.log), the way the PopFeed app writes it: every watch,
    /// a rewatch too, is its own record. The record key is fixed by the caller, so a retry never
    /// writes it twice: when the create fails, the same key is read back (a lost answer = written).
    /// </summary>
    public async Task<bool> WriteMovieLogAsync(AtmosphereAccount a, string rkey, PendingMovieWatch w, bool isRevisit, Dictionary<string, object>? posterBlob)
    {
        var identifiers = new Dictionary<string, object> { ["tmdbId"] = w.TmdbId };
        if (!string.IsNullOrEmpty(w.ImdbId)) identifiers["imdbId"] = w.ImdbId;

        var log = new Dictionary<string, object>
        {
            ["$type"] = LogCollection,
            ["creativeWorkType"] = "movie",
            ["identifiers"] = identifiers,
            ["title"] = w.Title,
            // A local calendar date, as PopFeed asks; the server's time zone stands in for the viewer's.
            ["experiencedOn"] = w.WatchedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["isRevisit"] = isRevisit,
            ["createdAt"] = Timestamp(w.WatchedAt)
        };
        if (!string.IsNullOrEmpty(w.ReleaseDate)) log["releaseDate"] = w.ReleaseDate;
        if (w.Genres != null && w.Genres.Count > 0) log["genres"] = w.Genres;
        if (!string.IsNullOrEmpty(w.Director))
        {
            log["mainCredit"] = w.Director;
            log["mainCreditRole"] = "director";
        }
        if (posterBlob != null) log["poster"] = posterBlob;

        return await CreateLogAsync(a, rkey, log, w.Title);
    }

    /// <summary>
    /// One watched episode (creativeWorkType tv_episode), shaped like the PopFeed app's own episode logs:
    /// the episode's TMDb id, season and episode numbers and the series' TMDb id; the network as main credit.
    /// </summary>
    public async Task<bool> WriteEpisodeLogAsync(AtmosphereAccount a, PendingEpisodeWatch w, string? network, string? networkRole, Dictionary<string, object>? posterBlob)
    {
        var identifiers = new Dictionary<string, object>
        {
            ["seasonNumber"] = w.SeasonNumber,
            ["episodeNumber"] = w.EpisodeNumber,
            ["tmdbTvSeriesId"] = w.SeriesTmdbId
        };
        if (!string.IsNullOrEmpty(w.EpisodeTmdbId)) identifiers["tmdbId"] = w.EpisodeTmdbId;

        var log = new Dictionary<string, object>
        {
            ["$type"] = LogCollection,
            ["creativeWorkType"] = "tv_episode",
            ["identifiers"] = identifiers,
            ["title"] = w.LogTitle,
            ["experiencedOn"] = w.WatchedAt.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["isRevisit"] = w.IsRevisit,
            ["createdAt"] = Timestamp(w.WatchedAt)
        };
        if (!string.IsNullOrEmpty(w.AirDate)) log["releaseDate"] = w.AirDate;
        if (w.Genres != null && w.Genres.Count > 0) log["genres"] = w.Genres;
        if (!string.IsNullOrEmpty(network))
        {
            log["mainCredit"] = network;
            log["mainCreditRole"] = networkRole ?? "network";
        }
        if (posterBlob != null) log["poster"] = posterBlob;

        return await CreateLogAsync(a, w.LogRkey, log, w.LogTitle);
    }

    /// <summary>Creates a log under a fixed key. A key that is already there is a write that landed earlier.</summary>
    private async Task<bool> CreateLogAsync(AtmosphereAccount a, string rkey, Dictionary<string, object> log, string label)
    {
        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection = LogCollection, rkey, record = log });
        if (resp.Ok) return true;

        // No answer at all: nothing to learn now. An answer: the record may be there from an earlier try.
        if (resp.Status != 0 && await RecordExistsAsync(a, LogCollection, rkey) == true) return true;

        _logger.LogError("Writing the PopFeed log of {Title} for {Handle} failed: {Status} {Body}", label, a.Handle, resp.Status, resp.Body);
        return false;
    }

    public string LogUri(AtmosphereAccount a, string rkey) => $"at://{a.Did}/{LogCollection}/{rkey}";

    /// <summary>Null when the PDS could not be read.</summary>
    public async Task<bool?> RecordExistsAsync(AtmosphereAccount a, string collection, string rkey)
    {
        var resp = await _pds.GetAsync(a.JellyfinUserId,
            $"com.atproto.repo.getRecord?repo={Uri.EscapeDataString(a.Did)}&collection={collection}&rkey={Uri.EscapeDataString(rkey)}");
        if (resp.Ok) return true;
        return resp.Body.Contains("RecordNotFound", StringComparison.Ordinal) ? false : null;
    }

    public async Task<bool> LogMovieWatchAsync(
        AtmosphereAccount a,
        string movieTitle,
        string? tmdbId,
        string? releaseDate,
        List<string>? genres,
        string? director,
        string? posterUrl,
        string? backdropUrl,
        string? imdbId,
        DateTime? watchedAt = null,
        Dictionary<string, object>? posterBlob = null,
        string? sourceLogUri = null)
    {
        if (string.IsNullOrEmpty(a.WatchedMoviesListUri))
        {
            _logger.LogError("No Watched Movies list for {Handle}. Open PopFeed once so it creates the lists", a.Handle);
            return false;
        }

        var identifiers = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(tmdbId)) identifiers["tmdbId"] = tmdbId;
        if (!string.IsNullOrEmpty(imdbId)) identifiers["imdbId"] = imdbId;

        // A retried watch passes the time the movie was really finished.
        var now = Timestamp(watchedAt ?? DateTime.UtcNow);

        if (posterBlob == null && !string.IsNullOrEmpty(posterUrl))
            posterBlob = await UploadBlobAsync(a, posterUrl);

        // listItem: the movie is in the Watched Movies library (once, however often it is watched)
        var item = new Dictionary<string, object>
        {
            ["$type"] = ListItemCollection,
            ["identifiers"] = identifiers,
            ["creativeWorkType"] = "movie",
            ["title"] = movieTitle,
            ["listUri"] = a.WatchedMoviesListUri,
            ["listType"] = "watched_movies",
            // No completedAt: PopFeed's diary shows a list item with completedAt as an entry of its own
            // ("legacy"), next to the log, so the movie would appear twice. The log is the diary entry.
            ["addedAt"] = now
        };
        if (!string.IsNullOrEmpty(releaseDate)) item["releaseDate"] = ListDate(releaseDate);
        if (genres != null && genres.Count > 0) item["genres"] = genres;
        if (!string.IsNullOrEmpty(director))
        {
            item["mainCredit"] = director;
            item["mainCreditRole"] = "director";
        }
        if (!string.IsNullOrEmpty(posterUrl)) item["posterUrl"] = posterUrl;
        if (!string.IsNullOrEmpty(backdropUrl)) item["backdropUrl"] = backdropUrl;
        if (posterBlob != null) item["poster"] = posterBlob;
        // The viewing that put it there. PopFeed uses it to avoid a second activity for the same watch.
        if (!string.IsNullOrEmpty(sourceLogUri)) item["sourceLogUri"] = sourceLogUri;

        return await CreateRecordAsync(a, ListItemCollection, item);
    }

    /// <summary>
    /// What the user's repo knows about this movie: is it in Watched Movies, and when was it last
    /// watched (newest of the list item's completedAt and the createdAt of its logs).
    /// Completed is false when the PDS could not be read; then the rest means nothing.
    /// </summary>
    public async Task<(bool Completed, bool InList, DateTime? LastWatched)> MovieHistoryAsync(AtmosphereAccount a, string tmdbId)
    {
        var inList = false;
        DateTime? last = null;
        void Seen(JsonElement value, string field)
        {
            if (value.TryGetProperty(field, out var f) && DateTime.TryParse(ReadString(f), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) && (last == null || t > last))
                last = t;
        }

        bool SameMovie(JsonElement value) =>
            value.TryGetProperty("identifiers", out var ids) && ids.TryGetProperty("tmdbId", out var tid) &&
            string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);

        var itemsRead = await ScanAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v)) return;
            if (!v.TryGetProperty("listType", out var lt) || ReadString(lt) != "watched_movies" || !SameMovie(v)) return;
            inList = true;
            Seen(v, "completedAt");
        });
        if (!itemsRead) return (false, false, null);

        var logsRead = await ScanAsync(a, LogCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v)) return;
            if (!v.TryGetProperty("creativeWorkType", out var t) || ReadString(t) != "movie" || !SameMovie(v)) return;
            Seen(v, "createdAt");
        });
        return logsRead ? (true, inList, last) : (false, false, null);
    }

    // ======================== TV SHOWS / LISTS ========================

    /// <summary>The record URI of the item with this tmdbId in this list, or null.</summary>
    public async Task<string?> FindItemInListAsync(AtmosphereAccount a, string tmdbId, string listUri)
    {
        var (_, match) = await FindRecordAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var value)) return false;
            if (!value.TryGetProperty("listUri", out var lu) || ReadString(lu) != listUri) return false;

            return value.TryGetProperty("identifiers", out var ids) &&
                   ids.TryGetProperty("tmdbId", out var tid) &&
                   string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);
        });

        return match != null && match.Value.TryGetProperty("uri", out var u) ? u.GetString() : null;
    }

    /// <summary>
    /// The show's items in the two TV lists, read whole (with cid) so an update or a move keeps
    /// every field, the watchedEpisodes the PopFeed app keeps too. Completed is false when the PDS could not be read.
    /// </summary>
    public async Task<(bool Completed, ShowItem? Current, ShowItem? Watched)> FindShowAsync(AtmosphereAccount a, string tmdbId)
    {
        ShowItem? current = null, watched = null;
        var read = await ScanAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v) || !SameTmdbId(v, tmdbId)) return;
            var listUri = v.TryGetProperty("listUri", out var lu) ? ReadString(lu) : null;
            if (listUri == null) return;
            if (listUri == a.CurrentlyWatchingTvShowsListUri) current ??= ShowItem.From(record);
            else if (listUri == a.WatchedTvShowsListUri) watched ??= ShowItem.From(record);
        });
        return read ? (true, current, watched) : (false, null, null);
    }

    /// <summary>Every show item in the two TV lists, read whole in one pass. Completed is false when the PDS could not be read.</summary>
    public async Task<(bool Completed, List<ShowItem> Items)> ListTvShowItemsAsync(AtmosphereAccount a)
    {
        var items = new List<ShowItem>();
        var read = await ScanAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v)) return;
            var listUri = v.TryGetProperty("listUri", out var lu) ? ReadString(lu) : null;
            if (listUri == null || (listUri != a.CurrentlyWatchingTvShowsListUri && listUri != a.WatchedTvShowsListUri)) return;
            items.Add(ShowItem.From(record));
        });
        return (read, items);
    }

    /// <summary>
    /// The show's list items plus what the logs say about one episode: seen before (in watchedEpisodes
    /// or an earlier log) and when it was last logged. <paramref name="ownRkey"/> is this viewing's own log, ignored.
    /// </summary>
    public async Task<EpisodeHistory> EpisodeHistoryAsync(AtmosphereAccount a, PendingEpisodeWatch w, string? ownRkey = null)
    {
        var (found, current, watched) = await FindShowAsync(a, w.SeriesTmdbId);
        if (!found) return new EpisodeHistory();

        var history = new EpisodeHistory
        {
            Current = current,
            Watched = watched,
            SeenBefore = (current?.HasEpisode(w.SeasonNumber, w.EpisodeNumber) ?? false) ||
                         (watched?.HasEpisode(w.SeasonNumber, w.EpisodeNumber) ?? false)
        };

        var logsRead = await ScanAsync(a, LogCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v)) return;
            if (ownRkey != null && record.TryGetProperty("uri", out var u) && (u.GetString() ?? string.Empty).EndsWith("/" + ownRkey, StringComparison.Ordinal)) return;
            if (!v.TryGetProperty("creativeWorkType", out var t) || ReadString(t) != "tv_episode") return;
            if (!v.TryGetProperty("identifiers", out var ids)) return;
            if (!ids.TryGetProperty("tmdbTvSeriesId", out var sid) || ReadString(sid) != w.SeriesTmdbId) return;
            if (!ids.TryGetProperty("seasonNumber", out var s) || ReadString(s) != w.SeasonNumber.ToString(CultureInfo.InvariantCulture)) return;
            if (!ids.TryGetProperty("episodeNumber", out var e) || ReadString(e) != w.EpisodeNumber.ToString(CultureInfo.InvariantCulture)) return;

            history.SeenBefore = true;
            if (v.TryGetProperty("createdAt", out var c) && DateTime.TryParse(ReadString(c), CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at) &&
                (history.LastWatched == null || at > history.LastWatched))
                history.LastWatched = at;
        });
        history.Completed = logsRead;
        return history;
    }

    /// <summary>
    /// Replaces a list item, but only if it is still the version that was read (swapRecord). Conflict = changed
    /// in between (by the PopFeed app, say): read it again and redo the change instead of overwriting.
    /// </summary>
    public async Task<(bool Ok, bool Conflict)> PutListItemAsync(AtmosphereAccount a, ShowItem item, JsonObject value)
    {
        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.putRecord",
            new { repo = a.Did, collection = ListItemCollection, rkey = item.Rkey, record = value, swapRecord = item.Cid });
        if (resp.Ok) return (true, false);
        var conflict = resp.Body.Contains("InvalidSwap", StringComparison.Ordinal);
        if (!conflict) _logger.LogError("Updating {Uri} for {Handle} failed: {Status} {Body}", item.Uri, a.Handle, resp.Status, resp.Body);
        return (false, conflict);
    }

    public Task<bool> CreateListItemAsync(AtmosphereAccount a, JsonObject value) => CreateRecordAsync(a, ListItemCollection, value);

    public async Task<bool> CreateTvShowListItemAsync(
        AtmosphereAccount a,
        string listUri,
        string listType,
        string title,
        string? tmdbId,
        string? imdbId,
        string? releaseDate,
        List<string>? genres,
        string? mainCredit,
        string? mainCreditRole,
        string? posterUrl,
        string? backdropUrl,
        Dictionary<string, object>? posterBlob,
        List<object>? watchedEpisodes = null,
        string? sourceLogUri = null)
    {
        var identifiers = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(tmdbId)) identifiers["tmdbId"] = tmdbId;
        if (!string.IsNullOrEmpty(imdbId)) identifiers["imdbId"] = imdbId;

        var now = Timestamp(DateTime.UtcNow);
        var item = new Dictionary<string, object>
        {
            ["$type"] = ListItemCollection,
            ["identifiers"] = identifiers,
            ["creativeWorkType"] = "tv_show",
            ["title"] = title,
            ["listUri"] = listUri,
            ["listType"] = listType,
            ["addedAt"] = now
        };
        // Currently watching gets startedAt. A finished show gets no completedAt: PopFeed's diary would show
        // the show as an extra entry next to the episode logs (see LogMovieWatchAsync).
        if (listType != "watched_tv_shows") item["startedAt"] = now;
        if (watchedEpisodes != null && watchedEpisodes.Count > 0) item["watchedEpisodes"] = watchedEpisodes;
        if (!string.IsNullOrEmpty(sourceLogUri)) item["sourceLogUri"] = sourceLogUri;
        if (!string.IsNullOrEmpty(releaseDate)) item["releaseDate"] = ListDate(releaseDate);
        if (genres != null && genres.Count > 0) item["genres"] = genres;
        if (!string.IsNullOrEmpty(mainCredit)) item["mainCredit"] = mainCredit;
        if (!string.IsNullOrEmpty(mainCreditRole)) item["mainCreditRole"] = mainCreditRole;
        if (!string.IsNullOrEmpty(posterUrl)) item["posterUrl"] = posterUrl;
        if (!string.IsNullOrEmpty(backdropUrl)) item["backdropUrl"] = backdropUrl;
        if (posterBlob != null) item["poster"] = posterBlob;

        var ok = await CreateRecordAsync(a, ListItemCollection, item);
        if (ok) _logger.LogInformation("Created TV show listItem for {Title} in {ListType} for {Handle}", title, listType, a.Handle);
        return ok;
    }

    // ======================== WATCHLIST ========================

    /// <summary>What is in the user's lists, read in one pass. Null if the PDS could not be read.</summary>
    public async Task<PopFeedListState?> ReadListStateAsync(AtmosphereAccount a)
    {
        var state = new PopFeedListState();
        var read = await ScanAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var v) || !v.TryGetProperty("listType", out var lt)) return;
            if (!v.TryGetProperty("identifiers", out var ids) || !ids.TryGetProperty("tmdbId", out var t)) return;
            var tmdbId = ReadString(t);
            if (string.IsNullOrEmpty(tmdbId)) return;
            var uri = record.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty;
            var rkey = uri[(uri.LastIndexOf('/') + 1)..];
            switch (ReadString(lt))
            {
                case "watched_movies": state.Seen.Add(WatchlistKinds.Key(WatchlistKinds.Movie, tmdbId)); break;
                case "watched_tv_shows":
                case "currently_watching_tv_shows": state.Seen.Add(WatchlistKinds.Key(WatchlistKinds.TvShow, tmdbId)); break;
                case "movie_watchlist": state.Watchlist[WatchlistKinds.Key(WatchlistKinds.Movie, tmdbId)] = rkey; break;
                case "tv_show_watchlist": state.Watchlist[WatchlistKinds.Key(WatchlistKinds.TvShow, tmdbId)] = rkey; break;
            }
        });
        return read ? state : null;
    }

    /// <summary>
    /// Puts a title on a watchlist under a record key chosen up front, shaped like the PopFeed app's own
    /// watchlist items (no poster blob, no dates but addedAt). True also when an earlier try already landed.
    /// </summary>
    public async Task<bool> CreateWatchlistItemAsync(AtmosphereAccount a, string rkey, string listUri, string listType, LibraryTitle t,
        string? imdbId, string? mainCredit, string? mainCreditRole, string? posterUrl, string? backdropUrl)
    {
        var identifiers = new Dictionary<string, object> { ["tmdbId"] = t.TmdbId };
        if (!string.IsNullOrEmpty(imdbId)) identifiers["imdbId"] = imdbId;

        var item = new Dictionary<string, object>
        {
            ["$type"] = ListItemCollection,
            ["identifiers"] = identifiers,
            ["creativeWorkType"] = t.Kind,
            ["title"] = t.Title,
            ["listUri"] = listUri,
            ["listType"] = listType,
            ["addedAt"] = Timestamp(t.AddedToLibrary == default ? DateTime.UtcNow : t.AddedToLibrary)
        };
        if (!string.IsNullOrEmpty(t.ReleaseDate)) item["releaseDate"] = ListDate(t.ReleaseDate);
        if (t.Genres.Count > 0) item["genres"] = t.Genres;
        if (!string.IsNullOrEmpty(mainCredit)) item["mainCredit"] = mainCredit;
        if (!string.IsNullOrEmpty(mainCreditRole)) item["mainCreditRole"] = mainCreditRole;
        if (!string.IsNullOrEmpty(posterUrl)) item["posterUrl"] = posterUrl;
        if (!string.IsNullOrEmpty(backdropUrl)) item["backdropUrl"] = backdropUrl;

        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection = ListItemCollection, rkey, record = item });
        if (resp.Ok) return true;

        // A lost answer can mean it was written: the fixed key tells.
        if (await RecordExistsAsync(a, ListItemCollection, rkey) == true) return true;
        _logger.LogWarning("Adding {Title} to {List} for {Handle} failed: {Status} {Body}", t.Title, listType, a.Handle, resp.Status, resp.Body);
        return false;
    }

    public Task<bool> DeleteListItemByKeyAsync(AtmosphereAccount a, string rkey) =>
        DeleteListItemAsync(a, $"at://{a.Did}/{ListItemCollection}/{rkey}");

    public async Task<bool> DeleteListItemAsync(AtmosphereAccount a, string recordUri)
    {
        if (string.IsNullOrEmpty(recordUri)) return false;

        // at://did:plc:xxx/social.popfeed.feed.listItem/rkey
        var rkey = recordUri[(recordUri.LastIndexOf('/') + 1)..];
        if (string.IsNullOrEmpty(rkey)) return false;

        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.deleteRecord",
            new { repo = a.Did, collection = ListItemCollection, rkey });
        return resp.Ok;
    }

    // ======================== BLOB UPLOAD ========================

    /// <summary>Uploads a poster and returns the inner blob object PopFeed expects, or null (non-critical).</summary>
    public async Task<Dictionary<string, object>?> UploadBlobAsync(AtmosphereAccount a, string imageUrl)
    {
        if (string.IsNullOrEmpty(imageUrl)) return null;

        byte[] imageBytes;
        try
        {
            using var client = _http.CreateClient(HttpNames.Atproto);
            imageBytes = await client.GetByteArrayAsync(imageUrl);
            if (imageBytes.Length == 0) return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not download {ImageUrl}, posting without a poster blob", imageUrl);
            return null;
        }

        var mimeType = "image/jpeg";
        if (imageUrl.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) mimeType = "image/png";
        else if (imageUrl.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) mimeType = "image/webp";

        var resp = await _pds.SendAsync(a.JellyfinUserId, HttpMethod.Post, "com.atproto.repo.uploadBlob", () =>
        {
            var c = new ByteArrayContent(imageBytes);
            c.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
            return c;
        });
        if (!resp.Ok) return null;

        // { "blob": { "$type": "blob", "ref": {...}, "mimeType": "...", "size": N } }; PopFeed wants the inner object
        var json = resp.Json();
        return json.TryGetProperty("blob", out var blob)
            ? JsonSerializer.Deserialize<Dictionary<string, object>>(blob.GetRawText())
            : null;
    }

    // ======================== SHARED HELPERS ========================

    private async Task<bool> CreateRecordAsync(AtmosphereAccount a, string collection, object record)
    {
        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection, record });
        if (!resp.Ok) _logger.LogError("Writing to {Coll} for {Handle} failed: {Status} {Body}", collection, a.Handle, resp.Status, resp.Body);
        return resp.Ok;
    }

    private static bool SameTmdbId(JsonElement value, string tmdbId) =>
        value.TryGetProperty("identifiers", out var ids) && ids.TryGetProperty("tmdbId", out var tid) &&
        string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A list item's releaseDate is a datetime in PopFeed's lexicon (the app writes "1999-09-22T00:00:00.000Z").
    /// Jellyfin and TMDb give a plain date, so add midnight UTC. Anything else is passed on as it is.
    /// </summary>
    private static string ListDate(string date) =>
        DateTime.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString("yyyy-MM-dd'T'00:00:00.000'Z'", CultureInfo.InvariantCulture)
            : date;

    public static string Timestamp(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a JSON value as text. Other tools write ids such as tmdbId as a JSON number,
    /// and GetString() throws on a number, so accept strings and numbers and ignore the rest.
    /// </summary>
    internal static string? ReadString(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.GetRawText(),
        _ => null
    };

    private async Task<JsonElement?> FetchRecordsPageAsync(AtmosphereAccount a, string collection, string? cursor)
    {
        var xrpc = $"com.atproto.repo.listRecords?repo={Uri.EscapeDataString(a.Did)}&collection={collection}&limit={ListRecordsPageSize}";
        if (!string.IsNullOrEmpty(cursor)) xrpc += $"&cursor={Uri.EscapeDataString(cursor)}";

        var resp = await _pds.GetAsync(a.JellyfinUserId, xrpc);
        return resp.Ok ? resp.Json() : null;
    }

    /// <summary>
    /// Pages through a whole collection and returns the first record the predicate accepts.
    /// Completed is false if a page failed before a match was found (the answer is unknown, not "absent").
    /// </summary>
    private async Task<(bool Completed, JsonElement? Match)> FindRecordAsync(
        AtmosphereAccount a, string collection, Func<JsonElement, bool> isMatch)
    {
        string? cursor = null;
        for (var page = 0; page < MaxListRecordsPages; page++)
        {
            var json = await FetchRecordsPageAsync(a, collection, cursor);
            if (json == null) return (false, null);

            if (json.Value.TryGetProperty("records", out var records))
            {
                foreach (var record in records.EnumerateArray())
                {
                    if (isMatch(record)) return (true, record);
                }
            }

            var next = json.Value.TryGetProperty("cursor", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(next) || next == cursor) return (true, null);
            cursor = next;
        }

        _logger.LogWarning("Stopped paging {Coll} after {Pages} pages without a match", collection, MaxListRecordsPages);
        return (false, null);
    }

    /// <summary>Hands every record of a collection to <paramref name="visit"/>. False if a page could not be read.</summary>
    private async Task<bool> ScanAsync(AtmosphereAccount a, string collection, Action<JsonElement> visit)
    {
        string? cursor = null;
        for (var page = 0; page < MaxListRecordsPages; page++)
        {
            var json = await FetchRecordsPageAsync(a, collection, cursor);
            if (json == null) return false;

            if (json.Value.TryGetProperty("records", out var records))
            {
                foreach (var record in records.EnumerateArray()) visit(record);
            }

            var next = json.Value.TryGetProperty("cursor", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(next) || next == cursor) return true;
            cursor = next;
        }

        _logger.LogWarning("Stopped reading {Coll} after {Pages} pages", collection, MaxListRecordsPages);
        return true;
    }

    private async Task<List<JsonElement>?> ListAllRecordsAsync(AtmosphereAccount a, string collection)
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        for (var page = 0; page < MaxListRecordsPages; page++)
        {
            var json = await FetchRecordsPageAsync(a, collection, cursor);
            if (json == null) return page == 0 ? null : all;

            if (json.Value.TryGetProperty("records", out var records))
                all.AddRange(records.EnumerateArray());

            var next = json.Value.TryGetProperty("cursor", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(next) || next == cursor) return all;
            cursor = next;
        }

        return all;
    }
}
