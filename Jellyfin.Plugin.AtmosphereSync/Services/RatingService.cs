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
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>Where a rating is on its way to PopFeed, for the line next to the stars.</summary>
public static class RatingStatus
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Waiting = "waiting";
    public const string Shared = "shared";
}

public sealed record ReviewView(string Text, bool Spoilers, int Rating);

/// <summary>
/// Stars given in Jellyfin (its own 0-10 user rating, from any client) to PopFeed, and written reviews.
/// Same rule as the PopFeed app: the stars go on the newest diary entry of the title; without one they become a
/// review without text. A review that belongs to that entry, or to none, gets the same stars.
/// </summary>
public class RatingService : IHostedService, IDisposable
{
    /// <summary>People change their mind while choosing: send only what they settle on.</summary>
    public static readonly TimeSpan DefaultSettle = TimeSpan.FromSeconds(5);

    /// <summary>
    /// More ratings than this in a minute from outside the page is an import or a script, not a person. Those stay
    /// in Jellyfin: nobody wants hundreds of public reviews from one click.
    /// </summary>
    public const int MaxPerMinute = 10;

    private static readonly TimeSpan ReviewCacheTime = TimeSpan.FromMinutes(10);

    private enum Outcome { Sent, Failed, NeedsPermission }

    private readonly IUserDataManager _userData;
    private readonly IUserManager _users;
    private readonly ILibraryManager _library;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AccountStore _store;
    private readonly RatingStore _sent;
    private readonly RatingRetryQueue _queue;
    private readonly ILogger<RatingService> _logger;
    private readonly ConcurrentDictionary<(Guid User, string Work), PendingRating> _settling = new();
    private readonly ConcurrentDictionary<(Guid User, string Work), (DateTime At, string Did, ReviewView? Review)> _reviews = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _gates = new();
    private readonly ConcurrentDictionary<Guid, List<DateTime>> _fromOutside = new();
    private readonly CancellationTokenSource _stopping = new();

    public RatingService(IUserDataManager userData, IUserManager users, ILibraryManager library, IServiceScopeFactory scopeFactory, AccountStore store, RatingStore sent,
        RatingRetryQueue queue, ILogger<RatingService> logger)
    {
        _userData = userData;
        _users = users;
        _library = library;
        _scopeFactory = scopeFactory;
        _store = store;
        _sent = sent;
        _queue = queue;
        _logger = logger;
    }

    /// <summary>Tests shorten this.</summary>
    public TimeSpan Settle { get; set; } = DefaultSettle;

