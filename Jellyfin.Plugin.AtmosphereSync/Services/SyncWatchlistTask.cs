using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Tasks;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Dashboard > Scheduled Tasks > Atmosphere Sync. Daily: for the users who switched on "Watchlist" on their
/// Connect page, puts what they have not seen in their Jellyfin library on their PopFeed watchlist and takes off
/// what they have seen or what left the library. Users who did not switch it on are never touched.
/// </summary>
public class SyncWatchlistTask : IScheduledTask
{
    private readonly WatchlistService _watchlist;

    public SyncWatchlistTask(WatchlistService watchlist)
    {
        _watchlist = watchlist;
    }

    public string Name => "Sync PopFeed watchlists with the library";

    public string Key => "AtmosphereSyncWatchlist";

    public string Description => "For users who turned on Watchlist on their Connect page: movies and shows in Jellyfin they have not seen go on their PopFeed watchlist.";

    public string Category => "Atmosphere Sync";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => new[]
    {
        new TaskTriggerInfo { Type = TaskTriggerInfoType.DailyTrigger, TimeOfDayTicks = TimeSpan.FromHours(4).Ticks }
    };

    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken) =>
        _watchlist.RunAllAsync(cancellationToken, progress);
}
