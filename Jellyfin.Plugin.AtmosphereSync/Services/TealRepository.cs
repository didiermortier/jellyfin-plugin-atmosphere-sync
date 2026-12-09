using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>Writes teal.fm records: finished plays (fm.teal.feed.play) and now playing (fm.teal.actor.status).</summary>
public class TealRepository
{
    public const string PlayCollection = "fm.teal.feed.play";
    public const string StatusCollection = "fm.teal.actor.status";

    // Where the listening happened. The server's own address stays private, so this names Jellyfin itself.
    public const string MusicServiceUri = "https://jellyfin.org";

    private const string TidAlphabet = "234567abcdefghijklmnopqrstuvwxyz";

    private readonly PdsClient _pds;
    private readonly ILogger<TealRepository> _logger;

    public TealRepository(PdsClient pds, ILogger<TealRepository> logger)
    {
        _pds = pds;
        _logger = logger;
    }

    /// <summary>"eu.didiermortier.atmospheresync/2.1.0", the format teal.fm asks for.</summary>
    public static string ClientAgent
    {
        get
        {
            var v = typeof(Plugin).Assembly.GetName().Version;
            var version = v == null ? "unknown" : $"{v.Major}.{v.Minor}.{Math.Max(v.Build, 0)}";
            return "eu.didiermortier.atmospheresync/" + version;
        }
    }

    /// <summary>
    /// Writes one play. True when the record is on the PDS, also when an earlier attempt already
    /// wrote it but its answer got lost.
    /// </summary>
    public async Task<bool> CreatePlayAsync(AtmosphereAccount a, PendingPlay play, CancellationToken ct = default)
    {
        var record = PlayView(play);
        record["$type"] = PlayCollection;

        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection = PlayCollection, rkey = play.RecordKey, record }, ct);
        if (resp.Ok) return true;

        // Status 0 means no answer, or no usable session: nothing to look up.
        if (resp.Status != 0)
        {
            var existing = await _pds.GetAsync(a.JellyfinUserId,
                $"com.atproto.repo.getRecord?repo={Uri.EscapeDataString(a.Did)}&collection={PlayCollection}&rkey={play.RecordKey}", ct);
            if (existing.Ok)
            {
                _logger.LogInformation("{Label} was already on the PDS", play.Label);
                return true;
            }
        }

        _logger.LogError("Writing the play of {Label} for {Handle} failed: {Status} {Body}", play.Label, a.Handle, resp.Status, resp.Body);
        return false;
    }

    /// <summary>Sets "now playing". It ends by itself at <paramref name="expiresAt"/>.</summary>
    public async Task<bool> SetStatusAsync(AtmosphereAccount a, PendingPlay play, DateTime expiresAt, CancellationToken ct = default)
    {
        var record = new Dictionary<string, object>
        {
            ["$type"] = StatusCollection,
            ["time"] = Timestamp(DateTime.UtcNow),
            ["expiry"] = Timestamp(expiresAt),
            ["item"] = PlayView(play),
        };
        return await PutStatusAsync(a, record, ct);
    }

    /// <summary>Ends "now playing" the way teal.fm's own scrobbler does: a status that has already expired.</summary>
    public async Task<bool> ClearStatusAsync(AtmosphereAccount a, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var record = new Dictionary<string, object>
        {
            ["$type"] = StatusCollection,
            ["time"] = Timestamp(now),
            ["expiry"] = Timestamp(now.AddMinutes(-1)),
            ["item"] = new Dictionary<string, object> { ["trackName"] = string.Empty, ["artists"] = Array.Empty<object>() },
        };
        return await PutStatusAsync(a, record, ct);
    }

    private async Task<bool> PutStatusAsync(AtmosphereAccount a, Dictionary<string, object> record, CancellationToken ct)
    {
        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.putRecord",
            new { repo = a.Did, collection = StatusCollection, rkey = "self", record }, ct);
        if (!resp.Ok) _logger.LogWarning("Now playing for {Handle} failed: {Status} {Body}", a.Handle, resp.Status, resp.Body);
        return resp.Ok;
    }

    /// <summary>The fields a play and a now-playing status share (fm.teal.feed.defs#playView).</summary>
    private static Dictionary<string, object> PlayView(PendingPlay p)
    {
        var view = new Dictionary<string, object>
        {
            ["trackName"] = p.TrackName,
            ["artists"] = p.Artists.Select(x =>
            {
                var artist = new Dictionary<string, object> { ["artistName"] = x.Name };
                if (!string.IsNullOrEmpty(x.MbId)) artist["artistMbId"] = x.MbId;
                return artist;
            }).ToList(),
            ["musicServiceUri"] = MusicServiceUri,
            ["submissionClientAgent"] = ClientAgent,
            ["playedTime"] = Timestamp(p.PlayedAt),
        };
        if (!string.IsNullOrEmpty(p.ReleaseName)) view["releaseName"] = p.ReleaseName;
        if (p.DurationSeconds is > 0) view["duration"] = p.DurationSeconds.Value;
        if (!string.IsNullOrEmpty(p.TrackMbId)) view["trackMbId"] = p.TrackMbId;
        if (!string.IsNullOrEmpty(p.RecordingMbId)) view["recordingMbId"] = p.RecordingMbId;
        if (!string.IsNullOrEmpty(p.ReleaseMbId)) view["releaseMbId"] = p.ReleaseMbId;
        return view;
    }

    /// <summary>
    /// An atproto TID for a moment in time: 53 bits of microseconds and 10 random bits, as 13 sortable
    /// base32 characters. Plays sort by when they were heard.
    /// </summary>
    public static string NewTid(DateTime at)
    {
        var micros = (long)(at.ToUniversalTime() - DateTime.UnixEpoch).Ticks / 10;
        var value = ((micros & ((1L << 53) - 1)) << 10) | (long)RandomNumberGenerator.GetInt32(1024);
        var chars = new char[13];
        for (var i = 12; i >= 0; i--)
        {
            chars[i] = TidAlphabet[(int)(value & 31)];
            value >>= 5;
        }

        return new string(chars);
    }

    private static string Timestamp(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
