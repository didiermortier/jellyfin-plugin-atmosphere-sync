using System;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Services;
using MediaBrowser.Common.Api;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Web.Controllers;

public class ServerSettingsRequest
{
    public string PublicServerUrl { get; set; } = string.Empty;

    /// <summary>Null or empty keeps the saved key.</summary>
    public string? TmdbApiKey { get; set; }

    /// <summary>Null keeps the saved choice.</summary>
    public bool? ShowRatingStars { get; set; }

    /// <summary>Null keeps the saved choice.</summary>
    public bool? ShowPopFeedScore { get; set; }
}

/// <summary>The admin page: server address, TMDb key, and who is connected.</summary>
[ApiController]
[Authorize(Policy = Policies.RequiresElevation)]
[Route("AtmosphereSync/Admin")]
public class AdminController : ControllerBase
{
    private readonly AccountStore _store;
    private readonly OAuthClient _oauth;
    private readonly WatchRetryQueue _queue;
    private readonly PlayRetryQueue _plays;
    private readonly RatingService _ratings;
    private readonly IUserManager _users;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<AdminController> _logger;

    public AdminController(AccountStore store, OAuthClient oauth, WatchRetryQueue queue, PlayRetryQueue plays, RatingService ratings, IUserManager users, IHttpClientFactory http, ILogger<AdminController> logger)
    {
        _store = store;
        _oauth = oauth;
        _queue = queue;
        _plays = plays;
        _ratings = ratings;
        _users = users;
        _http = http;
        _logger = logger;
    }

    [HttpGet("Status")]
    public ActionResult<object> Status()
    {
        LegacyMigration.TryRun(_users, _store, _queue, _logger);
        var cfg = Plugin.Instance!.Configuration;
        var accounts = _store.All().ToDictionary(a => a.JellyfinUserId);

        return Ok(new
        {
            publicServerUrl = cfg.PublicServerUrl,
            publicServerUrlProblem = string.IsNullOrEmpty(cfg.PublicServerUrl) ? null : OAuthClient.CheckPublicUrl(cfg.PublicServerUrl),
            oauthReady = OAuthClient.PublicUrl() != null,
            showRatingStars = cfg.ShowRatingStars,
            showPopFeedScore = cfg.ShowPopFeedScore,
            hasTmdbKey = !string.IsNullOrEmpty(cfg.TmdbApiKey),
            users = _users.GetUsers()
                .OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)
                .Select(u => new
                {
                    id = u.Id,
                    name = u.Username,
                    isAdmin = u.HasPermission(PermissionKind.IsAdministrator),
                    account = accounts.TryGetValue(u.Id, out var a) ? ConnectController.DescribeAccount(a, _queue.CountFor(u.Id) + _plays.CountFor(u.Id) + _ratings.CountWaiting(u.Id)) : null,
                }),
        });
    }

    /// <summary>Saves the settings, then checks that the internet can reach the OAuth files at the address.</summary>
    [HttpPost("Settings")]
    public async Task<ActionResult<object>> Settings([FromBody] ServerSettingsRequest request, CancellationToken ct)
    {
        var url = (request.PublicServerUrl ?? string.Empty).Trim().TrimEnd('/');
        if (url.EndsWith("/web", StringComparison.OrdinalIgnoreCase)) url = url[..^4];
        if (url.Length > 0 && OAuthClient.CheckPublicUrl(url) is { } problem)
            return BadRequest(new { message = problem });

        var plugin = Plugin.Instance!;
        plugin.Configuration.PublicServerUrl = url;
        if (!string.IsNullOrWhiteSpace(request.TmdbApiKey)) plugin.Configuration.TmdbApiKey = request.TmdbApiKey.Trim();
        if (request.ShowRatingStars.HasValue) plugin.Configuration.ShowRatingStars = request.ShowRatingStars.Value;
        if (request.ShowPopFeedScore.HasValue) plugin.Configuration.ShowPopFeedScore = request.ShowPopFeedScore.Value;
        plugin.SaveConfiguration();

        if (url.Length == 0)
            return Ok(new { saved = true, reachable = false, message = "Saved. Without a public address, users connect with an app password." });

        var (reachable, why) = await CheckReachableAsync(url, ct);
        return Ok(new { saved = true, reachable, message = reachable ? "Saved. Users can now connect with their Atmosphere sign-in." : "Saved, but " + why });
    }

    [HttpPost("Users/{userId}/Disconnect")]
    public async Task<ActionResult> DisconnectUser([FromRoute] Guid userId)
    {
        await ConnectController.DisconnectAsync(_store, _oauth, userId);
        return NoContent();
    }

    private async Task<(bool Ok, string Why)> CheckReachableAsync(string url, CancellationToken ct)
    {
        var metadataUrl = OAuthClient.ClientId(url);
        try
        {
            using var client = _http.CreateClient(HttpNames.Atproto);
            client.Timeout = TimeSpan.FromSeconds(10);
            using var resp = await client.GetAsync(metadataUrl, ct);
            if (!resp.IsSuccessStatusCode)
                return (false, $"{metadataUrl} answered {(int)resp.StatusCode}. Check that the address points at this Jellyfin server.");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var id = doc.RootElement.TryGetProperty("client_id", out var c) ? c.GetString() : null;
            return id == metadataUrl ? (true, string.Empty) : (false, "the address answers, but not with this server's sign-in file.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (false, $"this server could not open {metadataUrl} ({ex.Message}). Atmosphere servers must reach it from the internet.");
        }
    }
}
