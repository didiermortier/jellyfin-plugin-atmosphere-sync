using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Audiobooks to BookHive. After 5 minutes into a book it is "Reading" with its progress; at 95% it is
/// "Finished". Progress is sent each time playback stops. Singleton.
/// </summary>
public class BookService
{
    public static readonly TimeSpan StartedAfter = TimeSpan.FromMinutes(5);
    public const double FinishedAt = 0.95;

    // Look a book up again after this long when BookHive had no match.
    private static readonly TimeSpan RetryLookupAfter = TimeSpan.FromDays(7);

    private readonly AccountStore _store;
    private readonly BookStateStore _books;
    private readonly BookHiveCatalog _catalog;
    private readonly BookHiveRepository _repo;
    private readonly ILogger<BookService> _logger;

    // One sync at a time, so two stop events for the same book cannot both create a record.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BookService(AccountStore store, BookStateStore books, BookHiveCatalog catalog, BookHiveRepository repo, ILogger<BookService> logger)
    {
        _store = store;
        _books = books;
        _catalog = catalog;
        _repo = repo;
        _logger = logger;
    }

    public static bool IsAudiobook(BaseItem? item) => item is AudioBook;

    /// <summary>Where the listener is: percent heard, and whether that counts as started or finished.</summary>
    public static (int Percent, bool Started, bool Finished) Progress(long? lengthTicks, long? positionTicks, bool playedToCompletion)
    {
        var length = Math.Max(lengthTicks ?? 0, 0);
        var position = Math.Max(positionTicks ?? 0, 0);

        // Jellyfin reports a finished book with the position back at 0, or none.
        if (playedToCompletion && (position == 0 || length == 0)) return (100, true, true);
        if (length == 0) return (0, false, false);

        var fraction = Math.Min((double)position / length, 1.0);
        var finished = playedToCompletion || fraction >= FinishedAt;
        var started = finished || TimeSpan.FromTicks(position) >= StartedAfter;
        return ((int)Math.Floor(fraction * 100), started, finished);
    }

