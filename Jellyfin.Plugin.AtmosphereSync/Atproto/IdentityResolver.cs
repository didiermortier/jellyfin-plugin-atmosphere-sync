using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Atproto;

public sealed class ResolvedIdentity
{
    public string Did { get; init; } = string.Empty;
    public string Handle { get; init; } = string.Empty;
    public string PdsUrl { get; init; } = string.Empty;
}

/// <summary>Handle to DID to PDS, the way every atproto client must do it before signing in.</summary>
public class IdentityResolver
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<IdentityResolver> _logger;

    public IdentityResolver(IHttpClientFactory http, ILogger<IdentityResolver> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>Accepts a handle (with or without @) or a DID. Throws AtprotoException with a message for the user.</summary>
    public async Task<ResolvedIdentity> ResolveAsync(string input, CancellationToken ct = default)
    {
        var id = (input ?? string.Empty).Trim().TrimStart('@').ToLowerInvariant();
        if (string.IsNullOrEmpty(id)) throw new AtprotoException("Enter your handle, for example alice.bsky.social.");

        string did;
        string? typedHandle = null;
        if (id.StartsWith("did:", StringComparison.Ordinal))
        {
            did = id;
        }
        else
        {
            if (!id.Contains('.')) throw new AtprotoException($"\"{input}\" is not a handle. A handle looks like alice.bsky.social.");
            typedHandle = id;
            did = await ResolveHandleAsync(id, ct) ?? throw new AtprotoException($"Could not find the account {id}. Check the spelling.");
        }

        var doc = await FetchDidDocAsync(did, ct) ?? throw new AtprotoException($"Could not read the identity of {did}.");
        var pds = PdsFromDoc(doc) ?? throw new AtprotoException("This account has no server (PDS) in its identity document.");
        var docHandle = HandleFromDoc(doc);

        // A handle only counts if the DID document names it back.
        var handle = typedHandle != null && typedHandle == docHandle ? typedHandle : docHandle ?? typedHandle ?? did;
        return new ResolvedIdentity { Did = did, Handle = handle, PdsUrl = pds.TrimEnd('/') };
    }

    public async Task<string?> ResolveHandleAsync(string handle, CancellationToken ct = default)
    {
        // Both methods are valid; take whichever answers first with a DID.
        var viaHttps = ViaWellKnownAsync(handle, ct);
        var viaDns = ViaDnsAsync(handle, ct);
        var first = await Task.WhenAny(viaHttps, viaDns);
        var result = await first;
        if (result != null) return result;
        return await (first == viaHttps ? viaDns : viaHttps);
    }

    private async Task<string?> ViaWellKnownAsync(string handle, CancellationToken ct)
    {
        try
        {
            using var client = Client();
            var text = (await client.GetStringAsync($"https://{handle}/.well-known/atproto-did", ct)).Trim();
            return text.StartsWith("did:", StringComparison.Ordinal) && !text.Contains(' ') ? text : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "No well-known DID for {Handle}", handle);
            return null;
        }
    }

    /// <summary>DNS TXT _atproto.&lt;handle&gt; through DNS over HTTPS, since .NET has no TXT lookup.</summary>
    private async Task<string?> ViaDnsAsync(string handle, CancellationToken ct)
    {
        try
        {
            using var client = Client();
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://cloudflare-dns.com/dns-query?name=_atproto.{Uri.EscapeDataString(handle)}&type=TXT");
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/dns-json"));
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (!json.RootElement.TryGetProperty("Answer", out var answers)) return null;
            foreach (var a in answers.EnumerateArray())
            {
                var data = a.TryGetProperty("data", out var d) ? d.GetString()?.Trim('"') : null;
                if (data != null && data.StartsWith("did=did:", StringComparison.Ordinal)) return data[4..];
            }

            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "No DNS DID for {Handle}", handle);
            return null;
        }
    }

    public async Task<JsonElement?> FetchDidDocAsync(string did, CancellationToken ct = default)
    {
        string url;
        if (did.StartsWith("did:plc:", StringComparison.Ordinal)) url = "https://plc.directory/" + did;
        else if (did.StartsWith("did:web:", StringComparison.Ordinal)) url = $"https://{Uri.UnescapeDataString(did[8..])}/.well-known/did.json";
        else throw new AtprotoException($"Unsupported DID method: {did}");

        try
        {
            using var client = Client();
            var text = await client.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (Exception ex) when (ex is not AtprotoException)
        {
            _logger.LogWarning(ex, "Could not fetch DID document for {Did}", did);
            return null;
        }
    }

    public static string? PdsFromDoc(JsonElement doc)
    {
        if (!doc.TryGetProperty("service", out var services) || services.ValueKind != JsonValueKind.Array) return null;
        foreach (var s in services.EnumerateArray())
        {
            var id = s.TryGetProperty("id", out var i) ? i.GetString() : null;
            var type = s.TryGetProperty("type", out var t) ? t.GetString() : null;
            if ((id?.EndsWith("#atproto_pds", StringComparison.Ordinal) ?? false) && type == "AtprotoPersonalDataServer" &&
                s.TryGetProperty("serviceEndpoint", out var ep) && ep.ValueKind == JsonValueKind.String)
                return ep.GetString();
        }

        return null;
    }

    private static string? HandleFromDoc(JsonElement doc)
    {
        if (!doc.TryGetProperty("alsoKnownAs", out var aka) || aka.ValueKind != JsonValueKind.Array) return null;
        return aka.EnumerateArray()
            .Select(x => x.GetString())
            .FirstOrDefault(x => x != null && x.StartsWith("at://", StringComparison.Ordinal))?[5..].ToLowerInvariant();
    }

    private HttpClient Client()
    {
        var c = _http.CreateClient(HttpNames.Atproto);
        c.Timeout = TimeSpan.FromSeconds(15);
        return c;
    }
}

public class AtprotoException : Exception
{
    public AtprotoException(string message) : base(message) { }
}

public static class HttpNames
{
    public const string Atproto = "AtmosphereSync";
    public const string BookHive = "AtmosphereSync-BookHive";
    public const string PopFeed = "AtmosphereSync-PopFeed";
}
