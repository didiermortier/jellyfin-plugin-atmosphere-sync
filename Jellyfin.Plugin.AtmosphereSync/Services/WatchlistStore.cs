using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// watchlist.json in the plugin data folder: per Jellyfin user and Atmosphere account, the watchlist items
/// this plugin added and the ones the user took off again. Singleton, thread safe.
/// </summary>
public class WatchlistStore
{
    private readonly object _lock = new();
    private readonly ILogger<WatchlistStore> _logger;
    private readonly Func<string?> _pathProvider;
    private Dictionary<string, List<TrackedWatchlistItem>>? _file;

    public WatchlistStore(ILogger<WatchlistStore> logger)
        : this(logger, () =>
        {
            var folder = Plugin.Instance?.DataFolderPath;
            return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "watchlist.json");
        })
    {
    }

    public WatchlistStore(ILogger<WatchlistStore> logger, Func<string?> pathProvider)
    {
        _logger = logger;
        _pathProvider = pathProvider;
    }

    // Keyed by account too: after connecting another account, the old record keys mean nothing.
    private static string Owner(Guid userId, string did) => userId.ToString("N") + "|" + did;

    public List<TrackedWatchlistItem> Get(Guid userId, string did)
    {
        lock (_lock)
            return Load().TryGetValue(Owner(userId, did), out var l)
                ? l.Select(x => new TrackedWatchlistItem { Key = x.Key, Rkey = x.Rkey, Title = x.Title, AddedAt = x.AddedAt, Dismissed = x.Dismissed }).ToList()
                : new List<TrackedWatchlistItem>();
    }

    public void Track(Guid userId, string did, TrackedWatchlistItem item) => Change(userId, did, l =>
    {
        l.RemoveAll(x => x.Key == item.Key);
        l.Add(item);
    });

    public void Forget(Guid userId, string did, string key) => Change(userId, did, l => l.RemoveAll(x => x.Key == key));

    public void Dismiss(Guid userId, string did, string key) => Change(userId, did, l =>
    {
        foreach (var x in l.Where(x => x.Key == key)) x.Dismissed = true;
    });

    public int CountAdded(Guid userId, string did)
    {
        lock (_lock) return Load().TryGetValue(Owner(userId, did), out var l) ? l.Count(x => !x.Dismissed) : 0;
    }

    private void Change(Guid userId, string did, Action<List<TrackedWatchlistItem>> change)
    {
        lock (_lock)
        {
            var file = Load();
            var owner = Owner(userId, did);
            if (!file.TryGetValue(owner, out var l)) file[owner] = l = new List<TrackedWatchlistItem>();
            change(l);
            if (l.Count == 0) file.Remove(owner);
            Save(file);
        }
    }

    private Dictionary<string, List<TrackedWatchlistItem>> Load()
    {
        if (_file != null) return _file;
        var path = _pathProvider();
        try
        {
            if (path != null && File.Exists(path))
                _file = JsonSerializer.Deserialize<Dictionary<string, List<TrackedWatchlistItem>>>(File.ReadAllText(path));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not read {Path}; starting with an empty watchlist record", path);
        }

        return _file ??= new Dictionary<string, List<TrackedWatchlistItem>>();
    }

    private void Save(Dictionary<string, List<TrackedWatchlistItem>> file)
    {
        var path = _pathProvider();
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not write {Path}", path);
        }
    }
}
