using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// A finished movie that could not be written to the PDS yet. Holds everything needed to
/// write it later, including the real watch time.
/// </summary>
public class PendingMovieWatch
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

    /// <summary>When the user finished the movie (UTC). Becomes addedAt and completedAt.</summary>
    public DateTime WatchedAt { get; set; }

    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
}

/// <summary>
/// Keeps watches that failed to post, in a small JSON file in the plugin data folder,
/// so a PDS outage or a dead token does not lose them. Singleton, thread safe.
/// </summary>
public class WatchRetryQueue
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    public const int MaxEntries = 500;

    // Delay before attempt 1, 2, 3, ...; the last value repeats.
    private static readonly int[] BackoffMinutes = { 5, 15, 60, 360 };

    private readonly object _lock = new();
    private readonly ILogger _logger;
    private readonly Func<string?> _pathProvider;
    private readonly Func<DateTime> _clock;
    private List<PendingMovieWatch>? _items;

    public WatchRetryQueue(ILogger<WatchRetryQueue> logger)
        : this(logger, DefaultPath, () => DateTime.UtcNow)
    {
    }

    public WatchRetryQueue(ILogger logger, Func<string?> pathProvider, Func<DateTime> clock)
    {
        _logger = logger;
        _pathProvider = pathProvider;
        _clock = clock;
    }

    private static string? DefaultPath()
    {
        var folder = Plugin.Instance?.DataFolderPath;
        return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "retry-queue.json");
    }

    public int Count
    {
        get
        {
            lock (_lock) return Load().Count;
        }
    }

    /// <summary>Adds a watch. Returns false if the movie is already queued or the queue is full.</summary>
    public bool Enqueue(PendingMovieWatch watch)
    {
        lock (_lock)
        {
            var items = Load();
            if (items.Any(i => i.JellyfinUserId == watch.JellyfinUserId &&
                               string.Equals(i.TmdbId, watch.TmdbId, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("{Title} is already waiting in the retry queue", watch.Title);
                return false;
            }

            if (items.Count >= MaxEntries)
            {
                _logger.LogError("Retry queue is full ({Max}), dropping the watch of {Title}", MaxEntries, watch.Title);
                return false;
            }

            watch.Attempts = 0;
            watch.NextAttemptAt = _clock().AddMinutes(BackoffMinutes[0]);
            items.Add(watch);
            Save(items);
            _logger.LogWarning("Could not post {Title} yet. Queued for retry ({Count} waiting)", watch.Title, items.Count);
            return true;
        }
    }

    /// <summary>Entries whose retry time has come, oldest watch first. Drops entries older than MaxAge.</summary>
    public List<PendingMovieWatch> GetDue()
    {
        lock (_lock)
        {
            var items = Load();
            var now = _clock();

            var expired = items.Where(i => now - i.WatchedAt > MaxAge).ToList();
            if (expired.Count > 0)
            {
                foreach (var e in expired)
                    _logger.LogError("Giving up on {Title}: queued for more than {Days} days", e.Title, MaxAge.TotalDays);
                items.RemoveAll(i => expired.Contains(i));
                Save(items);
            }

            return items.Where(i => i.NextAttemptAt <= now).OrderBy(i => i.WatchedAt).ToList();
        }
    }

    /// <summary>Watches waiting for one user.</summary>
    public int CountFor(Guid jellyfinUserId)
    {
        lock (_lock) return Load().Count(i => i.JellyfinUserId == jellyfinUserId);
    }

    /// <summary>1.3 queued watches without an owner. Gives them to the user the old account moved to.</summary>
    public void AssignOwnerless(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            var items = Load();
            var ownerless = items.Where(i => i.JellyfinUserId == Guid.Empty).ToList();
            if (ownerless.Count == 0) return;
            foreach (var i in ownerless) i.JellyfinUserId = jellyfinUserId;
            Save(items);
        }
    }

    public void Remove(Guid id)
    {
        lock (_lock)
        {
            var items = Load();
            if (items.RemoveAll(i => i.Id == id) > 0)
                Save(items);
        }
    }

    /// <summary>Counts a failed attempt and sets the next retry time.</summary>
    public void MarkFailed(Guid id)
    {
        lock (_lock)
        {
            var items = Load();
            var item = items.FirstOrDefault(i => i.Id == id);
            if (item == null) return;

            item.Attempts++;
            var step = Math.Min(item.Attempts, BackoffMinutes.Length - 1);
            item.NextAttemptAt = _clock().AddMinutes(BackoffMinutes[step]);
            Save(items);
            _logger.LogWarning("Retry {Attempts} for {Title} failed. Next try at {Next:u}", item.Attempts, item.Title, item.NextAttemptAt);
        }
    }

    private List<PendingMovieWatch> Load()
    {
        if (_items != null) return _items;

        _items = new List<PendingMovieWatch>();
        var path = _pathProvider();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return _items;

        try
        {
            _items = JsonSerializer.Deserialize<List<PendingMovieWatch>>(File.ReadAllText(path)) ?? new List<PendingMovieWatch>();
        }
        catch (Exception ex)
        {
            // Keep the unreadable file for inspection and start empty.
            _logger.LogError(ex, "Retry queue file is unreadable, moving it to .bad and starting empty");
            try { File.Move(path, path + ".bad", true); } catch (Exception) { /* best effort */ }
            _items = new List<PendingMovieWatch>();
        }

        return _items;
    }

    private void Save(List<PendingMovieWatch> items)
    {
        var path = _pathProvider();
        if (string.IsNullOrEmpty(path)) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save the retry queue to {Path}", path);
        }
    }
}
