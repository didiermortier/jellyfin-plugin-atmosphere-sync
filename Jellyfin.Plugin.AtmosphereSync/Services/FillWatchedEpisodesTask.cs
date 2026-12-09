using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Dashboard > Scheduled Tasks > Atmosphere Sync. Run by hand, never on a schedule: for every connected
/// user, ticks off on PopFeed the episodes Jellyfin marks as played, on the shows already in their TV lists.
/// Only adds to watchedEpisodes. No diary logs, no new shows, nothing removed. Safe to run again.
/// </summary>
public class FillWatchedEpisodesTask : IScheduledTask
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly AccountStore _store;
    private readonly ILogger<FillWatchedEpisodesTask> _logger;

    public FillWatchedEpisodesTask(IServiceScopeFactory scopeFactory, IUserManager users, ILibraryManager library, AccountStore store, ILogger<FillWatchedEpisodesTask> logger)
    {
        _scopeFactory = scopeFactory;
        _users = users;
        _library = library;
        _store = store;
        _logger = logger;
    }

    public string Name => "Fill in watched TV episodes on PopFeed";

    public string Key => "AtmosphereSyncFillWatchedEpisodes";

    public string Description => "For the shows already in your PopFeed TV lists, ticks off the episodes Jellyfin marks as played. Adds no diary entries. Run it once after installing.";

    public string Category => "Atmosphere Sync";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => Array.Empty<TaskTriggerInfo>();

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var accounts = _store.All().Where(a => a.SyncTvShows && !a.NeedsReconnect).ToList();
        for (var i = 0; i < accounts.Count; i++)
        {
            var a = accounts[i];
            var user = _users.GetUserById(a.JellyfinUserId);
            if (user == null) continue;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var popFeed = scope.ServiceProvider.GetRequiredService<IPopFeedService>();
                await popFeed.FillWatchedEpisodesAsync(a, tmdbId => Played(user, tmdbId), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Filling in watched episodes failed for {Handle}", a.Handle);
            }

            progress.Report(100.0 * (i + 1) / accounts.Count);
        }
    }

    private IReadOnlyList<PlayedEpisode> Played(Jellyfin.Database.Implementations.Entities.User user, string tmdbId)
    {
        var series = _library.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = new[] { BaseItemKind.Series },
            HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdbId },
            Recursive = true
        });
        if (series.Count == 0) return Array.Empty<PlayedEpisode>();

        return _library.GetItemList(new InternalItemsQuery(user)
            {
                IncludeItemTypes = new[] { BaseItemKind.Episode },
                AncestorIds = series.Select(s => s.Id).ToArray(),
                IsPlayed = true,
                IsVirtualItem = false,
                Recursive = true
            })
            .OfType<Episode>()
            .Where(e => e.ParentIndexNumber != null && e.IndexNumber != null)
            .Select(e => new PlayedEpisode(e.ParentIndexNumber!.Value, e.IndexNumber!.Value, e.ProviderIds.TryGetValue("Tmdb", out var id) ? id : null))
            .Distinct()
            .ToList();
    }
}
