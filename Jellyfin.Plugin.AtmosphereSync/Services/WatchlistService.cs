using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Keeps the PopFeed watchlists of users who switched it on equal to what they have not seen in their
/// Jellyfin library. Runs from the daily scheduled task, a while after movies or shows are added to or removed
/// from the library, and when a user switches it on. One run per user at a time.
/// </summary>
public class WatchlistService : IHostedService, IDisposable
{
    /// <summary>New items get their TMDb id from a metadata refresh after they are added; wait for it.</summary>
    private static readonly TimeSpan AfterLibraryChange = TimeSpan.FromMinutes(15);

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AccountStore _store;
    private readonly ILogger<WatchlistService> _logger;
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _running = new();
    private readonly object _timerLock = new();
    private Timer? _timer;

    public WatchlistService(ILibraryManager library, IUserManager users, IServiceScopeFactory scopeFactory, AccountStore store, ILogger<WatchlistService> logger)
    {
        _library = library;
        _users = users;
        _scopeFactory = scopeFactory;
        _store = store;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnLibraryChanged;
        _library.ItemRemoved += OnLibraryChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnLibraryChanged;
        _library.ItemRemoved -= OnLibraryChanged;
        lock (_timerLock) _timer?.Dispose();
        return Task.CompletedTask;
    }

    private void OnLibraryChanged(object? sender, ItemChangeEventArgs e)
    {
        if (e.Item is not Movie && e.Item is not Series) return;
        if (!_store.All().Any(a => a.SyncWatchlist)) return;

        // A library scan adds hundreds of items one by one: run once, after it has been quiet for a while.
        lock (_timerLock)
        {
            _timer ??= new Timer(_ => _ = RunAllAsync(CancellationToken.None), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(AfterLibraryChange, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Starts a run for one user in the background (the switch was just turned on).</summary>
    public void RunSoon(Guid userId) => _ = Task.Run(() => RunAsync(userId, CancellationToken.None));

    public async Task RunAllAsync(CancellationToken ct, IProgress<double>? progress = null)
    {
        var accounts = _store.All().Where(a => a.SyncWatchlist && !a.NeedsReconnect).ToList();
        for (var i = 0; i < accounts.Count; i++)
        {
            await RunAsync(accounts[i].JellyfinUserId, ct);
            progress?.Report(100.0 * (i + 1) / accounts.Count);
        }
    }

    public async Task<WatchlistResult?> RunAsync(Guid userId, CancellationToken ct)
    {
        var gate = _running.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) return null; // a run for this user is already busy
        try
        {
            var a = _store.Get(userId);
            if (a == null || !a.SyncWatchlist || a.NeedsReconnect) return null;
            var user = _users.GetUserById(userId);
            if (user == null) return null;

            using var scope = _scopeFactory.CreateScope();
            a = await scope.ServiceProvider.GetRequiredService<IPopFeedService>().EnsureListsAsync(a) ?? a;
            var titles = ReadLibrary(user);
            return await scope.ServiceProvider.GetRequiredService<WatchlistSyncer>().SyncAsync(a, titles, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Watchlist sync failed for user {User}", userId);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Movies and shows this user can see, each with whether they have seen it according to Jellyfin.</summary>
    private List<LibraryTitle> ReadLibrary(Jellyfin.Database.Implementations.Entities.User user)
    {
        IReadOnlyList<BaseItem> Items(BaseItemKind kind, bool? played) => _library.GetItemList(new InternalItemsQuery(user)
        {
            IncludeItemTypes = new[] { kind },
            Recursive = true,
            IsVirtualItem = false,
            IsPlayed = played
        });

        var playedMovies = Items(BaseItemKind.Movie, true).Select(i => i.Id).ToHashSet();
        var seriesWithPlays = Items(BaseItemKind.Episode, true).OfType<Episode>().Select(e => e.SeriesId).ToHashSet();

        var titles = new List<LibraryTitle>();
        foreach (var m in Items(BaseItemKind.Movie, null).OfType<Movie>())
            if (Title(m, WatchlistKinds.Movie, playedMovies.Contains(m.Id)) is { } t) titles.Add(t);
        foreach (var s in Items(BaseItemKind.Series, null).OfType<Series>())
            if (Title(s, WatchlistKinds.TvShow, seriesWithPlays.Contains(s.Id)) is { } t) titles.Add(t);
        return titles;
    }

    public static LibraryTitle? Title(BaseItem item, string kind, bool played)
    {
        if (!item.ProviderIds.TryGetValue("Tmdb", out var tmdb) || string.IsNullOrEmpty(tmdb)) return null;
        return new LibraryTitle
        {
            Kind = kind,
            TmdbId = tmdb,
            Title = item.Name,
            ImdbId = item.ProviderIds.TryGetValue("Imdb", out var imdb) ? imdb : null,
            ReleaseDate = item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Genres = item.Genres?.Where(g => !string.IsNullOrWhiteSpace(g)).ToList() ?? new List<string>(),
            Played = played,
            AddedToLibrary = item.DateCreated == default ? DateTime.UtcNow : item.DateCreated.ToUniversalTime()
        };
    }

    public void Dispose()
    {
        lock (_timerLock) _timer?.Dispose();
        foreach (var s in _running.Values) s.Dispose();
    }
}
