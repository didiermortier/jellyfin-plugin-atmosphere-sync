using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Jellyfin.Plugin.AtmosphereSync.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AtmosphereSync.Web.Controllers;

public class HandleRequest
{
    public string Handle { get; set; } = string.Empty;
}

public class AppPasswordRequest
{
    public string Handle { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class SyncSettingsRequest
{
    public bool? SyncMovies { get; set; }
    public bool? SyncTvShows { get; set; }
    public bool? SyncMusic { get; set; }
    public bool? ShareNowPlaying { get; set; }
    public bool? SyncBooks { get; set; }
    public bool? SyncWatchlist { get; set; }
    public bool? SyncRatings { get; set; }
}

/// <summary>
/// Each Jellyfin user's own page and API. Any signed-in user can connect, change and disconnect
/// their own account; nobody can touch someone else's here (admins use AdminController for that).
/// </summary>
[ApiController]
[Route("AtmosphereSync")]
public class ConnectController : ControllerBase
{
    private readonly AccountStore _store;
    private readonly OAuthClient _oauth;
    private readonly PdsClient _pds;
    private readonly IPopFeedService _popFeed;
    private readonly WatchRetryQueue _queue;
    private readonly PlayRetryQueue _plays;
    private readonly IUserManager _users;
    private readonly WatchlistService _watchlist;
    private readonly RatingService _ratings;

    public ConnectController(AccountStore store, OAuthClient oauth, PdsClient pds, IPopFeedService popFeed, WatchRetryQueue queue, PlayRetryQueue plays, IUserManager users, WatchlistService watchlist, RatingService ratings)
    {
        _watchlist = watchlist;
        _ratings = ratings;
        _store = store;
        _oauth = oauth;
        _pds = pds;
        _popFeed = popFeed;
        _queue = queue;
        _plays = plays;
        _users = users;
    }

    /// <summary>The Connect page. Public so a link works from anywhere; the page itself asks Jellyfin who you are.</summary>
    [HttpGet("Connect")]
    [AllowAnonymous]
    public ActionResult ConnectPage()
    {
        using var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.connect.html");
        if (stream == null) return NotFound();
        using var reader = new StreamReader(stream);
        Response.Headers.CacheControl = "no-store";
        return Content(reader.ReadToEnd(), "text/html; charset=utf-8");
    }

    [HttpGet("Me")]
    [Authorize]
    public ActionResult<object> Me()
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        return Ok(Describe(userId));
    }

    [HttpPost("Me/OAuth")]
    [Authorize]
    public async Task<ActionResult<object>> StartOAuth([FromBody] HandleRequest request, CancellationToken ct)
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        try
        {
            return Ok(new { url = await _oauth.StartAsync(userId, request.Handle, ct) });
        }
        catch (AtprotoException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("Me/AppPassword")]
    [Authorize]
    public async Task<ActionResult<object>> AppPassword([FromBody] AppPasswordRequest request, CancellationToken ct)
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        try
        {
            var account = await _pds.LoginWithAppPasswordAsync(userId, request.Handle, request.Password, ct);
            await _popFeed.EnsureListsAsync(account, force: true);
            _ratings.RetrySoon(userId);
            _store.AddActivity(userId, $"Connected as @{account.Handle}", true);
            return Ok(Describe(userId));
        }
        catch (AtprotoException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpPost("Me/Settings")]
    [Authorize]
    public ActionResult<object> Settings([FromBody] SyncSettingsRequest request)
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        var wasOn = _store.Get(userId)?.SyncWatchlist ?? false;
        // Before the switch goes on: what is rated now was not meant to be shared.
        if (request.SyncRatings == true && _store.Get(userId) is { SyncRatings: false } before) _ratings.NoteExisting(before);
        var updated = _store.Update(userId, a =>
        {
            if (request.SyncMovies.HasValue) a.SyncMovies = request.SyncMovies.Value;
            if (request.SyncTvShows.HasValue) a.SyncTvShows = request.SyncTvShows.Value;
            if (request.SyncMusic.HasValue) a.SyncMusic = request.SyncMusic.Value;
            if (request.ShareNowPlaying.HasValue) a.ShareNowPlaying = request.ShareNowPlaying.Value;
            if (request.SyncBooks.HasValue) a.SyncBooks = request.SyncBooks.Value;
            if (request.SyncWatchlist.HasValue) a.SyncWatchlist = request.SyncWatchlist.Value;
            if (request.SyncRatings.HasValue) a.SyncRatings = request.SyncRatings.Value;
        });
        // Switched on: fill the watchlist now instead of waiting for the nightly task.
        if (updated != null && updated.SyncWatchlist && !wasOn) _watchlist.RunSoon(userId);
        return updated == null ? NotFound(new { message = "Connect an account first." }) : Ok(Describe(userId));
    }

    /// <summary>Looks for the PopFeed lists again, for users who opened PopFeed after connecting.</summary>
    [HttpPost("Me/Refresh")]
    [Authorize]
    public async Task<ActionResult<object>> Refresh()
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        var a = _store.Get(userId);
        if (a == null) return NotFound(new { message = "Connect an account first." });
        await _popFeed.EnsureListsAsync(a, force: true);
        return Ok(Describe(userId));
    }

    [HttpPost("Me/Disconnect")]
    [Authorize]
    public async Task<ActionResult<object>> Disconnect()
    {
        var userId = WebHelpers.UserId(User);
        if (userId == Guid.Empty) return Unauthorized();
        await DisconnectAsync(_store, _oauth, userId);
        return Ok(Describe(userId));
    }

    internal static async Task DisconnectAsync(AccountStore store, OAuthClient oauth, Guid userId)
    {
        var a = store.Get(userId);
        if (a == null) return;
        if (a.AuthMethod == AuthMethods.OAuth) await oauth.RevokeAsync(a);
        store.Remove(userId);
    }

    private object Describe(Guid userId)
    {
        var user = _users.GetUserById(userId);
        var a = _store.Get(userId);
        return new
        {
            userName = user?.Username ?? string.Empty,
            oauthAvailable = OAuthClient.PublicUrl() != null,
            account = a == null ? null : DescribeAccount(a, _queue.CountFor(userId) + _plays.CountFor(userId) + _ratings.CountWaiting(userId)),
        };
    }

    internal static object DescribeAccount(AtmosphereAccount a, int queued) => new
    {
        handle = a.Handle,
        did = a.Did,
        server = WebHelpers.ShortHost(a.PdsUrl),
        authMethod = a.AuthMethod,
        connectedAt = a.ConnectedAt,
        needsReconnect = a.NeedsReconnect,
        lastError = a.LastError,
        syncMovies = a.SyncMovies,
        syncTvShows = a.SyncTvShows,
        syncMusic = a.SyncMusic,
        shareNowPlaying = a.ShareNowPlaying,
        syncBooks = a.SyncBooks,
        syncWatchlist = a.SyncWatchlist,
        syncRatings = a.SyncRatings,
        canWriteReviews = a.CanWriteReviews,
        hasMovieLists = a.HasMovieLists,
        hasTvLists = a.HasTvLists,
        queued,
        activity = a.RecentActivity.Select(x => new { at = x.At, text = x.Text, ok = x.Ok }),
    };
}
