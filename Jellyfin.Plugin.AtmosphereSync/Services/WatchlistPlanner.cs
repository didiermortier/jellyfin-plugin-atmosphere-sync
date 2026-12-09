using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>A movie or show in one user's Jellyfin library, as the watchlist sync sees it.</summary>
public sealed class LibraryTitle
{
    /// <summary>"movie" or "tv_show" (PopFeed's creativeWorkType).</summary>
    public string Kind { get; init; } = WatchlistKinds.Movie;
    public string TmdbId { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string? ImdbId { get; init; }
    public string? ReleaseDate { get; init; }
    public List<string> Genres { get; init; } = new();

    /// <summary>Jellyfin says this user has seen it (a played movie, or any played episode of a show).</summary>
    public bool Played { get; init; }

    /// <summary>When it entered the Jellyfin library. Becomes addedAt, so the newest arrivals come first.</summary>
    public DateTime AddedToLibrary { get; init; }

    public string Key => WatchlistKinds.Key(Kind, TmdbId);
}

public static class WatchlistKinds
{
    public const string Movie = "movie";
    public const string TvShow = "tv_show";
    public static string Key(string kind, string tmdbId) => kind + ":" + tmdbId;
}

/// <summary>What the user's PopFeed lists hold, by "kind:tmdbId".</summary>
public sealed class PopFeedListState
{
    /// <summary>In Watched Movies, Watched TV Shows or Currently Watching.</summary>
    public HashSet<string> Seen { get; } = new();

    /// <summary>On a watchlist: key to record key (any item, the user's own included).</summary>
    public Dictionary<string, string> Watchlist { get; } = new();

    public HashSet<string> WatchlistRkeys => Watchlist.Values.ToHashSet();
}

/// <summary>A watchlist item this plugin added. Only these are ever removed again.</summary>
public sealed class TrackedWatchlistItem
{
    public string Key { get; set; } = string.Empty;
    public string Rkey { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public DateTime AddedAt { get; set; }

    /// <summary>The user took it off the watchlist in PopFeed. Never added again.</summary>
    public bool Dismissed { get; set; }
}

public sealed class WatchlistPlan
{
    public List<LibraryTitle> Add { get; } = new();

    /// <summary>Plugin-added items to delete: gone from Jellyfin, or watched meanwhile.</summary>
    public List<TrackedWatchlistItem> Remove { get; } = new();

    /// <summary>Plugin-added items already gone for a known reason (watched, or left Jellyfin): stop tracking.</summary>
    public List<TrackedWatchlistItem> Forget { get; } = new();

    /// <summary>Plugin-added items the user removed in PopFeed while still unwatched in Jellyfin.</summary>
    public List<TrackedWatchlistItem> Dismiss { get; } = new();

    public bool Empty => Add.Count == 0 && Remove.Count == 0 && Forget.Count == 0 && Dismiss.Count == 0;
}

/// <summary>
/// The watchlist rule: everything in the user's Jellyfin library that they have not seen is on their
/// PopFeed watchlist. Pure logic, no I/O. Items the user added in PopFeed are never touched.
/// </summary>
public static class WatchlistPlanner
{
    public static WatchlistPlan Plan(IEnumerable<LibraryTitle> library, PopFeedListState lists, IEnumerable<TrackedWatchlistItem> tracked, ISet<string> kinds)
    {
        var plan = new WatchlistPlan();
        var inLibrary = library.Where(t => kinds.Contains(t.Kind) && !string.IsNullOrEmpty(t.TmdbId))
            .GroupBy(t => t.Key)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(t => t.Played).First()); // two copies: seen if either is
        var trackedByKey = tracked.GroupBy(t => t.Key).ToDictionary(g => g.Key, g => g.First());
        var rkeysOnWatchlist = lists.WatchlistRkeys;

        bool Seen(string key) => lists.Seen.Contains(key) || (inLibrary.TryGetValue(key, out var t) && t.Played);

        foreach (var item in trackedByKey.Values)
        {
            var kind = item.Key.Split(':')[0];
            if (!kinds.Contains(kind)) continue;
            var present = rkeysOnWatchlist.Contains(item.Rkey);
            var gone = !inLibrary.ContainsKey(item.Key);

            if (item.Dismissed)
            {
                continue; // the user's choice stands, also if the title comes back later
            }

            if (present)
            {
                if (gone || Seen(item.Key)) plan.Remove.Add(item);
            }
            else if (gone || Seen(item.Key))
            {
                plan.Forget.Add(item); // watched (the watch already took it off) or left Jellyfin
            }
            else
            {
                plan.Dismiss.Add(item);
            }
        }

        foreach (var title in inLibrary.Values.OrderByDescending(t => t.AddedToLibrary))
        {
            if (Seen(title.Key) || lists.Watchlist.ContainsKey(title.Key)) continue;
            if (trackedByKey.TryGetValue(title.Key, out var t) && (t.Dismissed || plan.Dismiss.Contains(t))) continue;
            plan.Add.Add(title);
        }

        return plan;
    }
}
