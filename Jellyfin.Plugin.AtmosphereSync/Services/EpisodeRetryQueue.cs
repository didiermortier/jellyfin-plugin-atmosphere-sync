using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// One finished episode: everything needed to write its PopFeed log and mark it on the show,
/// now or later from the retry queue, with the real watch time.
/// </summary>
public class PendingEpisodeWatch : IQueuedItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JellyfinUserId { get; set; }

    public string ShowName { get; set; } = string.Empty;
    public string SeriesTmdbId { get; set; } = string.Empty;
    public string? SeriesImdbId { get; set; }
    public List<string>? Genres { get; set; }

    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public string? EpisodeTmdbId { get; set; }
    public string? EpisodeName { get; set; }

    /// <summary>The episode's first air date (yyyy-MM-dd), when Jellyfin knows it.</summary>
    public string? AirDate { get; set; }

    /// <summary>When the user finished the episode (UTC).</summary>
    public DateTime WatchedAt { get; set; }

    /// <summary>Record key of this viewing's social.popfeed.feed.log, fixed before the first try.</summary>
    public string LogRkey { get; set; } = string.Empty;

    /// <summary>Whether the user had seen this episode before (a rewatch), decided when it was finished.</summary>
    public bool IsRevisit { get; set; }

    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }

    [JsonIgnore]
    public DateTime HappenedAt => WatchedAt;

    /// <summary>One viewing per episode per day.</summary>
    [JsonIgnore]
    public string DedupKey => $"{SeriesTmdbId}/S{SeasonNumber}E{EpisodeNumber}@{WatchedAt:yyyy-MM-dd}";

    [JsonIgnore]
    public string Label => $"{ShowName} S{SeasonNumber}E{EpisodeNumber}";

    /// <summary>"Show - S3E1 - Episode name", the way the PopFeed app titles an episode log.</summary>
    [JsonIgnore]
    public string LogTitle => string.IsNullOrEmpty(EpisodeName)
        ? $"{ShowName} - S{SeasonNumber}E{EpisodeNumber}"
        : $"{ShowName} - S{SeasonNumber}E{EpisodeNumber} - {EpisodeName}";
}

/// <summary>Finished episodes that could not be written to the PDS yet.</summary>
public class EpisodeRetryQueue : RetryQueue<PendingEpisodeWatch>
{
    public const int MaxEntries = 1000;

    public EpisodeRetryQueue(ILogger<EpisodeRetryQueue> logger)
        : base(logger, "episode-retry-queue.json", MaxEntries)
    {
    }

    public EpisodeRetryQueue(ILogger logger, Func<string?> pathProvider, Func<DateTime> clock)
        : base(logger, pathProvider, clock, MaxEntries)
    {
    }
}
