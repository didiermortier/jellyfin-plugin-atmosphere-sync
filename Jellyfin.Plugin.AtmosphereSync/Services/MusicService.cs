using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Audio;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Music to teal.fm. A song that starts becomes "now playing"; a song heard long enough becomes a play.
/// Singleton: it remembers what each user is playing.
/// </summary>
public class MusicService
{
    // teal.fm's rule (fm.teal.feed.play): the whole track if it is under 2 minutes,
    // otherwise half the track, at most 4 minutes.
    private static readonly TimeSpan ShortTrack = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaxNeeded = TimeSpan.FromMinutes(4);

    // Clients report the end of a song a little early.
    private static readonly TimeSpan EndSlack = TimeSpan.FromSeconds(3);

    // After a song stops, wait this long for the next one before clearing "now playing".
    private static readonly TimeSpan ClearDelay = TimeSpan.FromSeconds(20);

    // A status ends by itself a little after the song would.
    private static readonly TimeSpan StatusSlack = TimeSpan.FromMinutes(1);

    private readonly AccountStore _store;
    private readonly TealRepository _teal;
    private readonly PlayRetryQueue _queue;
    private readonly ILogger<MusicService> _logger;

    // (user, session, item) -> when the song started. Gives playedTime its real start.
    private readonly ConcurrentDictionary<(Guid, string, Guid), DateTime> _started = new();

    // user -> a number that changes on every start, so a delayed clear knows whether a new song began.
    private readonly ConcurrentDictionary<Guid, long> _statusGeneration = new();

    // (user, item) -> when its last play was handled. A stop without a start for a song handled moments
    // ago is the same play reported twice. Playing a song again always sends a new start.
    private readonly ConcurrentDictionary<(Guid, Guid), DateTime> _recent = new();
    // A stop without a start for a song posted this recently is the same play reported again. Feishin 1.17 sent
    // one 10 minutes after the real stop. A real replay always sends a new start, so a long window is safe.
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromHours(3);

    public MusicService(AccountStore store, TealRepository teal, PlayRetryQueue queue, ILogger<MusicService> logger)
    {
        _store = store;
        _teal = teal;
        _queue = queue;
        _logger = logger;
    }

    /// <summary>Songs only. Audiobooks wait for the books phase.</summary>
    public static bool IsSong(BaseItem? item) => item is Audio && item is not AudioBook;

    public async Task OnTrackStartedAsync(Guid userId, string sessionId, Audio track, TimeSpan position)
    {
        var a = _store.Get(userId);
        if (a == null || !a.SyncMusic || a.NeedsReconnect) return;

        var now = DateTime.UtcNow;
        _started[(userId, sessionId, track.Id)] = now - position;
        var generation = _statusGeneration.AddOrUpdate(userId, 1, (_, g) => g + 1);

        if (!a.ShareNowPlaying) return;

        var length = Length(track);
        var remaining = length > position ? length - position : TimeSpan.Zero;
        var expires = now + (remaining > TimeSpan.Zero ? remaining : TimeSpan.FromMinutes(10)) + StatusSlack;
        var play = ToPlay(userId, track, now - position);

        // A newer song may already have started while we were busy.
        if (_statusGeneration.TryGetValue(userId, out var current) && current != generation) return;
        if (await _teal.SetStatusAsync(a, play, expires))
            _logger.LogDebug("Now playing for {Handle}: {Label}", a.Handle, play.Label);
    }

    public async Task OnTrackStoppedAsync(Guid userId, string sessionId, Audio track, long? positionTicks, bool playedToCompletion)
    {
        var a = _store.Get(userId);
        if (a == null || !a.SyncMusic) return;

        var now = DateTime.UtcNow;
        var length = Length(track);
        var heard = positionTicks.HasValue ? TimeSpan.FromTicks(positionTicks.Value) : (TimeSpan?)null;

        var hadStart = _started.TryRemove((userId, sessionId, track.Id), out var s);
        var startedAt = hadStart ? s : now - (heard ?? length);

        if (a.ShareNowPlaying) ScheduleClear(userId);

        if (!CountsAsPlayed(length, heard, playedToCompletion))
        {
            _logger.LogDebug("{Name}: heard {Heard} of {Length}, not a play", track.Name, heard, length);
            return;
        }

        if (!Remember(userId, track.Id, hadStart))
        {
            _logger.LogDebug("{Name}: stop reported twice, already handled", track.Name);
            return;
        }

        var play = ToPlay(userId, track, startedAt);

        if (a.NeedsReconnect)
        {
            _queue.Enqueue(play);
            return;
        }

        if (await _teal.CreatePlayAsync(a, play))
        {
            _logger.LogInformation("Played {Label} for {Handle}", play.Label, a.Handle);
            _store.AddActivity(userId, $"Played {play.Label} on teal.fm", true);
        }
        else
        {
            _queue.Enqueue(play);
        }
    }

