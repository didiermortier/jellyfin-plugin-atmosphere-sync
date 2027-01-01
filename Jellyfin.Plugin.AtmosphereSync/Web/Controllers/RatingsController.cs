using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Jellyfin.Plugin.AtmosphereSync.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AtmosphereSync.Web.Controllers;

public class RatingRequest
{
    /// <summary>1-10 (half stars), or null to take the stars away.</summary>
    public int? Rating { get; set; }
}

public class ReviewRequest
{
    public int? Rating { get; set; }
    public string? Text { get; set; }
    public bool Spoilers { get; set; }
}

/// <summary>The stars and the review on a movie or show page. Every call is about the signed-in user only.</summary>
[ApiController]
[Authorize]
[Route("AtmosphereSync")]
public class RatingsController : ControllerBase
{
    private const int MaxReviewLength = 20000;
    private const string NotRateable = "Only movies and shows can be rated.";

    private readonly ILibraryManager _library;
    private readonly IUserManager _users;
    private readonly IUserDataManager _userData;
    private readonly AccountStore _store;
    private readonly RatingService _ratings;
    private readonly PopFeedScores _scores;

    public RatingsController(ILibraryManager library, IUserManager users, IUserDataManager userData, AccountStore store, RatingService ratings, PopFeedScores scores)
    {
        _library = library;
        _users = users;
        _userData = userData;
        _store = store;
        _ratings = ratings;
        _scores = scores;
    }

