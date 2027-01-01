using System;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Web.Controllers;

/// <summary>
/// The public side of OAuth: Atmosphere servers fetch the client metadata and keys from here,
/// and the user's browser comes back to the callback. No Jellyfin login, by design.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route(OAuthClient.RoutePrefix)]
public class OAuthController : ControllerBase
{
    private readonly OAuthClient _oauth;
    private readonly IPopFeedService _popFeed;
    private readonly AccountStore _store;
    private readonly RatingService _ratings;
    private readonly ILogger<OAuthController> _logger;

    public OAuthController(OAuthClient oauth, IPopFeedService popFeed, AccountStore store, RatingService ratings, ILogger<OAuthController> logger)
    {
        _oauth = oauth;
        _popFeed = popFeed;
        _store = store;
        _ratings = ratings;
        _logger = logger;
    }

    [HttpGet("client-metadata.json")]
    public ActionResult ClientMetadata()
    {
        var url = OAuthClient.PublicUrl();
        if (url == null) return NotFound();
        Response.Headers.CacheControl = "public, max-age=600";
        return new JsonResult(_oauth.ClientMetadata(url));
    }

    [HttpGet("jwks.json")]
    public ActionResult Jwks()
    {
        if (OAuthClient.PublicUrl() == null) return NotFound();
        Response.Headers.CacheControl = "public, max-age=600";
        return new JsonResult(_oauth.Jwks());
    }

    [HttpGet("Callback")]
    public async Task<ActionResult> Callback(
        [FromQuery] string? code, [FromQuery] string? state, [FromQuery] string? iss,
        [FromQuery] string? error, [FromQuery(Name = "error_description")] string? errorDescription,
        CancellationToken ct)
    {
        string message;
        try
        {
            if (!string.IsNullOrEmpty(error))
            {
                message = error == "access_denied" ? "You cancelled the sign-in." : errorDescription ?? error;
            }
            else
            {
                var account = await _oauth.CompleteAsync(state, code, iss, ct);
                await _popFeed.EnsureListsAsync(account, force: true);
                _ratings.RetrySoon(account.JellyfinUserId); // may have waited for the permission this sign-in gave
                _store.AddActivity(account.JellyfinUserId, $"Connected as @{account.Handle}", true);
                return Redirect(ConnectPage("connected=1"));
            }
        }
        catch (AtprotoException ex)
        {
            message = ex.Message;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "OAuth callback failed");
            message = "Something went wrong while finishing the sign-in. Try again.";
        }

        return Redirect(ConnectPage("error=" + Uri.EscapeDataString(message)));
    }

    private static string ConnectPage(string query) => $"{OAuthClient.PublicUrl() ?? string.Empty}/AtmosphereSync/Connect?{query}";
}
