using System;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

public enum BookWrite
{
    /// <summary>The record now says what we wanted.</summary>
    Written,

    /// <summary>Nothing to change (already there, or the book is marked finished and is left alone).</summary>
    NoChange,

    /// <summary>Not written; try again later.</summary>
    Failed,
}

/// <summary>
/// Reads and writes buzz.bookhive.book records on the user's PDS. One record per book, updated in place,
/// like BookHive itself: read the record, merge, write with swapRecord so a change made in BookHive
/// meanwhile is never overwritten (on a conflict: read again and merge again).
/// </summary>
public class BookHiveRepository
{
    public const string Collection = "buzz.bookhive.book";
    public const string Reading = "buzz.bookhive.defs#reading";
    public const string Finished = "buzz.bookhive.defs#finished";

    private const int MaxListPages = 50;

    private readonly PdsClient _pds;
    private readonly ILogger<BookHiveRepository> _logger;

    public BookHiveRepository(PdsClient pds, ILogger<BookHiveRepository> logger)
    {
        _pds = pds;
        _logger = logger;
    }

    /// <summary>
    /// The record key of the user's existing record for this book (added in BookHive before, for example).
    /// Ok is false when the PDS could not be read.
    /// </summary>
    public async Task<(bool Ok, string? RecordKey)> FindRecordKeyAsync(AtmosphereAccount a, string hiveId, CancellationToken ct = default)
    {
        string? cursor = null;
        for (var page = 0; page < MaxListPages; page++)
        {
            var q = $"com.atproto.repo.listRecords?repo={Uri.EscapeDataString(a.Did)}&collection={Collection}&limit=100";
            if (cursor != null) q += "&cursor=" + Uri.EscapeDataString(cursor);
            var resp = await _pds.GetAsync(a.JellyfinUserId, q, ct);
            if (!resp.Ok) return (false, null);

            var root = JsonNode.Parse(resp.Body);
            foreach (var r in root?["records"]?.AsArray() ?? new JsonArray())
            {
                if (r?["value"]?["hiveId"]?.GetValue<string>() == hiveId)
                    return (true, r["uri"]?.GetValue<string>()?.Split('/').Last());
            }

            cursor = root?["cursor"]?.GetValue<string>();
            if (string.IsNullOrEmpty(cursor)) break;
        }

        return (true, null);
    }

    /// <summary>Brings the record at <paramref name="rkey"/> to the given progress. Makes it when it is not there.</summary>
    public async Task<(BookWrite Result, string? NewStatus)> SyncAsync(
        AtmosphereAccount a, string rkey, HiveBook book, int percent, bool finished, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var get = await _pds.GetAsync(a.JellyfinUserId,
                $"com.atproto.repo.getRecord?repo={Uri.EscapeDataString(a.Did)}&collection={Collection}&rkey={rkey}", ct);
            var missing = !get.Ok && get.Body.Contains("RecordNotFound", StringComparison.Ordinal);
            if (!get.Ok && !missing) return (BookWrite.Failed, null);

            JsonObject? existing = null;
            string? cid = null;
            if (get.Ok)
            {
                var root = JsonNode.Parse(get.Body);
                existing = root?["value"] as JsonObject;
                cid = root?["cid"]?.GetValue<string>();
            }

            var (record, newStatus) = Merge(existing, book, percent, finished, DateTime.UtcNow);
            if (record == null) return (BookWrite.NoChange, null);

            var write = existing == null
                ? await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.createRecord",
                    new { repo = a.Did, collection = Collection, rkey, record }, ct)
                : await _pds.PostJsonAsync(a.JellyfinUserId, "com.atproto.repo.putRecord",
                    new { repo = a.Did, collection = Collection, rkey, record, swapRecord = cid }, ct);
            if (write.Ok) return (BookWrite.Written, newStatus);

            // No answer or a server error: try again later (the retry reads the record first, so a write
            // that landed anyway is not repeated). A refusal: the record changed meanwhile or already
            // exists, so read it again and merge on top.
            if (write.Status == 0 || write.Status >= 500) break;
            _logger.LogInformation("Writing {Title} to BookHive needs another look: {Status} {Body}", book.Title, write.Status, write.Body);
        }

        return (BookWrite.Failed, null);
    }

    /// <summary>
    /// The record to write, or null when nothing needs to change. Keeps every field it does not own
    /// (stars, review, cover, owned, lists, earlier reads). Follows BookHive's own rules: entering
    /// Reading sets startedAt, entering Finished sets finishedAt and 100%. A finished book is left alone,
    /// so listening to a part again never undoes it.
    /// </summary>
    public static (JsonObject? Record, string? NewStatus) Merge(JsonObject? existing, HiveBook book, int percent, bool finished, DateTime now)
    {
        percent = Math.Clamp(percent, 0, 100);
        var ts = Timestamp(now);
        var status = finished ? Finished : Reading;

        if (existing == null)
        {
            var identifiers = new JsonObject { ["hiveId"] = book.HiveId };
            if (!string.IsNullOrEmpty(book.Isbn13)) identifiers["isbn13"] = book.Isbn13;
            if (!string.IsNullOrEmpty(book.Isbn10)) identifiers["isbn10"] = book.Isbn10;
            if (!string.IsNullOrEmpty(book.GoodreadsId)) identifiers["goodreadsId"] = book.GoodreadsId;

            var created = new JsonObject
            {
                ["$type"] = Collection,
                ["title"] = book.Title,
                ["authors"] = string.IsNullOrWhiteSpace(book.Authors) ? "Unknown author" : book.Authors,
                ["hiveId"] = book.HiveId,
                ["createdAt"] = ts,
                ["status"] = status,
                ["startedAt"] = ts,
                ["bookProgress"] = new JsonObject { ["percent"] = finished ? 100 : percent, ["updatedAt"] = ts },
                ["identifiers"] = identifiers,
            };
            if (finished) created["finishedAt"] = ts;
            return (created, status);
        }

        var current = existing["status"]?.GetValue<string>();
        if (current == Finished) return (null, null);

        var r = (JsonObject)existing.DeepClone();
        r["$type"] = Collection;
        string? changed = null;

        if (finished)
        {
            r["status"] = Finished;
            r["finishedAt"] = ts;
            if (r["startedAt"] == null) r["startedAt"] = ts;
            percent = 100;
            changed = Finished;
        }
        else if (current != Reading)
        {
            // From no status, want to read or abandoned: listening means reading.
            r["status"] = Reading;
            r["startedAt"] = ts;
            r.Remove("finishedAt");
            changed = Reading;
        }
        else if (r["bookProgress"]?["percent"]?.GetValue<int>() == percent)
        {
            return (null, null);
        }

        // Pages and chapters are for paper and e-books; keep the totals, drop the positions.
        var progress = r["bookProgress"] as JsonObject ?? new JsonObject();
        progress.Remove("currentPage");
        progress.Remove("currentChapter");
        progress["percent"] = percent;
        progress["updatedAt"] = ts;
        r["bookProgress"] = progress;

        return (r, changed);
    }

    private static string Timestamp(DateTime t) =>
        t.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
