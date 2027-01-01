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
/// ratings.json in the plugin data folder: the last rating sent per user, account and title. Jellyfin reports every
/// change to an item's user data, so this tells a new rating from an old one. Singleton, thread safe.
/// </summary>
public class RatingStore
{
    public sealed class Sent
    {
        public int Rating { get; set; }

        /// <summary>The review this plugin made only to hold the stars. Deleted again when they are taken away.</summary>
        public string? OwnReviewRkey { get; set; }
    }

    private readonly object _lock = new();
    private readonly ILogger<RatingStore> _logger;
    private readonly Func<string?> _pathProvider;
    private Dictionary<string, Sent>? _file;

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

    private static string Key(AtmosphereAccount a, string workKey) => $"{a.JellyfinUserId:N}|{a.Did}|{workKey}";

    public Sent? Get(AtmosphereAccount a, string workKey)
    {
        lock (_lock)
            return Load().TryGetValue(Key(a, workKey), out var s) ? new Sent { Rating = s.Rating, OwnReviewRkey = s.OwnReviewRkey } : null;
    }

    /// <summary>Null forgets the title.</summary>
    public void Set(AtmosphereAccount a, string workKey, Sent? sent)
    {
        lock (_lock)
        {
            var file = Load();
            if (sent == null) file.Remove(Key(a, workKey));
            else file[Key(a, workKey)] = sent;
            Save(file);
        }
    }

    private Dictionary<string, Sent> Load()
    {
        if (_file != null) return _file;
        var path = _pathProvider();
        try
        {
            if (path != null && File.Exists(path)) _file = JsonSerializer.Deserialize<Dictionary<string, Sent>>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read {Path}; starting with an empty rating record", path);
        }

        return _file ??= new Dictionary<string, Sent>();
    }

    private void Save(Dictionary<string, Sent> file)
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