    private static string TmdbKey => Plugin.Instance?.Configuration.TmdbApiKey ?? string.Empty;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved += OnUserDataSaved;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _userData.UserDataSaved -= OnUserDataSaved;
        _stopping.Cancel();
        // Chosen in the last seconds before a shutdown: keep them for the next start.
        foreach (var key in _settling.Keys)
            if (_settling.TryRemove(key, out var p)) Requeue(p);
        return Task.CompletedTask;
    }

    // ======================== WHAT CAN BE RATED ========================

    public static bool CanRate(BaseItem? item) => item is Movie or Series;

    /// <summary>Null when the item is not a movie or show, or Jellyfin has no TMDb id for it.</summary>
    public static RatedWork? WorkOf(BaseItem? item)
    {
        if (!CanRate(item) || !item!.ProviderIds.TryGetValue("Tmdb", out var tmdb) || string.IsNullOrEmpty(tmdb)) return null;
        return new RatedWork
        {
            WorkType = item is Movie ? "movie" : "tv_show",
            TmdbId = tmdb,
            ImdbId = item.ProviderIds.TryGetValue("Imdb", out var imdb) ? imdb : null,
            Title = item.Name,
            ReleaseDate = item.PremiereDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Genres = item.Genres?.Where(g => !string.IsNullOrWhiteSpace(g)).ToList() ?? new List<string>()
        };
    }

    /// <summary>Jellyfin's 0-10 rating as PopFeed's whole 1-10 number (half stars). Null for none.</summary>
    public static int? Whole(double? rating)
    {
        if (rating == null || double.IsNaN(rating.Value)) return null;
        var r = (int)Math.Round(rating.Value, MidpointRounding.AwayFromZero);
        return r < 1 ? null : Math.Min(r, 10);
    }

    private static string Stars(int rating) =>
        (rating / 2.0).ToString("0.#", CultureInfo.InvariantCulture) + (rating == 2 ? " star" : " stars");

    // ======================== FROM JELLYFIN ========================

    /// <summary>
    /// Notes the ratings that are there when the user switches sharing on, so that a later save of something else
    /// (played, position) does not send an old one.
    /// </summary>
    public void NoteExisting(AtmosphereAccount a)
    {
        var user = _users.GetUserById(a.JellyfinUserId);
        if (user == null) return;
        var items = _library.GetItemList(new InternalItemsQuery(user) { IncludeItemTypes = new[] { BaseItemKind.Movie, BaseItemKind.Series }, Recursive = true });
        _sent.See(a, items.Select(i => (i.Id, Whole(_userData.GetUserData(user, i)?.Rating))).ToList());
    }

    /// <summary>Stars given (or taken away: null) on the page: always a choice, also when Jellyfin had that number already.</summary>
    public void RateOnPage(Guid userId, BaseItem item, int? rating)
    {
        var a = _store.Get(userId);
        if (a != null && a.SyncRatings)
        {
            _sent.See(a, new[] { (item.Id, rating) }); // so the save event below is not taken for a second one
            if (WorkOf(item) is { } work) Choose(a, work, rating, onPage: true);
        }

        SetInJellyfin(userId, item, rating);
    }

    private void SetInJellyfin(Guid userId, BaseItem item, int? rating)
    {
        var user = _users.GetUserById(userId);
        var data = user == null ? null : _userData.GetUserData(user, item);
        if (data == null) return;
        data.Rating = rating;
        _userData.SaveUserData(user!, item, data, UserDataSaveReason.UpdateUserData, CancellationToken.None);
    }

    private void OnUserDataSaved(object? sender, UserDataSaveEventArgs e)
    {
        try
        {
            OnSaved(e.UserId, e.Item, e.UserData?.Rating, e.SaveReason);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while reading a rating");
        }
    }

    /// <summary>
    /// Jellyfin reports every change to an item's user data here, with the rating it has at that moment. Only a new
    /// number in a UpdateUserData save is somebody's choice. UpdateUserRating is the heart and the like button: a
    /// like writes 10, a dislike 1, and taking a like back wipes the stars. Watchlist add-ons use that, imports too.
    /// </summary>
    public void OnSaved(Guid userId, BaseItem? item, double? jellyfinRating, UserDataSaveReason reason)
    {
        if (!CanRate(item)) return;
        var a = _store.Get(userId);
        if (a == null || !a.SyncRatings) return;

        var rating = Whole(jellyfinRating);
        if (!_sent.See(a, new[] { (item!.Id, rating) }) || reason != UserDataSaveReason.UpdateUserData) return;

        var work = WorkOf(item);
        if (work != null) Choose(a, work, rating, onPage: false);
        else if (rating != null) _store.AddActivity(userId, $"Rating of {item.Name} not shared: no TMDb ID in Jellyfin", false);
    }

    private void Choose(AtmosphereAccount a, RatedWork work, int? rating, bool onPage)
    {
        var key = (a.JellyfinUserId, work.Key);
        // Stars that never left Jellyfin are taken away: nothing to take back, and PopFeed may have others.
        if (rating == null && _sent.Get(a, work.Key) == null && !_settling.ContainsKey(key) && !_queue.Has(a.JellyfinUserId, work.Key)) return;

        var now = DateTime.UtcNow;
        if (!onPage)
        {
            var times = _fromOutside.GetOrAdd(a.JellyfinUserId, _ => new List<DateTime>());
            lock (times) times.Add(now);
        }

        var p = new PendingRating { JellyfinUserId = a.JellyfinUserId, Did = a.Did, Work = work, Rating = rating, RatedAt = now, ReviewRkey = TealRepository.NewTid(now) };
        _settling[key] = p;
        _ = SendWhenSettledAsync(key, p, onPage);
    }

    /// <summary>Whether ratings are pouring in from outside the page. Says so once per flood.</summary>
    private bool IsFlood(Guid userId)
    {
        if (!_fromOutside.TryGetValue(userId, out var times)) return false;
        lock (times)
        {
            times.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(1));
            if (times.Count <= MaxPerMinute) return false;
        }

        const string Said = "Many ratings came in at once. They stay in Jellyfin";
        if (_store.Get(userId)?.RecentActivity.Any(x => x.Text == Said && DateTime.UtcNow - x.At < TimeSpan.FromMinutes(10)) != true)
            _store.AddActivity(userId, Said, true);
        return true;
    }

    private async Task SendWhenSettledAsync((Guid User, string Work) key, PendingRating p, bool onPage)
    {
        try
        {
            await Task.Delay(Settle, _stopping.Token);
            if (!_settling.TryGetValue(key, out var latest) || latest.Id != p.Id) return; // chose again meanwhile

            var gate = Gate(key.User);
            await gate.WaitAsync(_stopping.Token);
            try
            {
                if (!_settling.TryGetValue(key, out latest) || latest.Id != p.Id) return;
                if (!onPage && IsFlood(key.User)) return;
                _queue.RemoveKey(key.User, key.Work); // an older rating of this title that still waited
                var a = _store.Get(key.User);
                if (a != null && a.Did == p.Did && a.SyncRatings && (a.NeedsReconnect || await SendAsync(a, p) != Outcome.Sent)) Requeue(p);
            }
            finally
            {
                _settling.TryRemove(new KeyValuePair<(Guid, string), PendingRating>(key, p));
                gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down: StopAsync keeps it
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error while sending {Label}", p.Label);
            Requeue(p);
        }
    }

    private void Requeue(PendingRating p)
    {
        _queue.RemoveKey(p.JellyfinUserId, p.Work.Key);
        _queue.Enqueue(p);
    }

    public async Task RetryQueuedAsync()
    {
        if (_queue.Count == 0) return;

        var stuck = new HashSet<Guid>();
        foreach (var p in _queue.GetDue())
        {
            if (stuck.Contains(p.JellyfinUserId)) continue;
            var a = _store.Get(p.JellyfinUserId);
            if (a == null || a.Did != p.Did || !a.SyncRatings)
            {
                _queue.Remove(p.Id);
                continue;
            }

            if (a.NeedsReconnect)
            {
                stuck.Add(a.JellyfinUserId);
                continue;
            }

            var gate = Gate(a.JellyfinUserId);
            await gate.WaitAsync(_stopping.Token);
            try
            {
                // Rated again while this one waited: the newer rating replaced it.
                if (_queue.GetDue().All(x => x.Id != p.Id)) continue;
                var outcome = await SendAsync(a, p);
                if (outcome == Outcome.Sent)
                {
                    _queue.Remove(p.Id);
                    continue;
                }

                _queue.MarkFailed(p.Id);
                if (outcome == Outcome.Failed) stuck.Add(a.JellyfinUserId);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    /// <summary>The user connected again: try what waited at the next round instead of hours later.</summary>
    public void RetrySoon(Guid userId) => _queue.MakeDue(userId);

    // ======================== TO POPFEED ========================

    private async Task<Outcome> SendAsync(AtmosphereAccount a, PendingRating p)
    {
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<PopFeedRepository>();
        var w = p.Work;

        var (logsRead, log) = await repo.NewestOfWorkAsync(a, PopFeedRepository.LogCollection, w.WorkType, w.TmdbId);
        var (reviewsRead, review) = await repo.NewestOfWorkAsync(a, PopFeedRepository.ReviewCollection, w.WorkType, w.TmdbId);
        if (!logsRead || !reviewsRead) return Outcome.Failed;

        var own = _sent.Get(a, w.Key)?.OwnReviewRkey;
        // A review of an earlier viewing keeps the stars it was written with.
        if (review != null && log != null && !Belongs(review, log)) review = null;

        if (log != null && !await repo.ChangeRecordAsync(a, PopFeedRepository.LogCollection, log, v => SetRating(v, p.Rating))) return Outcome.Failed;

        if (p.Rating is { } rating)
        {
            if (review != null && a.CanWriteReviews)
            {
                if (!await repo.ChangeRecordAsync(a, PopFeedRepository.ReviewCollection, review, v => SetRating(v, rating))) return Outcome.Failed;
            }
            else if (log == null)
            {
                if (!a.CanWriteReviews) return Outcome.NeedsPermission;
                var poster = await AddDetailsAsync(scope.ServiceProvider, repo, a, w);
                if (!await repo.CreateReviewAsync(a, p.ReviewRkey, w, rating, string.Empty, false, null, poster)) return Outcome.Failed;
                own = p.ReviewRkey;
            }

            _sent.Set(a, w.Key, new RatingStore.Sent { Rating = rating, OwnReviewRkey = own });
            _store.AddActivity(a.JellyfinUserId, $"Rated {w.Title} {Stars(rating)}", true);
        }
        else
        {
            if (review != null && a.CanWriteReviews)
            {
                // Only the review this plugin made for the stars goes; words are never deleted here.
                var ok = review.Rkey == own && string.IsNullOrWhiteSpace(review.Text("text"))
                    ? await repo.DeleteReviewAsync(a, review.Rkey)
                    : await repo.ChangeRecordAsync(a, PopFeedRepository.ReviewCollection, review, v => SetRating(v, 0));
                if (!ok) return Outcome.Failed;
            }

            _sent.Set(a, w.Key, null);
            _store.AddActivity(a.JellyfinUserId, $"Took the stars off {w.Title}", true);
        }

        _reviews.TryRemove((a.JellyfinUserId, w.Key), out _);
        return Outcome.Sent;
    }

    private static bool Belongs(StoredRecord review, StoredRecord log)
    {
        var logUri = review.Text("logUri");
        return logUri.Length == 0 || logUri == log.Uri || log.Text("reviewUri") == review.Uri;
    }

    /// <summary>A log without stars has no rating field; on a review the field is required and 0 means none.</summary>
    private static bool SetRating(System.Text.Json.Nodes.JsonObject v, int? rating)
    {
        if (rating == null) return v.Remove("rating");
        if (v["rating"]?.ToString() == rating.Value.ToString(CultureInfo.InvariantCulture)) return false;
        v["rating"] = rating.Value;
        return true;
    }

    /// <summary>Poster, credit and IMDb id from TMDb for a new review, like the diary entries have.</summary>
    private static async Task<Dictionary<string, object>?> AddDetailsAsync(IServiceProvider services, PopFeedRepository repo, AtmosphereAccount a, RatedWork w)
    {
        if (string.IsNullOrEmpty(TmdbKey)) return null;
        var tmdb = services.GetRequiredService<TmdbService>();
        if (w.WorkType == "movie")
        {
            if (await tmdb.FetchTmdbMovieAsync(w.TmdbId, TmdbKey) is not { } m) return null;
            (w.PosterUrl, w.BackdropUrl, w.MainCredit) = (m.PosterUrl, m.BackdropUrl, m.Director);
            w.ImdbId ??= m.ImdbId;
            w.MainCreditRole = string.IsNullOrEmpty(m.Director) ? null : "director";
        }
        else
        {
            if (await tmdb.FetchTmdbTvShowAsync(w.TmdbId, TmdbKey) is not { } s) return null;
            (w.PosterUrl, w.BackdropUrl, w.MainCredit, w.MainCreditRole) = (s.PosterUrl, s.BackdropUrl, s.MainCredit, s.MainCreditRole);
            w.ImdbId ??= s.ImdbId;
            w.ReleaseDate ??= s.FirstAirDate;
        }

        return string.IsNullOrEmpty(w.PosterUrl) ? null : await repo.UploadBlobAsync(a, w.PosterUrl);
    }

    // ======================== FOR THE PAGE ========================

    public string StatusOf(AtmosphereAccount a, RatedWork work, int? jellyfinRating)
    {
        if (_settling.ContainsKey((a.JellyfinUserId, work.Key))) return RatingStatus.Pending;
        if (_queue.Has(a.JellyfinUserId, work.Key)) return RatingStatus.Waiting;
        return jellyfinRating != null && _sent.Get(a, work.Key)?.Rating == jellyfinRating ? RatingStatus.Shared : RatingStatus.None;
    }

    public int CountWaiting(Guid userId) => _queue.CountFor(userId);

    /// <summary>The user's written review of a title. Completed is false when the PDS could not be read.</summary>
    public async Task<(bool Completed, ReviewView? Review)> GetReviewAsync(AtmosphereAccount a, RatedWork work, bool fresh)
    {
        var key = (a.JellyfinUserId, work.Key);
        if (!fresh && _reviews.TryGetValue(key, out var c) && c.Did == a.Did && DateTime.UtcNow - c.At < ReviewCacheTime) return (true, c.Review);

        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<PopFeedRepository>();
        var (read, review) = await repo.NewestOfWorkAsync(a, PopFeedRepository.ReviewCollection, work.WorkType, work.TmdbId);
        if (!read) return (false, null);

        var view = review == null || string.IsNullOrWhiteSpace(review.Text("text")) ? null
            : new ReviewView(review.Text("text"), review.Value["containsSpoilers"]?.ToString() == "true", review.Rating);
        _reviews[key] = (DateTime.UtcNow, a.Did, view);
        return (true, view);
    }

    /// <summary>
    /// Writes or changes the user's review with the stars on it, and links it with the newest diary entry. An
    /// existing review of the title (from the PopFeed app too) is changed, never doubled. Null = done, else why not.
    /// </summary>
    public async Task<string?> SaveReviewAsync(AtmosphereAccount a, BaseItem item, RatedWork work, int? rating, string text, bool spoilers)
    {
        var gate = Gate(a.JellyfinUserId);
        await gate.WaitAsync(_stopping.Token);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<PopFeedRepository>();
            var (logsRead, log) = await repo.NewestOfWorkAsync(a, PopFeedRepository.LogCollection, work.WorkType, work.TmdbId);
            var (reviewsRead, review) = await repo.NewestOfWorkAsync(a, PopFeedRepository.ReviewCollection, work.WorkType, work.TmdbId);
            if (!logsRead || !reviewsRead) return "Your server did not answer. Your text is still here, try again in a moment.";

            string reviewUri;
            var linkedLog = log;
            if (review != null)
            {
                reviewUri = review.Uri;
                if (log != null && !Belongs(review, log)) linkedLog = null;
                var ok = await repo.ChangeRecordAsync(a, PopFeedRepository.ReviewCollection, review, v =>
                {
                    // Facets point at positions in the old text.
                    if (v["text"]?.ToString() != text) v["facets"] = new System.Text.Json.Nodes.JsonArray();
                    v["text"] = text;
                    v["containsSpoilers"] = spoilers;
                    v["rating"] = rating ?? 0;
                    if (linkedLog != null) v["logUri"] = linkedLog.Uri;
                    return true;
                });
                if (!ok) return "PopFeed did not take the review. Your text is still here, try again in a moment.";
            }
            else
            {
                var rkey = TealRepository.NewTid(DateTime.UtcNow);
                reviewUri = repo.ReviewUri(a, rkey);
                var poster = await AddDetailsAsync(scope.ServiceProvider, repo, a, work);
                if (!await repo.CreateReviewAsync(a, rkey, work, rating ?? 0, text, spoilers, log?.Uri, poster))
                    return "PopFeed did not take the review. Your text is still here, try again in a moment.";
            }

            if (linkedLog != null)
            {
                // The review is out already; without this link PopFeed shows the two apart, nothing is lost.
                var linked = await repo.ChangeRecordAsync(a, PopFeedRepository.LogCollection, linkedLog, v =>
                {
                    var changed = SetRating(v, rating);
                    if (v["reviewUri"]?.ToString() == reviewUri) return changed;
                    v["reviewUri"] = reviewUri;
                    return true;
                });
                if (!linked) _logger.LogWarning("The review of {Title} for {Handle} is not linked to its diary entry", work.Title, a.Handle);
            }

            Remember(a, work, rating);
            _sent.See(a, new[] { (item.Id, rating) }); // the review carried the stars, so the save below is not news
            _reviews[(a.JellyfinUserId, work.Key)] = (DateTime.UtcNow, a.Did, new ReviewView(text, spoilers, rating ?? 0));
            _store.AddActivity(a.JellyfinUserId, $"Reviewed {work.Title}", true);
            SetInJellyfin(a.JellyfinUserId, item, rating);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Takes the words back and keeps the stars. Null = done, else why not.</summary>
    public async Task<string?> DeleteReviewAsync(AtmosphereAccount a, RatedWork work)
    {
        const string Failed = "Could not delete the review. Try again in a moment.";
        var gate = Gate(a.JellyfinUserId);
        await gate.WaitAsync(_stopping.Token);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<PopFeedRepository>();
            var (logsRead, log) = await repo.NewestOfWorkAsync(a, PopFeedRepository.LogCollection, work.WorkType, work.TmdbId);
            var (reviewsRead, review) = await repo.NewestOfWorkAsync(a, PopFeedRepository.ReviewCollection, work.WorkType, work.TmdbId);
            if (!logsRead || !reviewsRead) return Failed;

            if (review != null)
            {
                if (log == null && review.Rating > 0)
                {
                    // No diary entry to carry the stars: the review stays, without words.
                    var ok = await repo.ChangeRecordAsync(a, PopFeedRepository.ReviewCollection, review, v =>
                    {
                        v["text"] = string.Empty;
                        v["facets"] = new System.Text.Json.Nodes.JsonArray();
                        v["containsSpoilers"] = false;
                        return true;
                    });
                    if (!ok) return Failed;
                    _sent.Set(a, work.Key, new RatingStore.Sent { Rating = review.Rating, OwnReviewRkey = review.Rkey });
                }
                else
                {
                    if (log != null && log.Text("reviewUri") == review.Uri &&
                        !await repo.ChangeRecordAsync(a, PopFeedRepository.LogCollection, log, v => v.Remove("reviewUri"))) return Failed;
                    if (!await repo.DeleteReviewAsync(a, review.Rkey)) return Failed;
                }

                _store.AddActivity(a.JellyfinUserId, $"Deleted the review of {work.Title}", true);
            }

            _reviews[(a.JellyfinUserId, work.Key)] = (DateTime.UtcNow, a.Did, null);
            return null;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The review carried these stars already: nothing older may still be sent.</summary>
    private void Remember(AtmosphereAccount a, RatedWork work, int? rating)
    {
        _settling.TryRemove((a.JellyfinUserId, work.Key), out _);
        _queue.RemoveKey(a.JellyfinUserId, work.Key);
        _sent.Set(a, work.Key, rating == null ? null : new RatingStore.Sent { Rating = rating.Value });
    }

    private SemaphoreSlim Gate(Guid userId) => _gates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));

    public void Dispose()
    {
        _stopping.Dispose();
        foreach (var g in _gates.Values) g.Dispose();
    }
}
