using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Reads and writes PopFeed records (social.popfeed.feed.list / listItem) in one user's repo.
/// All network calls go through PdsClient, which owns auth, DPoP and the refresh-and-retry loop.
/// </summary>
public class PopFeedRepository
{
    private const string ListCollection = "social.popfeed.feed.list";
    private const string ListItemCollection = "social.popfeed.feed.listItem";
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
        DateTime? watchedAt = null)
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

        Dictionary<string, object>? posterBlob = null;
        if (!string.IsNullOrEmpty(posterUrl))
            posterBlob = await UploadBlobAsync(a, posterUrl);

        // listItem drives PopFeed's Diary and Library
        var item = new Dictionary<string, object>
        {
            ["$type"] = ListItemCollection,
            ["identifiers"] = identifiers,
            ["creativeWorkType"] = "movie",
            ["title"] = movieTitle,
            ["listUri"] = a.WatchedMoviesListUri,
            ["listType"] = "watched_movies",
            ["addedAt"] = now,
            // The PopFeed app writes completedAt for every watched title.
            ["completedAt"] = now
        };
        if (!string.IsNullOrEmpty(releaseDate)) item["releaseDate"] = releaseDate;
        if (genres != null && genres.Count > 0) item["genres"] = genres;
        if (!string.IsNullOrEmpty(director))
        {
            item["mainCredit"] = director;
            item["mainCreditRole"] = "Directed by";
        }
        if (!string.IsNullOrEmpty(posterUrl)) item["posterUrl"] = posterUrl;
        if (!string.IsNullOrEmpty(backdropUrl)) item["backdropUrl"] = backdropUrl;
        if (posterBlob != null) item["poster"] = posterBlob;

        return await CreateRecordAsync(a, ListItemCollection, item);
    }

    /// <summary>Null when the answer is unknown (the PDS could not be read), so callers do not post twice.</summary>
    public async Task<bool?> MovieWatchExistsAsync(AtmosphereAccount a, string? tmdbId, string movieTitle)
    {
        var (completed, match) = await FindRecordAsync(a, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var value)) return false;
            if (!value.TryGetProperty("listType", out var lt) || ReadString(lt) != "watched_movies") return false;

            if (!string.IsNullOrEmpty(tmdbId))
            {
                return value.TryGetProperty("identifiers", out var ids) &&
                       ids.TryGetProperty("tmdbId", out var tid) &&
                       string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);
            }

            return value.TryGetProperty("title", out var tp) &&
                   (ReadString(tp) ?? "").Contains(movieTitle, StringComparison.OrdinalIgnoreCase);
        });

        if (match != null) return true;
        return completed ? false : null;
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
        Dictionary<string, object>? posterBlob)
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
        // A finished show (watched list) gets completedAt like the app writes it. Currently watching does not.
        if (listType == "watched_tv_shows") item["completedAt"] = now;
        if (!string.IsNullOrEmpty(releaseDate)) item["releaseDate"] = releaseDate;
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

    private async Task<bool> CreateRecordAsync(AtmosphereAccount a, string collection, Dictionary<string, object> record)
    {
        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection, record });
        if (!resp.Ok) _logger.LogError("Writing to {Coll} for {Handle} failed: {Status} {Body}", collection, a.Handle, resp.Status, resp.Body);
        return resp.Ok;
    }

    private static string Timestamp(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads a JSON value as text. Other tools write ids such as tmdbId as a JSON number,
    /// and GetString() throws on a number, so accept strings and numbers and ignore the rest.
    /// </summary>
    private static string? ReadString(JsonElement element) => element.ValueKind switch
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
