using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>The movie or show behind a rating: everything a review record needs.</summary>
public class RatedWork
{
    /// <summary>"movie" or "tv_show", PopFeed's creativeWorkType.</summary>
    public string WorkType { get; set; } = string.Empty;
    public string TmdbId { get; set; } = string.Empty;
    public string? ImdbId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? ReleaseDate { get; set; }
    public List<string> Genres { get; set; } = new();
    public string? MainCredit { get; set; }
    public string? MainCreditRole { get; set; }
    public string? PosterUrl { get; set; }
    public string? BackdropUrl { get; set; }

    [JsonIgnore]
    public string Key => WorkType + ":" + TmdbId;
}

/// <summary>A rating that still has to reach PopFeed. Null = the stars were taken away.</summary>
public class PendingRating : IQueuedItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid JellyfinUserId { get; set; }

    /// <summary>The account it was meant for. Never sent to another one the user connects later.</summary>
    public string Did { get; set; } = string.Empty;
    public RatedWork Work { get; set; } = new();
    public int? Rating { get; set; }
    public DateTime RatedAt { get; set; }

    /// <summary>Key for a new review, fixed before the first try, so a retry never makes a second one.</summary>
    public string ReviewRkey { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }

    [JsonIgnore]
    public DateTime HappenedAt => RatedAt;

    [JsonIgnore]
    public string DedupKey => Work.Key;

    [JsonIgnore]
    public string Label => "the rating of " + Work.Title;
}

/// <summary>Ratings that failed to post. Only the newest one per title waits.</summary>
public class RatingRetryQueue : RetryQueue<PendingRating>
{
    public const int MaxEntries = 500;

    public RatingRetryQueue(ILogger<RatingRetryQueue> logger)
        : base(logger, "rating-queue.json", MaxEntries)
    {
    }

    public RatingRetryQueue(ILogger logger, Func<string?> pathProvider, Func<DateTime> clock)
        : base(logger, pathProvider, clock, MaxEntries)
    {
    }
}

/// <summary>
/// ratings.json in the plugin data folder. Sent: the last rating sent per user, account and title. Seen: the rating
/// Jellyfin last had per item, chosen or not. Jellyfin reports every change to an item's user data and a like is
/// stored as a 10, so only the difference with Seen tells a new choice from an old number. Singleton, thread safe.
/// </summary>
public class RatingStore
{
    public sealed class Sent
    {
        public int Rating { get; set; }

        /// <summary>The review this plugin made only to hold the stars. Deleted again when they are taken away.</summary>
        public string? OwnReviewRkey { get; set; }
    }

    public sealed class Contents
    {
        public Dictionary<string, Sent> Sent { get; set; } = new();
        public Dictionary<string, int> Seen { get; set; } = new();
    }

    private readonly object _lock = new();
    private readonly ILogger<RatingStore> _logger;
    private readonly Func<string?> _pathProvider;
    private Contents? _file;

    public RatingStore(ILogger<RatingStore> logger)
        : this(logger, () =>
        {
            var folder = Plugin.Instance?.DataFolderPath;
            return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "ratings.json");
        })
    {
    }

    public RatingStore(ILogger<RatingStore> logger, Func<string?> pathProvider)
    {
        _logger = logger;
        _pathProvider = pathProvider;
    }

    private static string Key(AtmosphereAccount a, string what) => $"{a.JellyfinUserId:N}|{a.Did}|{what}";

    public Sent? Get(AtmosphereAccount a, string workKey)
    {
        lock (_lock)
            return Load().Sent.TryGetValue(Key(a, workKey), out var s) ? new Sent { Rating = s.Rating, OwnReviewRkey = s.OwnReviewRkey } : null;
    }

    /// <summary>Null forgets the title.</summary>
    public void Set(AtmosphereAccount a, string workKey, Sent? sent)
    {
        lock (_lock)
        {
            var file = Load();
            if (sent == null) file.Sent.Remove(Key(a, workKey));
            else file.Sent[Key(a, workKey)] = sent;
            Save(file);
        }
    }

    /// <summary>Notes the ratings Jellyfin has now. Returns true if one of them is different from last time.</summary>
    public bool See(AtmosphereAccount a, IEnumerable<(Guid ItemId, int? Rating)> ratings)
    {
        lock (_lock)
        {
            var file = Load();
            var changed = false;
            foreach (var (itemId, rating) in ratings)
            {
                var key = Key(a, itemId.ToString("N"));
                int? before = file.Seen.TryGetValue(key, out var b) ? b : null;
                if (before == rating) continue;
                if (rating == null) file.Seen.Remove(key);
                else file.Seen[key] = rating.Value;
                changed = true;
            }

            if (changed) Save(file);
            return changed;
        }
    }

    private Contents Load()
    {
        if (_file != null) return _file;
        var path = _pathProvider();
        try
        {
            if (path != null && File.Exists(path)) _file = JsonSerializer.Deserialize<Contents>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read {Path}; starting with an empty rating record", path);
        }

        return _file ??= new Contents();
    }

    private void Save(Contents file)
    {
        var path = _pathProvider();
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not write {Path}", path);
        }
    }
}
