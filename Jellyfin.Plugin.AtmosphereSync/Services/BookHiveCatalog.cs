using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>A book in BookHive's public catalog.</summary>
public class HiveBook
{
    public string HiveId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;

    /// <summary>Tab separated, as BookHive stores it.</summary>
    public string Authors { get; set; } = string.Empty;
    public string? Isbn10 { get; set; }
    public string? Isbn13 { get; set; }
    public string? GoodreadsId { get; set; }
}

/// <summary>What Jellyfin knows about an audiobook, to find it in the catalog.</summary>
public class BookQuery
{
    public List<string> Titles { get; set; } = new();
    public List<string> Authors { get; set; } = new();
    public string? Isbn { get; set; }
}

/// <summary>
/// Finds an audiobook in BookHive's catalog (buzz.bookhive.searchBooks, public, no sign-in).
/// A match needs the same main title (before any ":" or "(") and, when Jellyfin knows one,
/// an author whose last name is in the catalog's authors.
/// </summary>
public class BookHiveCatalog
{
    public const string BaseUrl = "https://bookhive.buzz";

    private readonly IHttpClientFactory _http;
    private readonly ILogger<BookHiveCatalog> _logger;

    public BookHiveCatalog(IHttpClientFactory http, ILogger<BookHiveCatalog> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>The book, null when the catalog has no match. Throws HttpRequestException when BookHive cannot be reached.</summary>
    public async Task<HiveBook?> FindAsync(BookQuery q, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(q.Isbn))
        {
            var byIsbn = (await SearchAsync(q.Isbn, ct))
                .FirstOrDefault(b => b.Isbn13 == q.Isbn || b.Isbn10 == q.Isbn);
            if (byIsbn != null) return byIsbn;
        }

        foreach (var title in q.Titles.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct())
        {
            // "(Unabridged)", "[Dramatised]" and the like are not part of the title the catalog knows.
            var plain = Regex.Replace(title, @"\s*[\(\[][^\)\]]*[\)\]]", string.Empty).Trim();
            if (plain.Length == 0) plain = title;

            var searches = new List<string>();
            if (q.Authors.Count > 0) searches.Add(plain + " " + q.Authors[0]);
            searches.Add(plain);

            foreach (var search in searches)
            {
                var hit = Pick(await SearchAsync(search, ct), title, q.Authors);
                if (hit != null) return hit;
            }
        }

        return null;
    }

    /// <summary>The first result (search order) with the same main title and a matching author.</summary>
    public static HiveBook? Pick(IEnumerable<HiveBook> results, string title, IReadOnlyList<string> authors)
    {
        var wanted = MainTitle(title);
        if (wanted.Length == 0) return null;

        // Name words of 3+ letters, so "Rowling, J.K." and "J. K. Rowling" both give "rowling".
        var names = authors.SelectMany(Words).Where(w => w.Length > 2).Distinct().ToList();
        foreach (var b in results)
        {
            if (MainTitle(b.Title) != wanted) continue;
            if (names.Count == 0) return b;
            var catalogWords = Words(b.Authors);
            if (names.Any(catalogWords.Contains)) return b;
        }

        return null;
    }

    /// <summary>"Sapiens: A Brief History" and "Sapiens (Unabridged)" both become "sapiens".</summary>
    public static string MainTitle(string title) =>
        string.Join(' ', Words(Regex.Split(title ?? string.Empty, @"[:(\[]")[0]));

    /// <summary>Lower case, accents removed, only letters and digits.</summary>
    public static List<string> Words(string s)
    {
        var plain = new StringBuilder();
        foreach (var c in (s ?? string.Empty).Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            plain.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    /// <summary>A Jellyfin provider value that is an ISBN, digits only; otherwise null.</summary>
    public static string? CleanIsbn(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = new string(raw.Where(c => char.IsDigit(c) || c is 'X' or 'x').ToArray()).ToUpperInvariant();
        return s.Length is 10 or 13 ? s : null;
    }

    private async Task<List<HiveBook>> SearchAsync(string query, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpNames.BookHive);
        var url = $"{BaseUrl}/xrpc/buzz.bookhive.searchBooks?q={Uri.EscapeDataString(query)}&limit=25";
        using var resp = await client.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _logger.LogWarning("BookHive search for {Query} failed: {Status}", query, (int)resp.StatusCode);
            throw new HttpRequestException($"BookHive answered {(int)resp.StatusCode}");
        }

        return Parse(body);
    }

    public static List<HiveBook> Parse(string json)
    {
        var list = new List<HiveBook>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("books", out var books) || books.ValueKind != JsonValueKind.Array) return list;

        foreach (var b in books.EnumerateArray())
        {
            var id = Str(b, "id");
            if (string.IsNullOrEmpty(id)) continue;
            var book = new HiveBook { HiveId = id, Title = Str(b, "title") ?? string.Empty, Authors = Str(b, "authors") ?? string.Empty };
            if (b.TryGetProperty("identifiers", out var ids) && ids.ValueKind == JsonValueKind.Object)
            {
                book.Isbn10 = Str(ids, "isbn10");
                book.Isbn13 = Str(ids, "isbn13");
                book.GoodreadsId = Str(ids, "goodreadsId");
            }

            list.Add(book);
        }

        return list;
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
