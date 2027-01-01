using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>What everybody on PopFeed thinks of a title. Average on PopFeed's 1-10 scale.</summary>
public sealed record PopFeedScore(double Average, int Total);

/// <summary>
/// The rating of everybody together, from the same public address the PopFeed app reads it from. It gets the title's
/// TMDb number, nothing about the user or this server. Not a documented API: any surprise means no score, never an error.
/// </summary>
public class PopFeedScores
{
    private const string Address = "https://popsphere-api.onrender.com/review/distributed-rating";
    private const int MaxCached = 5000;

    private static readonly TimeSpan KeepAnswer = TimeSpan.FromHours(6);
    private static readonly TimeSpan KeepFailure = TimeSpan.FromMinutes(10);

    private readonly IHttpClientFactory _http;
    private readonly ILogger<PopFeedScores> _logger;
    private readonly ConcurrentDictionary<string, (DateTime Until, PopFeedScore? Score)> _cache = new();

    public PopFeedScores(IHttpClientFactory http, ILogger<PopFeedScores> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>Null when nobody rated it, or PopFeed did not answer.</summary>
    public async Task<PopFeedScore?> GetAsync(RatedWork work)
    {
        if (_cache.TryGetValue(work.Key, out var c) && c.Until > DateTime.UtcNow) return c.Score;

        PopFeedScore? score = null;
        var keep = KeepFailure;
        try
        {
            using var client = _http.CreateClient(HttpNames.PopFeed);
            using var resp = await client.PostAsJsonAsync(Address, new
            {
                identifiers = new Dictionary<string, string> { ["tmdbId"] = work.TmdbId },
                creativeWorkType = work.WorkType
            });
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var total = doc.RootElement.GetProperty("total").GetInt32();
            var average = doc.RootElement.GetProperty("average").GetDouble();
            if (total > 0 && average is >= 1 and <= 10) score = new PopFeedScore(Math.Round(average, 1, MidpointRounding.AwayFromZero), total);
            keep = KeepAnswer;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "No PopFeed score for {Work}", work.Key);
        }

        if (_cache.Count >= MaxCached) _cache.Clear();
        _cache[work.Key] = (DateTime.UtcNow + keep, score);
        return score;
    }
}
