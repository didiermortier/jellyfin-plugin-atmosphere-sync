using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>Where one user is in one audiobook, and whether BookHive knows it yet.</summary>
public class BookState
{
    public Guid JellyfinUserId { get; set; }
    public Guid ItemId { get; set; }

    /// <summary>For the log and the activity list.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>The buzz.bookhive.book record of this book, once found or made. Fixed, so a retry never makes a second one.</summary>
    public string RecordKey { get; set; } = string.Empty;

    public int Percent { get; set; }
    public bool Finished { get; set; }

    /// <summary>BookHive's catalog has no match; the user has been told once.</summary>
    public bool NotInCatalog { get; set; }

    /// <summary>False while BookHive still has to hear about the latest Percent / Finished.</summary>
    public bool Synced { get; set; }

    public int Attempts { get; set; }
    public DateTime NextAttemptAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public BookState Copy() => (BookState)MemberwiseClone();
}

/// <summary>The catalog answer for one Jellyfin item. Book is null when BookHive has no match.</summary>
public class BookLookup
{
    public Guid ItemId { get; set; }
    public HiveBook? Book { get; set; }
    public DateTime CheckedAt { get; set; }
}

/// <summary>
/// books.json in the plugin data folder: catalog lookups per audiobook and reading state per user.
/// Doubles as the retry queue: a state with Synced = false is sent again later. Singleton, thread safe.
/// </summary>
public class BookStateStore
{
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(14);
    private static readonly int[] BackoffMinutes = { 5, 15, 60, 360 };

    private readonly object _lock = new();
    private readonly ILogger<BookStateStore> _logger;
    private readonly Func<string?> _pathProvider;
    private BookFile? _file;

    public BookStateStore(ILogger<BookStateStore> logger)
        : this(logger, () =>
        {
            var folder = Plugin.Instance?.DataFolderPath;
            return string.IsNullOrEmpty(folder) ? null : Path.Combine(folder, "books.json");
        })
    {
    }

    public BookStateStore(ILogger<BookStateStore> logger, Func<string?> pathProvider)
    {
        _logger = logger;
        _pathProvider = pathProvider;
    }

    public BookLookup? GetLookup(Guid itemId)
    {
        lock (_lock) return Load().Lookups.FirstOrDefault(l => l.ItemId == itemId);
    }

    public void SetLookup(Guid itemId, HiveBook? book)
    {
        lock (_lock)
        {
            var f = Load();
            f.Lookups.RemoveAll(l => l.ItemId == itemId);
            f.Lookups.Add(new BookLookup { ItemId = itemId, Book = book, CheckedAt = DateTime.UtcNow });
            Save(f);
        }
    }

    /// <summary>A copy; change it and Put it back.</summary>
    public BookState? Get(Guid userId, Guid itemId)
    {
        lock (_lock)
        {
            var s = Load().Books.FirstOrDefault(b => b.JellyfinUserId == userId && b.ItemId == itemId);
            return s == null ? null : Clone(s);
        }
    }

    public void Put(BookState state)
    {
        lock (_lock)
        {
            var f = Load();
            f.Books.RemoveAll(b => b.JellyfinUserId == state.JellyfinUserId && b.ItemId == state.ItemId);
            f.Books.Add(Clone(state));
            Save(f);
        }
    }

    /// <summary>Unsent states whose retry time has come. Gives up on ones unsent for MaxAge.</summary>
    public List<BookState> GetDue()
    {
        lock (_lock)
        {
            var f = Load();
            var now = DateTime.UtcNow;
            var stale = f.Books.Where(b => !b.Synced && now - b.UpdatedAt > MaxAge).ToList();
            foreach (var b in stale)
            {
                _logger.LogError("Giving up on sending {Label} to BookHive: unsent for {Days} days", b.Label, MaxAge.TotalDays);
                b.Synced = true;
            }

            if (stale.Count > 0) Save(f);
            return f.Books.Where(b => !b.Synced && b.NextAttemptAt <= now).Select(Clone).ToList();
        }
    }

    public int UnsentFor(Guid userId)
    {
        lock (_lock) return Load().Books.Count(b => b.JellyfinUserId == userId && !b.Synced);
    }

    /// <summary>Sets the next retry time after a failed send.</summary>
    public static void Backoff(BookState s)
    {
        var step = Math.Min(s.Attempts, BackoffMinutes.Length - 1);
        s.Attempts++;
        s.NextAttemptAt = DateTime.UtcNow.AddMinutes(BackoffMinutes[step]);
    }

    private static BookState Clone(BookState s) => s.Copy();

    private BookFile Load()
    {
        if (_file != null) return _file;
        _file = new BookFile();
        var path = _pathProvider();
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return _file;

        try
        {
            _file = JsonSerializer.Deserialize<BookFile>(File.ReadAllText(path)) ?? new BookFile();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "books.json is unreadable, moving it to .bad and starting empty");
            try { File.Move(path, path + ".bad", true); } catch (Exception) { /* best effort */ }
            _file = new BookFile();
        }

        return _file;
    }

    private void Save(BookFile f)
    {
        var path = _pathProvider();
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(f, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not save {Path}", path);
        }
    }

    private sealed class BookFile
    {
        public List<BookLookup> Lookups { get; set; } = new();
        public List<BookState> Books { get; set; } = new();
    }
}
