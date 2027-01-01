using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>A record as stored: its URI, its version (cid) and its whole value, so an update keeps every field.</summary>
public sealed class StoredRecord
{
    public string Uri { get; init; } = string.Empty;
    public string Cid { get; init; } = string.Empty;
    public JsonObject Value { get; init; } = new();

    public string Rkey => Uri[(Uri.LastIndexOf('/') + 1)..];

    public string Text(string field) => Value[field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;

    public int Rating => int.TryParse(Value["rating"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0;

    public static StoredRecord From(JsonElement record) => new()
    {
        Uri = record.TryGetProperty("uri", out var u) ? u.GetString() ?? string.Empty : string.Empty,
        Cid = record.TryGetProperty("cid", out var c) ? c.GetString() ?? string.Empty : string.Empty,
        Value = JsonNode.Parse(record.GetProperty("value").GetRawText())!.AsObject()
    };
}

/// <summary>Ratings and reviews: social.popfeed.feed.review, and the rating on a social.popfeed.feed.log.</summary>
public partial class PopFeedRepository
{
    public const string ReviewCollection = "social.popfeed.feed.review";

    public string ReviewUri(AtmosphereAccount a, string rkey) => $"at://{a.Did}/{ReviewCollection}/{rkey}";

    /// <summary>The newest log or review of one movie or show. Completed is false when the PDS could not be read.</summary>
    public async Task<(bool Completed, StoredRecord? Newest)> NewestOfWorkAsync(AtmosphereAccount a, string collection, string workType, string tmdbId)
    {
        StoredRecord? newest = null;
        var read = await ScanAsync(a, collection, record =>
        {
            if (!record.TryGetProperty("value", out var v) || !SameTmdbId(v, tmdbId)) return;
            if (!v.TryGetProperty("creativeWorkType", out var t) || ReadString(t) != workType) return;
            var r = StoredRecord.From(record);
            if (newest == null || string.CompareOrdinal(r.Text("createdAt"), newest.Text("createdAt")) > 0) newest = r;
        });
        return read ? (true, newest) : (false, null);
    }

    /// <summary>One record by key. Completed is false when the PDS could not be read.</summary>
    public async Task<(bool Completed, StoredRecord? Record)> GetRecordAsync(AtmosphereAccount a, string collection, string rkey)
    {
        var resp = await _pds.GetAsync(a.JellyfinUserId,
            $"com.atproto.repo.getRecord?repo={Uri.EscapeDataString(a.Did)}&collection={collection}&rkey={Uri.EscapeDataString(rkey)}");
        if (resp.Ok) return (true, StoredRecord.From(resp.Json()));
        return (resp.Body.Contains("RecordNotFound", StringComparison.Ordinal), null);
    }

    /// <summary>
    /// Changes a record only if it is still the version that was read (swapRecord). Changed in between (by the
    /// PopFeed app, say): it is read again and the change made to that. True also when the record is gone.
    /// <paramref name="change"/> returns false when there is nothing to change.
    /// </summary>
    public async Task<bool> ChangeRecordAsync(AtmosphereAccount a, string collection, StoredRecord record, Func<JsonObject, bool> change)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var value = (JsonObject)record.Value.DeepClone();
            if (!change(value)) return true;

            var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.putRecord",
                new { repo = a.Did, collection, rkey = record.Rkey, record = value, swapRecord = record.Cid });
            if (resp.Ok) return true;
            if (!resp.Body.Contains("InvalidSwap", StringComparison.Ordinal))
            {
                _logger.LogError("Updating {Uri} for {Handle} failed: {Status} {Body}", record.Uri, a.Handle, resp.Status, resp.Body);
                return false;
            }

            var (read, fresh) = await GetRecordAsync(a, collection, record.Rkey);
            if (!read) return false;
            if (fresh == null) return true;
            record = fresh;
        }

        return false;
    }

    /// <summary>
    /// Creates a review shaped like the PopFeed app's own. The key is chosen up front: when the create fails, the
    /// same key is read back (a lost answer = written).
    /// </summary>
    public async Task<bool> CreateReviewAsync(AtmosphereAccount a, string rkey, RatedWork w, int rating, string text, bool spoilers, string? logUri,
        Dictionary<string, object>? posterBlob)
    {
        var identifiers = new Dictionary<string, object> { ["tmdbId"] = w.TmdbId };
        if (!string.IsNullOrEmpty(w.ImdbId)) identifiers["imdbId"] = w.ImdbId;

        var review = new Dictionary<string, object>
        {
            ["$type"] = ReviewCollection,
            ["creativeWorkType"] = w.WorkType,
            ["identifiers"] = identifiers,
            ["title"] = w.Title,
            ["rating"] = rating,
            ["text"] = text,
            ["facets"] = Array.Empty<object>(),
            ["tags"] = Array.Empty<string>(),
            ["containsSpoilers"] = spoilers,
            ["isRevisit"] = false,
            ["createdAt"] = Timestamp(DateTime.UtcNow)
        };
        if (!string.IsNullOrEmpty(logUri)) review["logUri"] = logUri;
        if (!string.IsNullOrEmpty(w.ReleaseDate)) review["releaseDate"] = ListDate(w.ReleaseDate);
        if (w.Genres.Count > 0) review["genres"] = w.Genres;
        if (!string.IsNullOrEmpty(w.MainCredit))
        {
            review["mainCredit"] = w.MainCredit;
            if (!string.IsNullOrEmpty(w.MainCreditRole)) review["mainCreditRole"] = w.MainCreditRole;
        }

        if (!string.IsNullOrEmpty(w.PosterUrl)) review["posterUrl"] = w.PosterUrl;
        if (!string.IsNullOrEmpty(w.BackdropUrl)) review["backdropUrl"] = w.BackdropUrl;
        if (posterBlob != null) review["poster"] = posterBlob;

        var resp = await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
            new { repo = a.Did, collection = ReviewCollection, rkey, record = review });
        if (resp.Ok) return true;
        if (resp.Status != 0 && await RecordExistsAsync(a, ReviewCollection, rkey) == true) return true;
        _logger.LogError("Writing the PopFeed review of {Title} for {Handle} failed: {Status} {Body}", w.Title, a.Handle, resp.Status, resp.Body);
        return false;
    }

    public async Task<bool> DeleteReviewAsync(AtmosphereAccount a, string rkey) =>
        (await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.deleteRecord", new { repo = a.Did, collection = ReviewCollection, rkey })).Ok;
}
