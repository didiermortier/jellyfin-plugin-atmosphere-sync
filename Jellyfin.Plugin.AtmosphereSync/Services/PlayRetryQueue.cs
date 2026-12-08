using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>A finished song, ready to become an fm.teal.feed.play record. Also what the retry queue keeps.</summary>
public class PendingPlay : IQueuedItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JellyfinUserId { get; set; }

    /// <summary>The Jellyfin item, only to spot the same play twice.</summary>
    public Guid ItemId { get; set; }

    /// <summary>Record key, fixed when the play is made, so a retry can never write the same play twice.</summary>
    public string RecordKey { get; set; } = string.Empty;

    public string TrackName { get; set; } = string.Empty;
    public List<TealArtist> Artists { get; set; } = new();
    public string? ReleaseName { get; set; }
    public int? DurationSeconds { get; set; }
    public string? TrackMbId { get; set; }
    public string? RecordingMbId { get; set; }
    public string? ReleaseMbId { get; set; }

    /// <summary>When playback of the song began (UTC). Becomes playedTime.</summary>
    public DateTime PlayedAt { get; set; }

    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }

    [JsonIgnore]
    public DateTime HappenedAt => PlayedAt;

    [JsonIgnore]
    public string DedupKey => RecordKey;

    [JsonIgnore]
    public string Label => Artists.Count > 0 ? $"{Artists[0].Name} - {TrackName}" : TrackName;
}

public class TealArtist
{
    public string Name { get; set; } = string.Empty;
    public string? MbId { get; set; }
}

/// <summary>Song plays that failed to post.</summary>
public class PlayRetryQueue : RetryQueue<PendingPlay>
{
    // Music makes many more records than movies: a long outage can mean a few hundred songs.
    public const int MaxEntries = 2000;

    public PlayRetryQueue(ILogger<PlayRetryQueue> logger)
        : base(logger, "play-retry-queue.json", MaxEntries)
    {
    }
}
