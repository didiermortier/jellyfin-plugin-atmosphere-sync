using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>A show's list item as stored: its URI, its version (cid) and its whole value.</summary>
public sealed class ShowItem
{
    public string Uri { get; init; } = string.Empty;
    public string Cid { get; init; } = string.Empty;
    public JsonObject Value { get; init; } = new();

    public string Rkey => Uri[(Uri.LastIndexOf('/') + 1)..];

    public static ShowItem From(JsonElement record) => new()
    {
        Uri = record.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty,
        Cid = record.TryGetProperty("cid", out var c) ? c.GetString() ?? string.Empty : string.Empty,
        Value = JsonNode.Parse(record.GetProperty("value").GetRawText())!.AsObject()
    };

    public bool HasEpisode(int season, int episode) => HasEpisode(Value, season, episode);

    public static bool HasEpisode(JsonObject value, int season, int episode) =>
        value["watchedEpisodes"] is JsonArray list && list.Any(e =>
            Number(e?["seasonNumber"]) == season && Number(e?["episodeNumber"]) == episode);

    /// <summary>
    /// Adds the episode to watchedEpisodes ({tmdbId, seasonNumber, episodeNumber}, as the PopFeed app writes it).
    /// False if it was already there.
    /// </summary>
    public static bool AddEpisode(JsonObject value, int season, int episode, string? episodeTmdbId)
    {
        if (HasEpisode(value, season, episode)) return false;
        if (value["watchedEpisodes"] is not JsonArray list)
        {
            list = new JsonArray();
            value["watchedEpisodes"] = list;
        }

        var entry = new JsonObject();
        if (!string.IsNullOrEmpty(episodeTmdbId)) entry["tmdbId"] = episodeTmdbId;
        entry["seasonNumber"] = season;
        entry["episodeNumber"] = episode;
        list.Add(entry);
        return true;
    }

    /// <summary>The episodes in a value's watchedEpisodes (entries without numbers are skipped).</summary>
    public static IEnumerable<(int Season, int Episode, string? TmdbId)> EpisodesOf(JsonObject value)
    {
        if (value["watchedEpisodes"] is not JsonArray list) yield break;
        foreach (var e in list)
        {
            var s = Number(e?["seasonNumber"]);
            var n = Number(e?["episodeNumber"]);
            if (s != null && n != null) yield return (s.Value, n.Value, e?["tmdbId"]?.ToString());
        }
    }

    private static int? Number(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        if (v.TryGetValue<JsonElement>(out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n;
        return null;
    }
}

/// <summary>An episode Jellyfin marks as played for a user.</summary>
public sealed record PlayedEpisode(int Season, int Episode, string? TmdbId);

/// <summary>What one fill-in run did for one user.</summary>
public sealed class EpisodeFillResult
{
    public bool Completed { get; set; }
    public int ShowsChecked { get; set; }
    public int ShowsUpdated { get; set; }
    public int EpisodesAdded { get; set; }
    public int ShowsFailed { get; set; }
}

/// <summary>What the user's repo knows about one episode. Completed is false when the PDS could not be read.</summary>
public sealed class EpisodeHistory
{
    public bool Completed { get; set; }
    public ShowItem? Current { get; set; }
    public ShowItem? Watched { get; set; }
    public bool SeenBefore { get; set; }
    public DateTime? LastWatched { get; set; }
}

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
    public string? MainCreditRole { get; set; } // "network" or "creator" (PopFeed's mainCreditRole values)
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
    public string? TmdbId { get; set; }
    public string? Name { get; set; }
}