    /// <summary>Called by the background loop.</summary>
    public async Task RetryQueuedPlaysAsync(CancellationToken ct)
    {
        foreach (var play in _queue.GetDue())
        {
            ct.ThrowIfCancellationRequested();
            var a = _store.Get(play.JellyfinUserId);
            if (a == null || !a.SyncMusic)
            {
                // Disconnected or switched off: nobody wants this play any more.
                _queue.Remove(play.Id);
                continue;
            }

            if (a.NeedsReconnect) continue;

            if (await _teal.CreatePlayAsync(a, play, ct))
            {
                _queue.Remove(play.Id);
                _store.AddActivity(a.JellyfinUserId, $"Played {play.Label} on teal.fm (sent late)", true);
            }
            else
            {
                _queue.MarkFailed(play.Id);
            }
        }
    }

    /// <summary>teal.fm's completion rule. Without a position the client could not tell, so trust Jellyfin.</summary>
    public static bool CountsAsPlayed(TimeSpan length, TimeSpan? heard, bool playedToCompletion)
    {
        if (heard == null) return playedToCompletion;
        if (length <= TimeSpan.Zero) return playedToCompletion;

        var needed = length < ShortTrack
            ? length - EndSlack
            : TimeSpan.FromTicks(Math.Min(length.Ticks / 2, MaxNeeded.Ticks));
        return heard.Value >= needed;
    }

    private void ScheduleClear(Guid userId)
    {
        var generation = _statusGeneration.GetValueOrDefault(userId);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ClearDelay);
                if (_statusGeneration.GetValueOrDefault(userId) != generation) return; // the next song started
                var a = _store.Get(userId);
                if (a == null || a.NeedsReconnect || !a.ShareNowPlaying) return;
                await _teal.ClearStatusAsync(a);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not clear now playing");
            }
        });
    }

    /// <summary>False when this is a repeated stop of a play that was just handled.</summary>
    private bool Remember(Guid userId, Guid itemId, bool hadStart)
    {
        var now = DateTime.UtcNow;
        foreach (var old in _recent.Where(kv => now - kv.Value > RepeatWindow).Select(kv => kv.Key).ToList())
            _recent.TryRemove(old, out _);

        if (!hadStart && _recent.TryGetValue((userId, itemId), out var last) && now - last < RepeatWindow)
            return false;

        _recent[(userId, itemId)] = now;
        return true;
    }

    private static TimeSpan Length(BaseItem item) => TimeSpan.FromTicks(Math.Max(item.RunTimeTicks ?? 0, 0));

    private static PendingPlay ToPlay(Guid userId, Audio track, DateTime startedAt)
    {
        var artistNames = (track.Artists?.Count > 0 ? track.Artists : track.AlbumArtists) ?? Array.Empty<string>();
        var names = artistNames.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();

        // Jellyfin keeps one artist MBID per track; it only names the artist when there is just one.
        var artistMbId = names.Count == 1 ? Mbid(track, MetadataProvider.MusicBrainzArtist) : null;
        var artists = names.Select(n => new TealArtist { Name = n, MbId = artistMbId }).ToList();
        if (artists.Count == 0) artists.Add(new TealArtist { Name = "Unknown artist" });

        var seconds = (int)Length(track).TotalSeconds;
        return new PendingPlay
        {
            JellyfinUserId = userId,
            ItemId = track.Id,
            RecordKey = TealRepository.NewTid(startedAt),
            TrackName = string.IsNullOrWhiteSpace(track.Name) ? "Unknown track" : track.Name,
            Artists = artists,
            ReleaseName = string.IsNullOrWhiteSpace(track.Album) ? null : track.Album,
            DurationSeconds = seconds > 0 ? seconds : null,
            TrackMbId = Mbid(track, MetadataProvider.MusicBrainzTrack),
            RecordingMbId = Mbid(track, MetadataProvider.MusicBrainzRecording),
            ReleaseMbId = Mbid(track, MetadataProvider.MusicBrainzAlbum),
            PlayedAt = startedAt,
        };
    }

    /// <summary>teal.fm wants MBIDs as "mbid:&lt;uuid&gt;". Anything that is not a single uuid is left out.</summary>
    private static string? Mbid(BaseItem item, MetadataProvider provider)
    {
        var raw = item.GetProviderId(provider)?.Trim();
        return Guid.TryParse(raw, out var id) ? "mbid:" + id.ToString("D") : null;
    }
}
