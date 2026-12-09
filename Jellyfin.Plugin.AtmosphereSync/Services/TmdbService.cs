using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>Posters, director, network and season data from TMDb. Shared by all users.</summary>
public class TmdbService
{
    private readonly HttpClient _httpClient;
    private readonly ILogger<TmdbService> _logger;

    public TmdbService(HttpClient httpClient, ILogger<TmdbService> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _httpClient.Timeout = TimeSpan.FromSeconds(30);
    }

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
                mainCreditRole = "network";
            }
            else if (json.TryGetProperty("created_by", out var creators) && creators.GetArrayLength() > 0)
            {
                var firstCreator = creators[0];
                mainCredit = firstCreator.TryGetProperty("name", out var c) ? c.GetString() : null;
                mainCreditRole = "creator";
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
                    var airDate = ep.TryGetProperty("air_date", out var ad) && ad.ValueKind == JsonValueKind.String ? ad.GetString() : null;
                    var id = ep.TryGetProperty("id", out var eid) && eid.ValueKind == JsonValueKind.Number ? eid.GetRawText() : null;
                    var name = ep.TryGetProperty("name", out var nm) && nm.ValueKind == JsonValueKind.String ? nm.GetString() : null;
                    result.Episodes.Add(new TmdbEpisodeInfo { EpisodeNumber = epNum, AirDate = airDate, TmdbId = id, Name = name });
                }
            }

            return result;
        }
        catch (Exception ex) { _logger.LogError(ex, "Error fetching TMDB season data"); }
        return null;
    }
}