    /// <summary>The script that draws the stars. Public, like the rest of the web client's files.</summary>
    [HttpGet("ratings.js")]
    [AllowAnonymous]
    public ActionResult Script()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.ratings.js");
        if (stream == null) return NotFound();
        using var reader = new StreamReader(stream);
        // The address carries the build id (see RatingScriptInjector), so a new build is a new address.
        Response.Headers.CacheControl = "public, max-age=604800";
        return Content(reader.ReadToEnd(), "text/javascript; charset=utf-8");
    }

    /// <summary>PopFeed's own app icon, for the score.</summary>
    [HttpGet("popfeed.png")]
    [AllowAnonymous]
    public ActionResult PopFeedLogo()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.popfeed.png");
        if (stream == null) return NotFound();
        Response.Headers.CacheControl = "public, max-age=604800";
        return File(stream, "image/png");
    }

    [HttpGet("Ratings/{itemId}")]
    public ActionResult<object> Get([FromRoute] Guid itemId)
    {
        var (userId, item) = Find(itemId);
        return item == null ? NotFound() : Ok(Describe(userId, item));
    }

    [HttpPost("Ratings/{itemId}")]
    public ActionResult<object> Rate([FromRoute] Guid itemId, [FromBody] RatingRequest request)
    {
        var (userId, item) = Find(itemId);
        if (item == null) return NotFound();
        if (!RatingService.CanRate(item)) return BadRequest(new { message = NotRateable });
        if (request.Rating is < 1 or > 10) return BadRequest(new { message = "A rating is 1 to 10, or empty." });
        _ratings.RateOnPage(userId, item, request.Rating);
        return Ok(Describe(userId, item));
    }

    /// <summary>Everybody's rating on PopFeed. Empty when there is none or the admin switched it off.</summary>
    [HttpGet("Ratings/{itemId}/Everyone")]
    public async Task<ActionResult<object>> Everyone([FromRoute] Guid itemId)
    {
        var (_, item) = Find(itemId);
        if (item == null) return NotFound();
        var work = Plugin.Instance?.Configuration.ShowPopFeedScore == true ? RatingService.WorkOf(item) : null;
        var score = work == null ? null : await _scores.GetAsync(work);
        return Ok(new { average = score?.Average, total = score?.Total ?? 0 });
    }

    /// <summary>fresh skips the short cache, for when the user is about to edit.</summary>
    [HttpGet("Ratings/{itemId}/Review")]
    public async Task<ActionResult<object>> GetReview([FromRoute] Guid itemId, [FromQuery] bool fresh = false)
    {
        var (userId, item) = Find(itemId);
        if (item == null) return NotFound();
        var (a, work, problem) = ForReview(userId, item);
        if (problem != null) return BadRequest(new { message = problem });
        var (read, review) = await _ratings.GetReviewAsync(a!, work!, fresh);
        if (!read) return StatusCode(502, new { message = "Could not read your reviews. Try again in a moment." });
        // Spelled out: Jellyfin writes the names of a class with capitals, the page reads them without.
        return Ok(new { review = review == null ? null : new { text = review.Text, spoilers = review.Spoilers } });
    }

    [HttpPost("Ratings/{itemId}/Review")]
    public async Task<ActionResult<object>> SaveReview([FromRoute] Guid itemId, [FromBody] ReviewRequest request)
    {
        var (userId, item) = Find(itemId);
        if (item == null) return NotFound();
        var (a, work, problem) = ForReview(userId, item);
        var text = (request.Text ?? string.Empty).Trim();
        if (text.Length == 0) problem ??= "Write something first.";
        if (text.Length > MaxReviewLength) problem ??= $"This is too long. The limit is {MaxReviewLength} characters.";
        if (request.Rating is < 1 or > 10) problem ??= "A rating is 1 to 10, or empty.";
        if (problem != null) return BadRequest(new { message = problem });

        var failed = await _ratings.SaveReviewAsync(a!, item, work!, request.Rating, text, request.Spoilers);
        return failed == null ? Ok(Describe(userId, item)) : StatusCode(502, new { message = failed });
    }

    [HttpDelete("Ratings/{itemId}/Review")]
    public async Task<ActionResult<object>> DeleteReview([FromRoute] Guid itemId)
    {
        var (userId, item) = Find(itemId);
        if (item == null) return NotFound();
        var (a, work, problem) = ForReview(userId, item);
        if (problem != null) return BadRequest(new { message = problem });
        var failed = await _ratings.DeleteReviewAsync(a!, work!);
        return failed == null ? Ok(Describe(userId, item)) : StatusCode(502, new { message = failed });
    }

    /// <summary>The item, only if this user may see it.</summary>
    private (Guid UserId, BaseItem? Item) Find(Guid itemId)
    {
        var userId = WebHelpers.UserId(User);
        var user = userId == Guid.Empty ? null : _users.GetUserById(userId);
        return (userId, user == null ? null : _library.GetItemById<BaseItem>(itemId, user));
    }

    private (AtmosphereAccount? Account, RatedWork? Work, string? Problem) ForReview(Guid userId, BaseItem item)
    {
        if (!RatingService.CanRate(item)) return (null, null, NotRateable);
        var a = _store.Get(userId);
        if (a == null || !a.SyncRatings) return (null, null, "Switch on Ratings and reviews first.");
        if (a.NeedsReconnect || !a.CanWriteReviews) return (null, null, "Connect your account again first.");
        var work = RatingService.WorkOf(item);
        return work == null ? (null, null, "Jellyfin has no TMDb ID for this title, so PopFeed cannot tell which one it is.") : (a, work, null);
    }

    private object Describe(Guid userId, BaseItem item)
    {
        var user = _users.GetUserById(userId)!;
        var data = _userData.GetUserDataDto(item, user);
        var rating = RatingService.Whole(data?.Rating);
        var a = _store.Get(userId);
        var work = RatingService.WorkOf(item);
        return new
        {
            supported = RatingService.CanRate(item) && Plugin.Instance?.Configuration.ShowRatingStars == true,
            title = item.Name,
            rating,
            played = data?.Played ?? false,
            connected = a != null,
            needsReconnect = a != null && (a.NeedsReconnect || !a.CanWriteReviews),
            sharing = a?.SyncRatings ?? false,
            known = work != null,
            handle = a?.Handle,
            status = a == null || work == null ? RatingStatus.None : _ratings.StatusOf(a, work, rating),
        };
    }
}
