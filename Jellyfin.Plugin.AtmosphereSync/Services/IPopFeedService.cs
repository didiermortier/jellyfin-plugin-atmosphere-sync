using System;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public interface IPopFeedService
{
    Task OnMovieFinishedAsync(Guid userId, BaseItem item);
    Task OnTvPlaybackDetectedAsync(Guid userId, BaseItem item, bool isFinished);

    /// <summary>Retries movie watches that could not be posted earlier.</summary>
    Task RetryQueuedWatchesAsync();

    /// <summary>Finds the user's PopFeed lists if some are missing. force skips the once-an-hour limit.</summary>
    Task<AtmosphereAccount?> EnsureListsAsync(AtmosphereAccount account, bool force = false);
}
