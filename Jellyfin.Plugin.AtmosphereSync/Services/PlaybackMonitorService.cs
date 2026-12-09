using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Listens to playback and syncs for every user in the session who has connected an account.
/// Movies: on 90%+ completion. TV: on start (new show or new season) and on the last episode of a season.
/// Music: now playing on start, a play on stop when heard long enough (see MusicService).
/// Audiobooks: reading progress on stop (see BookService).
/// </summary>
public class PlaybackMonitorService : IHostedService, IDisposable
{
    private const double FinishedPercent = 90.0;

    private readonly ISessionManager _sessionManager;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AccountStore _store;
    private readonly MusicService _music;
    private readonly BookService _books;
    private readonly ILogger<PlaybackMonitorService> _logger;

    public PlaybackMonitorService(
        ISessionManager sessionManager,
        IServiceScopeFactory scopeFactory,
        AccountStore store,
        MusicService music,
        BookService books,
        ILogger<PlaybackMonitorService> logger)
    {
        _sessionManager = sessionManager;
        _scopeFactory = scopeFactory;
        _store = store;
        _music = music;
        _books = books;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart += OnPlaybackStart;
        _sessionManager.PlaybackStopped += OnPlaybackStopped;
        _logger.LogInformation("Atmosphere Sync playback monitor started");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
        return Task.CompletedTask;
    }

    private static readonly long PositionSlack = TimeSpan.FromSeconds(10).Ticks;

    /// <summary>
    /// The position a client reported, if it can be true. Some clients send it in the wrong unit: Feishin 1.17
    /// sends 1000 times the real value (a 147 s song stopped "at 41 hours"). A position past the end that fits
    /// once divided by 1000 is read that way; any other position past the end is unknown (null).
    /// </summary>
    public static long? SanePosition(long? positionTicks, long? lengthTicks)
    {
        if (positionTicks == null) return null;
        var position = Math.Max(positionTicks.Value, 0);
        var length = lengthTicks ?? 0;
        if (length <= 0 || position <= length + PositionSlack) return position;
        if (position / 1000 <= length + PositionSlack) return Math.Min(position / 1000, length);
        return null;
    }

    private async void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
    {
        try
        {
            if (MusicService.IsSong(e.Item))
            {
                var position = TimeSpan.FromTicks(SanePosition(e.PlaybackPositionTicks, e.Item!.RunTimeTicks) ?? 0);
                foreach (var userId in ConnectedUsers(e))
                    await _music.OnTrackStartedAsync(userId, SessionKey(e), (Audio)e.Item, position);
                return;
            }

            if (e.Item is not Episode && e.Item is not Movie) return;

            var length = e.Item.RunTimeTicks ?? 0;
            var fromBeginning = FreshStarts.IsFromBeginning(SanePosition(e.PlaybackPositionTicks, length), length);
            foreach (var userId in ConnectedUsers(e))
            {
                // Lets a same-day rewatch count (see FreshStarts).
                if (fromBeginning) FreshStarts.Note(userId, e.Item.Id);
                if (e.Item is Episode)
                    await RunAsync(s => s.OnTvPlaybackDetectedAsync(userId, e.Item, isFinished: false));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing playback start");
        }
    }

    private async void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
    {
        try
        {
            if (MusicService.IsSong(e.Item))
            {
                foreach (var userId in ConnectedUsers(e))
                    await _music.OnTrackStoppedAsync(userId, SessionKey(e), (Audio)e.Item, SanePosition(e.PlaybackPositionTicks, e.Item!.RunTimeTicks), e.PlayedToCompletion);
                return;
            }

            if (e.Item is AudioBook book)
            {
                foreach (var userId in ConnectedUsers(e))
                    await _books.OnBookStoppedAsync(userId, book, SanePosition(e.PlaybackPositionTicks, book.RunTimeTicks), e.PlayedToCompletion);
                return;
            }

            if (e.Item == null || (e.Item is not Movie && e.Item is not Episode)) return;

            var totalTicks = e.Item.RunTimeTicks ?? 0;
            if (totalTicks <= 0) return;
            var position = SanePosition(e.PlaybackPositionTicks, totalTicks);
            var finished = position == null ? e.PlayedToCompletion : (double)position.Value / totalTicks * 100 >= FinishedPercent;
            if (!finished) return;

            foreach (var userId in ConnectedUsers(e))
            {
                if (e.Item is Movie)
                    await RunAsync(s => s.OnMovieFinishedAsync(userId, e.Item));
                else
                    await RunAsync(s => s.OnTvPlaybackDetectedAsync(userId, e.Item, isFinished: true));
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing playback stop");
        }
    }

    /// <summary>Users in this playback (SyncPlay can have several) who have an account here.</summary>
    private Guid[] ConnectedUsers(PlaybackProgressEventArgs e)
    {
        var ids = e.Users?.Select(u => u.Id).ToList() ?? new();
        if (ids.Count == 0 && e.Session != null && e.Session.UserId != Guid.Empty) ids.Add(e.Session.UserId);
        return ids.Distinct().Where(id => _store.Get(id) != null).ToArray();
    }

    private static string SessionKey(PlaybackProgressEventArgs e) => e.Session?.Id ?? e.DeviceId ?? string.Empty;

    private async Task RunAsync(Func<IPopFeedService, Task> work)
    {
        using var scope = _scopeFactory.CreateScope();
        await work(scope.ServiceProvider.GetRequiredService<IPopFeedService>());
    }

    public void Dispose()
    {
        _sessionManager.PlaybackStart -= OnPlaybackStart;
        _sessionManager.PlaybackStopped -= OnPlaybackStopped;
    }
}
