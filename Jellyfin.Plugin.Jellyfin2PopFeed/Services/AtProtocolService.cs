using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.Jellyfin2PopFeed.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Jellyfin2PopFeed.Services;

public class AtProtocolService : IAtProtocolService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<AtProtocolService> _logger;

    public AtProtocolService(HttpClient httpClient, ILogger<AtProtocolService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

    // ======================== AUTH ========================

    public async Task<AuthResult?> AuthenticateAsync(string handle, string password, string pdsHost)
    {
        var obj = new { identifier = handle, password };
        var url = $"https://{pdsHost}/xrpc/com.atproto.server.createSession";
        var content = new StringContent(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

        try
        {
            var response = await _httpClient.PostAsync(url, content);
            if (response.IsSuccessStatusCode)
            {
                var json = await JsonSerializer.DeserializeAsync<JsonElement>(await response.Content.ReadAsStreamAsync());
                return new AuthResult
                {
                    Did = json.TryGetProperty("did", out var did) ? did.GetString() : null,
                    Handle = json.TryGetProperty("handle", out var h) ? h.GetString() : null,
                    AccessToken = json.TryGetProperty("accessJwt", out var at) ? at.GetString() : null,
                    RefreshToken = json.TryGetProperty("refreshJwt", out var rt) ? rt.GetString() : null,
                    Expiry = DateTime.UtcNow.AddHours(24)
                };
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Auth error"); }
        return null;
    }

    public async Task<bool> TestConnectionAsync(PluginConfiguration config)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return false;
        var url = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.server.getSession";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolAccessToken);
                var resp = await _httpClient.SendAsync(req);
                if (resp.IsSuccessStatusCode) return true;

                // The access token lives about 2 hours. An expired one is not a dead login: refresh and retry once.
                var body = await resp.Content.ReadAsStringAsync();
                if (attempt == 0 && body.Contains("ExpiredToken") && await TryRefreshTokenAsync(config))
                    continue;
                return false;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Connection test failed");
                return false;
            }
        }
        return false;
    }

    // ======================== LIST DISCOVERY ========================

    public async Task<string?> DiscoverWatchedMoviesListAsync(PluginConfiguration config)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return null;

        var lists = await ListAllRecordsAsync(config, ListCollection);
        if (lists == null) return null;

        foreach (var record in lists)
        {
            if (!record.TryGetProperty("value", out var value)) continue;
            if (value.TryGetProperty("listType", out var listType) && listType.GetString() == "watched_movies")
            {
                var uri = record.TryGetProperty("uri", out var u) ? u.GetString() : null;
                if (uri != null)
                {
                    _logger.LogInformation("Discovered Watched Movies list: {Uri}", uri);
                    return uri;
                }
            }
        }
        return null;
    }

    public async Task<TvShowListDiscoveryResult?> DiscoverTvShowListsAsync(PluginConfiguration config)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return null;

        var lists = await ListAllRecordsAsync(config, ListCollection);
        if (lists == null) return null;

        var result = new TvShowListDiscoveryResult();

        foreach (var record in lists)
        {
            if (!record.TryGetProperty("value", out var value)) continue;
            if (!value.TryGetProperty("listType", out var listType)) continue;
            var type = listType.GetString();
            var uri = record.TryGetProperty("uri", out var u) ? u.GetString() : null;
            if (uri == null) continue;

            switch (type)
            {
                case "currently_watching_tv_shows":
                    result.CurrentlyWatchingListUri = uri;
                    _logger.LogInformation("Discovered Currently Watching Shows list: {Uri}", uri);
                    break;
                case "watched_tv_shows":
                    result.WatchedShowsListUri = uri;
                    _logger.LogInformation("Discovered Watched Shows list: {Uri}", uri);
                    break;
                case "movie_watchlist":
                    result.MovieWatchlistUri = uri;
                    _logger.LogInformation("Discovered Movie Watchlist: {Uri}", uri);
                    break;
                case "tv_show_watchlist":
                    result.TvShowWatchlistUri = uri;
                    _logger.LogInformation("Discovered Show Watchlist: {Uri}", uri);
                    break;
            }
        }

        if (result.CurrentlyWatchingListUri == null || result.WatchedShowsListUri == null ||
            result.MovieWatchlistUri == null || result.TvShowWatchlistUri == null)
        {
            _logger.LogWarning("Could not discover all TV-related lists. Found: currentlyWatching={CW}, watched={W}, movieWatchlist={MW}, tvWatchlist={TW}",
                result.CurrentlyWatchingListUri ?? "null",
                result.WatchedShowsListUri ?? "null",
                result.MovieWatchlistUri ?? "null",
                result.TvShowWatchlistUri ?? "null");
        }

        // Return whatever was found; callers keep the existing value for any list that is null.
        return result;
    }

    // ======================== TMDB ========================

    public async Task<TmdbMovieResult?> FetchTmdbMovieAsync(string tmdbId, string apiKey)
    {
        var url = $"https://api.themoviedb.org/3/movie/{tmdbId}?api_key={apiKey}&append_to_response=credits";
        try
        {
            var resp = await _httpClient.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await JsonSerializer.DeserializeAsync<JsonElement>(await resp.Content.ReadAsStreamAsync());
            var posterPath = json.TryGetProperty("poster_path", out var pp) ? pp.GetString() : null;
            var backdropPath = json.TryGetProperty("backdrop_path", out var bp) ? bp.GetString() : null;
            var imdbId = json.TryGetProperty("imdb_id", out var imdb) ? imdb.GetString() : null;

            // Extract director from credits
            string? director = null;
            if (json.TryGetProperty("credits", out var credits) &&
                credits.TryGetProperty("crew", out var crew))
            {
                foreach (var member in crew.EnumerateArray())
                {
                    if (member.TryGetProperty("job", out var job) &&
                        string.Equals(job.GetString(), "Director", StringComparison.OrdinalIgnoreCase))
                    {
                        director = member.TryGetProperty("name", out var name) ? name.GetString() : null;
                        break;
                    }
                }
            }

            return new TmdbMovieResult
            {
                PosterUrl = posterPath != null ? $"https://image.tmdb.org/t/p/original{posterPath}" : null,
                BackdropUrl = backdropPath != null ? $"https://image.tmdb.org/t/p/original{backdropPath}" : null,
                ImdbId = imdbId,
                Director = director
            };
        }
        catch (Exception ex) { _logger.LogError(ex, "Error fetching TMDB data for {TmdbId}", tmdbId); }
        return null;
    }
