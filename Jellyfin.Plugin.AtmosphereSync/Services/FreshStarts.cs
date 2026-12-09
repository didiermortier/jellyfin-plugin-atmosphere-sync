using System;
using System.Collections.Concurrent;
using System.Linq;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Remembers when a user started a movie or episode from the beginning. A finish within the same-viewing
/// window still counts as a new viewing (a rewatch) when such a start came after the last logged finish.
/// Repeated stop events and resuming to watch the credits send no fresh start, so they stay one viewing.
/// </summary>
public static class FreshStarts
{
    /// <summary>A start in the first 10% (an intro skipped) counts as from the beginning.</summary>
    public const double BeginningPercent = 10.0;

    private static readonly TimeSpan Keep = TimeSpan.FromDays(1);
    private static readonly ConcurrentDictionary<(Guid User, Guid Item), DateTime> Starts = new();

    public static bool IsFromBeginning(long? positionTicks, long lengthTicks) =>
        lengthTicks > 0 && (double)(positionTicks ?? 0) / lengthTicks * 100 < BeginningPercent;

    public static void Note(Guid userId, Guid itemId, DateTime? at = null)
    {
        var now = DateTime.UtcNow;
        foreach (var old in Starts.Where(kv => now - kv.Value > Keep).Select(kv => kv.Key).ToList())
            Starts.TryRemove(old, out _);
        Starts[(userId, itemId)] = at ?? now;
    }

    /// <summary>True when the user started this item from the beginning after <paramref name="lastLogged"/>.</summary>
    public static bool StartedSince(Guid userId, Guid itemId, DateTime lastLogged) =>
        Starts.TryGetValue((userId, itemId), out var started) && started > lastLogged;
}
