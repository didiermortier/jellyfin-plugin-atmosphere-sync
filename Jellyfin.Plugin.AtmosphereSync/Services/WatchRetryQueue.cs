using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// A finished movie that could not be written to the PDS yet. Holds everything needed to
/// write it later, including the real watch time.
/// </summary>
public class PendingMovieWatch : IQueuedItem
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The Jellyfin user who watched it. Empty in queues written by 1.3 (see AssignOwnerless).</summary>
    public Guid JellyfinUserId { get; set; }

    public string Title { get; set; } = string.Empty;
    public int? Year { get; set; }
    public string TmdbId { get; set; } = string.Empty;
    public string? ReleaseDate { get; set; }
    public List<string>? Genres { get; set; }
    public string? Director { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }
    public string? ImdbId { get; set; }

    /// <summary>When the user finished the movie (UTC). Becomes the list item's addedAt and the log's date.</summary>
    public DateTime WatchedAt { get; set; }

    /// <summary>Record key of this viewing's social.popfeed.feed.log, fixed before the first try. Null in queues from before 2.3.</summary>
    public string? LogRkey { get; set; }

    /// <summary>Whether the movie was already in Watched Movies when it was finished (a rewatch).</summary>
    public bool IsRevisit { get; set; }

    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }

    [JsonIgnore]
    public DateTime HappenedAt => WatchedAt;

    /// <summary>One viewing per movie per day; a rewatch on another day is its own item.</summary>
    [JsonIgnore]
    public string DedupKey => $"{TmdbId}@{WatchedAt:yyyy-MM-dd}";

    [JsonIgnore]
    public string Label => Title;
}

/// <summary>Movie watches that failed to post. Same file name as 1.3, so its queue carries over.</summary>
public class WatchRetryQueue : RetryQueue<PendingMovieWatch>
{
    public const int MaxEntries = 500;

    public WatchRetryQueue(ILogger<WatchRetryQueue> logger)
        : base(logger, "retry-queue.json", MaxEntries)
    {
    }

    public WatchRetryQueue(ILogger logger, Func<string?> pathProvider, Func<DateTime> clock)
        : base(logger, pathProvider, clock, MaxEntries)
    {
    }
}
