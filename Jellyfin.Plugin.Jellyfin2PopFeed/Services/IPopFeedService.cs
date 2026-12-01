using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;

namespace Jellyfin.Plugin.Jellyfin2PopFeed.Services;

public interface IPopFeedService
{
    Task OnMovieFinishedAsync(BaseItem item);
    Task OnTvPlaybackDetectedAsync(BaseItem item, bool isFinished);

    /// <summary>Retries movie watches that could not be posted earlier.</summary>
    Task RetryQueuedWatchesAsync();
}