public async Task<TmdbTvShowResult?> FetchTmdbTvShowAsync(string tmdbId, string apiKey)
    {
        var url = $"https://api.themoviedb.org/3/tv/{tmdbId}?api_key={apiKey}&append_to_response=externalids";
        try
        {
            var resp = await _httpClient.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await JsonSerializer.DeserializeAsync<JsonElement>(await resp.Content.ReadAsStreamAsync());
            var posterPath = json.TryGetProperty("poster_path", out var pp) ? pp.GetString() : null;
            var backdropPath = json.TryGetProperty("backdrop_path", out var bp) ? bp.GetString() : null;
            var firstAirDate = json.TryGetProperty("first_air_date", out var fd) ? fd.GetString() : null;

            // Get IMDB ID from external_ids
            string? imdbId = null;
            var extUrl = $"https://api.themoviedb.org/3/tv/{tmdbId}/external_ids?api_key={apiKey}";
            try
            {
                var extResp = await _httpClient.GetAsync(extUrl);
                if (extResp.IsSuccessStatusCode)
                {
                    var extJson = await JsonSerializer.DeserializeAsync<JsonElement>(await extResp.Content.ReadAsStreamAsync());
                    imdbId = extJson.TryGetProperty("imdb_id", out var eid) ? eid.GetString() : null;
                }
            }
            catch { }

            // Get main credit (networks/creator)
            string? mainCredit = null;
            string? mainCreditRole = null;
            if (json.TryGetProperty("networks", out var networks) && networks.GetArrayLength() > 0)
            {
                var firstNetwork = networks[0];
                mainCredit = firstNetwork.TryGetProperty("name", out var n) ? n.GetString() : null;
                mainCreditRole = "Network";
            }
            else if (json.TryGetProperty("created_by", out var creators) && creators.GetArrayLength() > 0)
            {
                var firstCreator = creators[0];
                mainCredit = firstCreator.TryGetProperty("name", out var c) ? c.GetString() : null;
                mainCreditRole = "Creator";
            }

            return new TmdbTvShowResult
            {
                PosterUrl = posterPath != null ? $"https://image.tmdb.org/t/p/original{posterPath}" : null,
                BackdropUrl = backdropPath != null ? $"https://image.tmdb.org/t/p/original{backdropPath}" : null,
                ImdbId = imdbId,
                MainCredit = mainCredit,
                MainCreditRole = mainCreditRole,
                FirstAirDate = firstAirDate
            };
        }
        catch (Exception ex) { _logger.LogError(ex, "Error fetching TMDB TV data for {TmdbId}", tmdbId); }
        return null;
    }

    public async Task<TmdbSeasonResult?> FetchTmdbSeasonAsync(string tmdbId, int seasonNumber, string apiKey)
    {
        var url = $"https://api.themoviedb.org/3/tv/{tmdbId}/season/{seasonNumber}?api_key={apiKey}";
        try
        {
            var resp = await _httpClient.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;

            var json = await JsonSerializer.DeserializeAsync<JsonElement>(await resp.Content.ReadAsStreamAsync());
            var episodeCount = json.TryGetProperty("episodes", out var episodes) ? episodes.GetArrayLength() : 0;
            var result = new TmdbSeasonResult { EpisodeCount = episodeCount };

            if (episodeCount > 0 && episodes.GetArrayLength() > 0)
            {
                foreach (var ep in episodes.EnumerateArray())
                {
                    var epNum = ep.TryGetProperty("episode_number", out var en) ? en.GetInt32() : 0;
                    var airDate = ep.TryGetProperty("air_date", out var ad) ? ad.GetString() : null;
                    result.Episodes.Add(new TmdbEpisodeInfo { EpisodeNumber = epNum, AirDate = airDate });
                }
            }

            return result;
        }
        catch (Exception ex) { _logger.LogError(ex, "Error fetching TMDB season data"); }
        return null;
    }

    // ======================== MOVIES ========================

    public async Task<bool> LogMovieWatchAsync(
        PluginConfiguration config,
        string movieTitle,
        int? movieYear,
        string? tmdbId,
        string? releaseDate,
        List<string>? genres,
        string? director,
        string? posterUrl,
        string? backdropUrl,
        string? imdbId,
        DateTime? watchedAt = null)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return false;
        if (string.IsNullOrEmpty(config.WatchedMoviesListUri))
        {
            _logger.LogError("No Watched Movies list URI discovered. Authenticate again or click Save.");
            return false;
        }

        var identifiers = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(tmdbId)) identifiers["tmdbId"] = tmdbId;
        if (!string.IsNullOrEmpty(imdbId)) identifiers["imdbId"] = imdbId;

        // A retried watch passes the time the movie was really finished.
        var now = (watchedAt ?? DateTime.UtcNow).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        // Upload poster blob if we have a TMDB image URL
        Dictionary<string, object>? posterBlob = null;
        if (!string.IsNullOrEmpty(posterUrl))
            posterBlob = (await UploadBlobAsync(config, posterUrl))?.Blob;

        // Create listItem record (drives Diary, Library, and Activity)
        var item = new Dictionary<string, object>
        {
            ["$type"] = "social.popfeed.feed.listItem",
            ["identifiers"] = identifiers,
            ["creativeWorkType"] = "movie",
            ["title"] = movieTitle,
            ["listUri"] = config.WatchedMoviesListUri,
            ["listType"] = "watched_movies",
            ["addedAt"] = now,
            // The PopFeed app writes completedAt for every watched title, and its Activity feed
            // only shows "marked as watched" for records that have it.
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

        var itemOk = await PostRecordAsync(config, "social.popfeed.feed.listItem", item);

        if (itemOk)
            _logger.LogInformation("Logged watch for {Title} to Popfeed", movieTitle);

        return itemOk;
    }

    public async Task<bool> MovieWatchExistsAsync(PluginConfiguration config, string? tmdbId, string movieTitle)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return false;

        var (_, match) = await FindRecordAsync(config, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var value)) return false;

            // Only watched_movies items count
            if (!value.TryGetProperty("listType", out var lt) || ReadString(lt) != "watched_movies")
                return false;

            if (!string.IsNullOrEmpty(tmdbId))
            {
                return value.TryGetProperty("identifiers", out var ids) &&
                       ids.TryGetProperty("tmdbId", out var tid) &&
                       string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);
            }

            return value.TryGetProperty("title", out var tp) &&
                   (ReadString(tp) ?? "").Contains(movieTitle, StringComparison.OrdinalIgnoreCase);
        });

        if (match != null)
            _logger.LogInformation("Movie {Title} already in Watched Movies, skipping", movieTitle);

        return match != null;
    }

    // ======================== TV SHOWS ========================

    public async Task<string?> FindTvShowInListAsync(PluginConfiguration config, string tmdbId, string listUri)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return null;

        // Must match both listUri AND tmdbId
        var (_, match) = await FindRecordAsync(config, ListItemCollection, record =>
        {
            if (!record.TryGetProperty("value", out var value)) return false;
            if (!value.TryGetProperty("listUri", out var lu) || ReadString(lu) != listUri) return false;

            return value.TryGetProperty("identifiers", out var ids) &&
                   ids.TryGetProperty("tmdbId", out var tid) &&
                   string.Equals(ReadString(tid), tmdbId, StringComparison.OrdinalIgnoreCase);
        });

        if (match == null) return null;

        var uri = match.Value.TryGetProperty("uri", out var u) ? u.GetString() : null;
        _logger.LogInformation("Found TV show {TmdbId} in list, record URI: {Uri}", tmdbId, uri);
        return uri; // Record URI (includes rkey) for deletion
    }

    public async Task<string?> FindItemInListByTmdbIdAsync(PluginConfiguration config, string tmdbId, string listUri)
    {
        // Reuses the same logic as FindTvShowInListAsync
        return await FindTvShowInListAsync(config, tmdbId, listUri);
    }


    public async Task<bool> CreateTvShowListItemAsync(
        PluginConfiguration config,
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
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return false;

        var identifiers = new Dictionary<string, object>();
        if (!string.IsNullOrEmpty(tmdbId)) identifiers["tmdbId"] = tmdbId;
        if (!string.IsNullOrEmpty(imdbId)) identifiers["imdbId"] = imdbId;

        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

        var item = new Dictionary<string, object>
        {
            ["$type"] = "social.popfeed.feed.listItem",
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

        var ok = await PostRecordAsync(config, "social.popfeed.feed.listItem", item);
        if (ok)
            _logger.LogInformation("Created TV show listItem for {Title} in {ListType}", title, listType);

        return ok;
    }

    public async Task<bool> DeleteListItemAsync(PluginConfiguration config, string recordUri)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken)) return false;
        if (string.IsNullOrEmpty(recordUri)) return false;

        // Extract rkey from AT URI: at://did:plc:xxx/social.popfeed.feed.listItem/rkey
        var rkey = recordUri.Substring(recordUri.LastIndexOf('/') + 1);
        if (string.IsNullOrEmpty(rkey)) return false;

        var body = new { repo = config.AtProtocolDid, collection = "social.popfeed.feed.listItem", rkey };
        var url = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.repo.deleteRecord";
        var bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolAccessToken);
                using var jsonContent = new StringContent(
                    Encoding.UTF8.GetString(bodyBytes), Encoding.UTF8, "application/json");
                req.Content = jsonContent;
                var resp = await _httpClient.SendAsync(req);

                if (resp.IsSuccessStatusCode) return true;

                var respBody = await resp.Content.ReadAsStringAsync();
                if (respBody.Contains("ExpiredToken") && attempt == 0)
                {
                    if (await TryRefreshTokenAsync(config))
                        continue;
                }

                _logger.LogError("Delete of {Rkey} failed. Status: {Code}, Body: {Body}", rkey, resp.StatusCode, respBody);
                return false;
            }
            catch (Exception ex)
            {
                if (attempt == 0 && await TryRefreshTokenAsync(config))
                    continue;
                _logger.LogError(ex, "Error deleting listItem {Rkey}", rkey);
                return false;
            }
        }
        return false;
    }

    // ======================== BLOB UPLOAD ========================

    public async Task<BlobResult?> UploadBlobAsync(PluginConfiguration config, string imageUrl)
    {
        if (string.IsNullOrEmpty(config.AtProtocolAccessToken) || string.IsNullOrEmpty(imageUrl))
            return null;

        // Step 1: Download the image (not token-gated, no retry needed)
        byte[] imageBytes;
        try
        {
            imageBytes = await _httpClient.GetByteArrayAsync(imageUrl);
            if (imageBytes == null || imageBytes.Length == 0) return null;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Blob upload failed: could not download {ImageUrl} (non-critical, continuing without blob)", imageUrl);
            return null;
        }

        // Step 2: Determine MIME type from URL
        var mimeType = "image/jpeg";
        if (imageUrl.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            mimeType = "image/png";
        else if (imageUrl.EndsWith(".webp", StringComparison.OrdinalIgnoreCase))
            mimeType = "image/webp";

        // Step 3: Upload to PDS, auto-refreshing the token on ExpiredToken (same pattern as PostRecordAsync)
        var uploadUrl = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.repo.uploadBlob";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var uploadReq = new HttpRequestMessage(HttpMethod.Post, uploadUrl);
                uploadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolAccessToken);
                using var byteContent = new ByteArrayContent(imageBytes);
                byteContent.Headers.ContentType = new MediaTypeHeaderValue(mimeType);
                uploadReq.Content = byteContent;

                var uploadResp = await _httpClient.SendAsync(uploadReq);
                if (!uploadResp.IsSuccessStatusCode)
                {
                    var respBody = await uploadResp.Content.ReadAsStringAsync();
                    if (respBody.Contains("ExpiredToken") && attempt == 0)
                    {
                        if (await TryRefreshTokenAsync(config))
                            continue;
                    }

                    _logger.LogWarning("Blob upload failed: {Status}, Body: {Body}", uploadResp.StatusCode, respBody);
                    return null;
                }

                var uploadJson = await JsonSerializer.DeserializeAsync<JsonElement>(await uploadResp.Content.ReadAsStreamAsync());
                _logger.LogInformation("Blob uploaded successfully");

                // API response is { "blob": { "$type": "blob", "ref": {...}, "mimeType": "...", "size": N } }
                // PopFeed expects the INNER blob object directly as the 'poster' value
                if (uploadJson.TryGetProperty("blob", out var blobElement))
                {
                    var innerBlob = JsonSerializer.Deserialize<Dictionary<string, object>>(blobElement.GetRawText());
                    return new BlobResult { Blob = innerBlob };
                }

                _logger.LogWarning("Blob upload response did not contain 'blob' key");
                return null;
            }
            catch (Exception ex)
            {
                if (attempt == 0 && await TryRefreshTokenAsync(config))
                    continue;
                _logger.LogWarning(ex, "Blob upload failed (non-critical, continuing without blob)");
                return null;
            }
        }
        return null;
    }

    // ======================== TOKEN REFRESH ========================

    private async Task<bool> TryRefreshTokenAsync(PluginConfiguration config)
    {
        if (string.IsNullOrEmpty(config.AtProtocolRefreshToken)) return false;

        var url = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.server.refreshSession";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolRefreshToken);
            var resp = await _httpClient.SendAsync(req);
            if (!resp.IsSuccessStatusCode) return false;

            var json = await JsonSerializer.DeserializeAsync<JsonElement>(await resp.Content.ReadAsStreamAsync());
            var newAccess = json.TryGetProperty("accessJwt", out var access) ? access.GetString() : null;
            var newRefresh = json.TryGetProperty("refreshJwt", out var refresh) ? refresh.GetString() : null;

            if (string.IsNullOrEmpty(newAccess)) return false;

            config.AtProtocolAccessToken = newAccess;
            if (!string.IsNullOrEmpty(newRefresh))
                config.AtProtocolRefreshToken = newRefresh;

            Plugin.Instance!.UpdateConfiguration(config);
            _logger.LogInformation("AT Protocol token refreshed successfully");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to refresh AT Protocol token");
            return false;
        }
    }

    // ======================== SHARED HELPERS ========================

    private const string ListCollection = "social.popfeed.feed.list";
    private const string ListItemCollection = "social.popfeed.feed.listItem";
    private const int ListRecordsPageSize = 100;
    private const int MaxListRecordsPages = 100; // 10,000 records, a safety stop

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

    /// <summary>
    /// Fetches one page of com.atproto.repo.listRecords, with the two-attempt ExpiredToken refresh loop.
    /// Returns null if the request failed.
    /// </summary>
    private async Task<JsonElement?> FetchRecordsPageAsync(PluginConfiguration config, string collection, string? cursor)
    {
        var url = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.repo.listRecords" +
                  $"?repo={Uri.EscapeDataString(config.AtProtocolDid)}&collection={collection}&limit={ListRecordsPageSize}";
        if (!string.IsNullOrEmpty(cursor))
            url += $"&cursor={Uri.EscapeDataString(cursor)}";

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolAccessToken);
                var resp = await _httpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    var body = await resp.Content.ReadAsStringAsync();
                    if (body.Contains("ExpiredToken") && attempt == 0)
                    {
                        if (await TryRefreshTokenAsync(config))
                            continue;
                    }

                    _logger.LogWarning("listRecords for {Coll} failed. Status: {Code}, Body: {Body}", collection, resp.StatusCode, body);
                    return null;
                }

                return await JsonSerializer.DeserializeAsync<JsonElement>(await resp.Content.ReadAsStreamAsync());
            }
            catch (Exception ex)
            {
                if (attempt == 0 && await TryRefreshTokenAsync(config))
                    continue;
                _logger.LogError(ex, "Error listing records in {Coll}", collection);
                return null;
            }
        }
        return null;
    }

    /// <summary>
    /// Pages through a whole collection and returns the first record the predicate accepts.
    /// Completed is false if a page failed before a match was found (the answer is unknown, not "absent").
    /// </summary>
    private async Task<(bool Completed, JsonElement? Match)> FindRecordAsync(
        PluginConfiguration config, string collection, Func<JsonElement, bool> isMatch)
    {
        string? cursor = null;
        for (int page = 0; page < MaxListRecordsPages; page++)
        {
            var json = await FetchRecordsPageAsync(config, collection, cursor);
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

        _logger.LogWarning("Stopped paging {Coll} after {Pages} pages without a match. The answer is unknown, not 'absent'", collection, MaxListRecordsPages);
        return (false, null);
    }

    /// <summary>
    /// Pages through a whole collection and returns every record. Returns null if the first page failed.
    /// </summary>
    private async Task<List<JsonElement>?> ListAllRecordsAsync(PluginConfiguration config, string collection)
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        for (int page = 0; page < MaxListRecordsPages; page++)
        {
            var json = await FetchRecordsPageAsync(config, collection, cursor);
            if (json == null) return page == 0 ? null : all;

            if (json.Value.TryGetProperty("records", out var records))
                all.AddRange(records.EnumerateArray());

            var next = json.Value.TryGetProperty("cursor", out var c) ? c.GetString() : null;
            if (string.IsNullOrEmpty(next) || next == cursor) return all;
            cursor = next;
        }

        _logger.LogWarning("Stopped paging {Coll} after {Pages} pages", collection, MaxListRecordsPages);
        return all;
    }

    private async Task<bool> PostRecordAsync(PluginConfiguration config, string collection, Dictionary<string, object> record)
    {
        var body = new { repo = config.AtProtocolDid, collection, record };
        var url = $"https://{config.AtProtocolPdsHost}/xrpc/com.atproto.repo.createRecord";
        var bodyBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));

        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AtProtocolAccessToken);
                using var jsonContent = new StringContent(
                    Encoding.UTF8.GetString(bodyBytes), Encoding.UTF8, "application/json");
                req.Content = jsonContent;
                var resp = await _httpClient.SendAsync(req);
                var respBody = await resp.Content.ReadAsStringAsync();

                if (resp.IsSuccessStatusCode) return true;

                if (respBody.Contains("ExpiredToken") && attempt == 0)
                {
                    if (await TryRefreshTokenAsync(config))
                        continue;
                }

                _logger.LogError("Post to {Coll} failed. Status: {Code}, Body: {Body}", collection, resp.StatusCode, respBody);
                return false;
            }
            catch (Exception ex)
            {
                if (attempt == 0 && await TryRefreshTokenAsync(config))
                    continue;
                _logger.LogError(ex, "Error posting to {Coll}", collection);
                return false;
            }
        }
        return false;
    }
}