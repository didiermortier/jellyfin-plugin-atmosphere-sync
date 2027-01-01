using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// The background loop that lets users forget about the plugin. Every few minutes it retries watches
/// plays, book progress and ratings that failed to post; every few hours it renews idle sessions so they never expire. On the first
/// pass it also moves a 1.x account to its new owner.
/// </summary>
public class WatchRetryService : IHostedService, IDisposable
{
    private static readonly TimeSpan FirstDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromHours(6);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IUserManager _userManager;
    private readonly AccountStore _store;
    private readonly WatchRetryQueue _queue;
    private readonly PdsClient _pds;
    private readonly MusicService _music;
    private readonly BookService _books;
    private readonly RatingService _ratings;
    private readonly ILibraryManager _library;
    private readonly ILogger<WatchRetryService> _logger;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private DateTime _lastKeepAlive = DateTime.MinValue;

    public WatchRetryService(
        IServiceScopeFactory scopeFactory,
        IUserManager userManager,
        AccountStore store,
        WatchRetryQueue queue,
        PdsClient pds,
        MusicService music,
        BookService books,
        RatingService ratings,
        ILibraryManager library,
        ILogger<WatchRetryService> logger)
    {
        _scopeFactory = scopeFactory;
        _userManager = userManager;
        _store = store;
        _queue = queue;
        _pds = pds;
        _music = music;
        _books = books;
        _ratings = ratings;
        _library = library;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        LegacyMigration.TryRun(_userManager, _store, _queue, _logger);
        _cts = new CancellationTokenSource();
        _loop = Task.Run(() => RunAsync(_cts.Token));
        _logger.LogInformation("Atmosphere Sync background service started");
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _cts?.Cancel();
        if (_loop != null)
        {
            try { await _loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { /* shutting down */ }
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(FirstDelay, token);
            using var timer = new PeriodicTimer(Interval);
            do
            {
                LegacyMigration.TryRun(_userManager, _store, _queue, _logger);

                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IPopFeedService>().RetryQueuedWatchesAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Error while retrying queued watches");
                }

                try
                {
                    await _music.RetryQueuedPlaysAsync(token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Error while retrying queued plays");
                }

                try
                {
                    await _books.RetryUnsentAsync(id => _library.GetItemById(id) as MediaBrowser.Controller.Entities.AudioBook, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Error while retrying book progress");
                }

                try
                {
                    await _ratings.RetryQueuedAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Error while retrying queued ratings");
                }

                if (DateTime.UtcNow - _lastKeepAlive > KeepAliveInterval)
                {
                    _lastKeepAlive = DateTime.UtcNow;
                    try
                    {
                        await _pds.KeepAliveAsync(token);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Error while renewing sessions");
                    }
                }
            }
            while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
    }
}
