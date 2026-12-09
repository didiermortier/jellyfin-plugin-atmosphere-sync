using System;
using System.Collections.Generic;
using System.Threading;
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

    /// <summary>
    /// Adds the episodes Jellyfin marks as played to watchedEpisodes on the shows already in the user's TV lists.
    /// playedEpisodes answers for a series TMDb id. Writes no logs (the real watch dates are not known).
    /// </summary>
    Task<EpisodeFillResult> FillWatchedEpisodesAsync(AtmosphereAccount account, Func<string, IReadOnlyList<PlayedEpisode>> playedEpisodes, CancellationToken token);

    /// <summary>Finds the user's PopFeed lists if some are missing. force skips the once-an-hour limit.</summary>
    Task<AtmosphereAccount?> EnsureListsAsync(AtmosphereAccount account, bool force = false);
}