    public async Task OnBookStoppedAsync(Guid userId, AudioBook book, long? positionTicks, bool playedToCompletion)
    {
        var a = _store.Get(userId);
        if (a == null || !a.SyncBooks) return;

        var (percent, started, finished) = Progress(book.RunTimeTicks, positionTicks, playedToCompletion);
        if (!started)
        {
            _logger.LogDebug("{Name}: {Percent}% in, not started yet", book.Name, percent);
            return;
        }

        await _gate.WaitAsync();
        try
        {
            var s = _books.Get(userId, book.Id) ?? new BookState { JellyfinUserId = userId, ItemId = book.Id };

            // Finished stays finished; listening to a part again is not news.
            if (s.Finished) return;
            if (s.Synced && s.Percent == percent && !finished) return;

            s.Label = Label(book);
            s.Percent = finished ? 100 : percent;
            s.Finished = finished;
            s.Synced = false;
            s.Attempts = 0;
            s.NextAttemptAt = DateTime.UtcNow;
            s.UpdatedAt = DateTime.UtcNow;
            _books.Put(s);

            if (a.NeedsReconnect) return; // sent once the user connects again
            await SendAsync(a, s, book, CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Called by the background loop.</summary>
    public async Task RetryUnsentAsync(Func<Guid, AudioBook?> findBook, CancellationToken ct)
    {
        foreach (var s in _books.GetDue())
        {
            ct.ThrowIfCancellationRequested();
            var a = _store.Get(s.JellyfinUserId);
            var book = findBook(s.ItemId);
            if (a == null || !a.SyncBooks || book == null)
            {
                // Disconnected, switched off or removed from the library: nothing left to send.
                s.Synced = true;
                _books.Put(s);
                continue;
            }

            if (a.NeedsReconnect) continue;

            await _gate.WaitAsync(ct);
            try
            {
                // A newer stop may have sent it meanwhile.
                var latest = _books.Get(s.JellyfinUserId, s.ItemId);
                if (latest == null || latest.Synced) continue;
                await SendAsync(a, latest, book, ct);
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private async Task SendAsync(AtmosphereAccount a, BookState s, AudioBook book, CancellationToken ct)
    {
        try
        {
            var hive = await LookupAsync(book, ct);
            if (hive == null)
            {
                s.Synced = true; // nothing we can send
                if (!s.NotInCatalog)
                {
                    s.NotInCatalog = true;
                    _store.AddActivity(a.JellyfinUserId, $"BookHive does not know {s.Label}, so it was not sent", false);
                }

                _books.Put(s);
                return;
            }

            s.NotInCatalog = false;

            if (string.IsNullOrEmpty(s.RecordKey))
            {
                var (ok, existingKey) = await _repo.FindRecordKeyAsync(a, hive.HiveId, ct);
                if (!ok)
                {
                    Failed(s);
                    return;
                }

                // Keep the key before writing, so a retry writes to the same record.
                s.RecordKey = existingKey ?? TealRepository.NewTid(DateTime.UtcNow);
                _books.Put(s);
            }

            var (result, newStatus) = await _repo.SyncAsync(a, s.RecordKey, hive, s.Percent, s.Finished, ct);
            if (result == BookWrite.Failed)
            {
                Failed(s);
                return;
            }

            s.Synced = true;
            s.Attempts = 0;
            _books.Put(s);
            if (result == BookWrite.NoChange) return;

            _logger.LogInformation("{Title} for {Handle} on BookHive: {Percent}%", hive.Title, a.Handle, s.Percent);
            if (newStatus == BookHiveRepository.Finished)
                _store.AddActivity(a.JellyfinUserId, $"Finished {hive.Title} on BookHive", true);
            else if (newStatus == BookHiveRepository.Reading)
                _store.AddActivity(a.JellyfinUserId, $"Reading {hive.Title} on BookHive", true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("BookHive could not be reached for {Label}: {Message}", s.Label, ex.Message);
            Failed(s);
        }
    }

    private void Failed(BookState s)
    {
        BookStateStore.Backoff(s);
        _books.Put(s);
        _logger.LogWarning("Could not send {Label} to BookHive yet. Next try at {Next:u}", s.Label, s.NextAttemptAt);
    }

    /// <summary>The catalog book, from books.json when it was looked up before.</summary>
    private async Task<HiveBook?> LookupAsync(AudioBook book, CancellationToken ct)
    {
        var cached = _books.GetLookup(book.Id);
        if (cached != null && (cached.Book != null || DateTime.UtcNow - cached.CheckedAt < RetryLookupAfter))
            return cached.Book;

        var q = Query(book);
        var found = await _catalog.FindAsync(q, ct);
        _books.SetLookup(book.Id, found);
        if (found == null)
            _logger.LogWarning("BookHive has no match for {Label} (titles {Titles}, authors {Authors})",
                Label(book), string.Join(" / ", q.Titles), string.Join(", ", q.Authors));
        else
            _logger.LogInformation("{Label} is {HiveId} ({Title} by {Authors}) on BookHive", Label(book), found.HiveId, found.Title, found.Authors.Replace('\t', ','));
        return found;
    }

    /// <summary>Audiobook tags: the title is in the album or the name, the author in the artists.</summary>
    public static BookQuery Query(AudioBook book)
    {
        var titles = new List<string>();
        if (!string.IsNullOrWhiteSpace(book.Album)) titles.Add(book.Album);
        if (!string.IsNullOrWhiteSpace(book.Name)) titles.Add(book.Name);

        var authors = (book.AlbumArtists?.Count > 0 ? book.AlbumArtists : book.Artists) ?? Array.Empty<string>();
        var isbn = new[] { "ISBN", "Isbn", "isbn" }.Select(k => BookHiveCatalog.CleanIsbn(book.GetProviderId(k))).FirstOrDefault(i => i != null);

        return new BookQuery
        {
            Titles = titles.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Authors = authors.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList(),
            Isbn = isbn,
        };
    }

    private static string Label(AudioBook book) => string.IsNullOrWhiteSpace(book.Album) ? book.Name : book.Album;
}
