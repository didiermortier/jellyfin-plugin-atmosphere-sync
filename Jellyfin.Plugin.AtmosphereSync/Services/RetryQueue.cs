using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>Something that failed to post and waits in a retry queue.</summary>
public interface IQueuedItem
{
    Guid Id { get; }

    /// <summary>The Jellyfin user it belongs to. Empty only in 1.3 movie queues (see AssignOwnerless).</summary>
    Guid JellyfinUserId { get; set; }

    int Attempts { get; set; }

    DateTime NextAttemptAt { get; set; }

    /// <summary>When it happened (UTC). Oldest goes first; older than MaxAge is dropped.</summary>
    [JsonIgnore]
    DateTime HappenedAt { get; }

    /// <summary>Two items with the same key for the same user are the same thing.</summary>
    [JsonIgnore]
    string DedupKey { get; }

    /// <summary>For the log.</summary>
    [JsonIgnore]
    string Label { get; }
}

/// <summary>
/// Keeps items that failed to post in a small JSON file in the plugin data folder, so a PDS outage
/// or a dead session does not lose them. Singleton, thread safe.
/// </summary>
public class RetryQueue<T> where T : class, IQueuedItem
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);

    // Delay before attempt 1, 2, 3, ...; the last value repeats.
    private static readonly int[] BackoffMinutes = { 5, 15, 60, 360 };

    private readonly object _lock = new();
    private readonly ILogger _logger;
    private readonly Func<string?> _pathProvider;
    private readonly Func<DateTime> _clock;
    private readonly int _maxEntries;
    private List<T>? _items;

    public RetryQueue(ILogger logger, string fileName, int maxEntries)
        : this(logger, () => DefaultPath(fileName), () => DateTime.UtcNow, maxEntries)
    {
    }

    public RetryQueue(ILogger logger, Func<string?> pathProvider, Func<DateTime> clock, int maxEntries)
    {
        _logger = logger;
        _pathProvider = pathProvider;
        _clock = clock;
        _maxEntries = maxEntries;
    }

    private static string? DefaultPath(string fileName)
    {
        var folder = Plugin.Instance?.DataFolderPath;
        return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, fileName);
    }

    public int Count
    {
        get
        {
            lock (_lock) return Load().Count;
        }
    }

    /// <summary>Adds an item. Returns false if it is already queued or the queue is full.</summary>
    public bool Enqueue(T item)
    {
        lock (_lock)
        {
            var items = Load();
            if (items.Any(i => i.JellyfinUserId == item.JellyfinUserId &&
                               string.Equals(i.DedupKey, item.DedupKey, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("{Label} is already waiting in the retry queue", item.Label);
                return false;
            }

            if (items.Count >= _maxEntries)
            {
                _logger.LogError("Retry queue is full ({Max}), dropping {Label}", _maxEntries, item.Label);
                return false;
            }

            item.Attempts = 0;
            item.NextAttemptAt = _clock().AddMinutes(BackoffMinutes[0]);
            items.Add(item);
            Save(items);
            _logger.LogWarning("Could not post {Label} yet. Queued for retry ({Count} waiting)", item.Label, items.Count);
            return true;
        }
    }

    /// <summary>Drops what waits for this user under this key. Returns true if there was something.</summary>
    public bool RemoveKey(Guid jellyfinUserId, string dedupKey)
    {
        lock (_lock)
        {
            var items = Load();
            if (items.RemoveAll(i => i.JellyfinUserId == jellyfinUserId && string.Equals(i.DedupKey, dedupKey, StringComparison.OrdinalIgnoreCase)) == 0) return false;
            Save(items);
            return true;
        }
    }

    /// <summary>Lets everything of this user be tried at the next round.</summary>
    public void MakeDue(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            var items = Load();
            var mine = items.Where(i => i.JellyfinUserId == jellyfinUserId).ToList();
            if (mine.Count == 0) return;
            foreach (var i in mine) i.NextAttemptAt = _clock();
            Save(items);
        }
    }

    /// <summary>Whether something waits for this user under this key.</summary>
    public bool Has(Guid jellyfinUserId, string dedupKey)
    {
        lock (_lock)
            return Load().Any(i => i.JellyfinUserId == jellyfinUserId && string.Equals(i.DedupKey, dedupKey, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Entries whose retry time has come, oldest first. Drops entries older than MaxAge.</summary>
    public List<T> GetDue()
    {
        lock (_lock)
        {
            var items = Load();
            var now = _clock();

            var expired = items.Where(i => now - i.HappenedAt > MaxAge).ToList();
            if (expired.Count > 0)
            {
                foreach (var e in expired)
                    _logger.LogError("Giving up on {Label}: queued for more than {Days} days", e.Label, MaxAge.TotalDays);
                items.RemoveAll(i => expired.Contains(i));
                Save(items);
            }

            return items.Where(i => i.NextAttemptAt <= now).OrderBy(i => i.HappenedAt).ToList();
        }
    }

    /// <summary>Items waiting for one user.</summary>
    public int CountFor(Guid jellyfinUserId)
    {
        lock (_lock) return Load().Count(i => i.JellyfinUserId == jellyfinUserId);
    }

    /// <summary>Gives items without an owner (written by 1.3) to one user.</summary>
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
            _logger.LogWarning("Retry {Attempts} for {Label} failed. Next try at {Next:u}", item.Attempts, item.Label, item.NextAttemptAt);
        }
    }

    private List<T> Load()
    {
        if (_items != null) return _items;

        _items = new List<T>();
        var path = _pathProvider();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return _items;

        try
        {
            _items = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path)) ?? new List<T>();
        }
        catch (Exception ex)
        {
            // Keep the unreadable file for inspection and start empty.
            _logger.LogError(ex, "Retry queue file is unreadable, moving it to .bad and starting empty");
            try { File.Move(path, path + ".bad", true); } catch (Exception) { /* best effort */ }
            _items = new List<T>();
        }

        return _items;
    }

    private void Save(List<T> items)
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
