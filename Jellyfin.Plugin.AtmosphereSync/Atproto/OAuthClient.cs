using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Jellyfin.Plugin.AtmosphereSync.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Atproto;

/// <summary>Token set returned by the authorization server.</summary>
public sealed class OAuthTokens
{
    public string AccessToken { get; init; } = string.Empty;
    public string RefreshToken { get; init; } = string.Empty;
    public DateTime ExpiresAt { get; init; }
    public string Scope { get; init; } = string.Empty;
    public string Sub { get; init; } = string.Empty;
}

/// <summary>The refresh token is dead (revoked, expired or used). Only a new login helps.</summary>
public class SessionDeadException : AtprotoException
{
    public SessionDeadException(string message) : base(message) { }
}

/// <summary>
/// atproto OAuth as a confidential client: PAR, PKCE S256, DPoP with server nonces and
/// private_key_jwt. The Jellyfin server hosts its own client metadata, so every server is its own client.
/// A confidential client gets about 2 years of session (refresh at least every 3 months) instead of 2 weeks.
/// </summary>
public class OAuthClient
{
    public const string RoutePrefix = "AtmosphereSync/OAuth";

    /// <summary>
    /// Every collection the plugin writes, asked once at Connect. A server that checks permissions
    /// refuses a write to a collection missing here, so a new collection needs this list and a new sign-in.
    /// </summary>
    public static readonly string[] Scopes =
    {
        "atproto",
        "repo:social.popfeed.feed.listItem",   // movies and TV (PopFeed lists, watchlists)
        "repo:social.popfeed.feed.log",        // PopFeed diary entries (2.3)
        "repo:social.popfeed.feed.review",     // ratings and reviews (2.5)
        "repo:social.popfeed.book.progress",   // audiobook progress (2.2)
        "repo:fm.teal.feed.play",              // music plays (2.1)
        "repo:fm.teal.actor.status",           // now playing (2.1)
        "repo:buzz.bookhive.book",             // books (2.2)
        "blob:image/*",                        // posters
    };

    public static string ScopeString => string.Join(' ', Scopes);

    private static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, string> Nonces = new();

    private readonly ConcurrentDictionary<string, PendingLogin> _pending = new();
    private readonly IHttpClientFactory _http;
    private readonly IdentityResolver _identity;
    private readonly AccountStore _store;
    private readonly ILogger<OAuthClient> _logger;

    public OAuthClient(IHttpClientFactory http, IdentityResolver identity, AccountStore store, ILogger<OAuthClient> logger)
    {
        _http = http;
        _identity = identity;
        _store = store;
        _logger = logger;
    }

    // ======================== CLIENT IDENTITY ========================

    public static string ClientId(string publicUrl) => $"{publicUrl}/{RoutePrefix}/client-metadata.json";

    public static string RedirectUri(string publicUrl) => $"{publicUrl}/{RoutePrefix}/Callback";

    public static string JwksUri(string publicUrl) => $"{publicUrl}/{RoutePrefix}/jwks.json";

    /// <summary>The configured public address, cleaned, or null if OAuth cannot work with it.</summary>
    public static string? PublicUrl()
    {
        var url = Plugin.Instance?.Configuration.PublicServerUrl;
        return string.IsNullOrWhiteSpace(url) || CheckPublicUrl(url) != null ? null : url.Trim().TrimEnd('/');
    }

    /// <summary>Null if the address works as an OAuth client address, else the reason in plain words.</summary>
    public static string? CheckPublicUrl(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return "This is not a web address.";
        if (u.Scheme != Uri.UriSchemeHttps) return "The address must start with https://.";
        if (!u.IsDefaultPort) return "The address cannot have a port (like :8096). Use the address behind your reverse proxy.";
        if (IPAddress.TryParse(u.Host, out _)) return "The address must be a domain name, not an IP address.";
        if (!u.Host.Contains('.') || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return "The address must be reachable from the internet.";
        if (!string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment)) return "Remove the part after ? or #.";
        return null;
    }

    public Dictionary<string, object> ClientMetadata(string publicUrl) => new()
    {
        ["client_id"] = ClientId(publicUrl),
        ["client_name"] = "Atmosphere Sync for Jellyfin",
        ["client_uri"] = publicUrl,
        ["application_type"] = "web",
        ["grant_types"] = new[] { "authorization_code", "refresh_token" },
        ["response_types"] = new[] { "code" },
        ["redirect_uris"] = new[] { RedirectUri(publicUrl) },
        ["scope"] = ScopeString,
        ["dpop_bound_access_tokens"] = true,
        ["token_endpoint_auth_method"] = "private_key_jwt",
        ["token_endpoint_auth_signing_alg"] = "ES256",
        ["jwks_uri"] = JwksUri(publicUrl),
    };

    public Dictionary<string, object> Jwks()
    {
        var (kid, pkcs8) = _store.GetClientKey();
        using var key = Jose.LoadKey(pkcs8);
        return new Dictionary<string, object> { ["keys"] = new[] { Jose.PublicJwk(key, kid) } };
    }

    // ======================== LOGIN ========================

    /// <summary>Starts a login for a Jellyfin user. Returns the URL to send the browser to.</summary>
    public async Task<string> StartAsync(Guid jellyfinUserId, string handleOrDid, CancellationToken ct = default)
    {
        var publicUrl = PublicUrl() ?? throw new AtprotoException("Sign-in with OAuth is not set up on this server. Ask your admin, or use an app password.");
        var who = await _identity.ResolveAsync(handleOrDid, ct);
        var server = await DiscoverAuthServerAsync(who.PdsUrl, ct);

        var dpopKey = Jose.NewKeyPkcs8();
        var verifier = Jose.RandomToken(48);
        var state = Jose.RandomToken(24);

        var fields = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId(publicUrl),
            ["redirect_uri"] = RedirectUri(publicUrl),
            ["scope"] = ScopeString,
            ["state"] = state,
            ["code_challenge"] = Jose.Sha256B64Url(verifier),
            ["code_challenge_method"] = "S256",
            ["login_hint"] = who.Handle.StartsWith("did:", StringComparison.Ordinal) ? who.Did : who.Handle,
        };

        using var json = await PostToAuthServerAsync(server, server.ParEndpoint, fields, dpopKey, publicUrl, ct);
        var requestUri = json.RootElement.TryGetProperty("request_uri", out var r) ? r.GetString() : null;
        if (string.IsNullOrEmpty(requestUri)) throw new AtprotoException("Your server did not accept the sign-in request.");

        PrunePending();
        _pending[state] = new PendingLogin(jellyfinUserId, who, server, verifier, dpopKey, DateTime.UtcNow + PendingLifetime);

        return $"{server.AuthorizationEndpoint}?client_id={Uri.EscapeDataString(ClientId(publicUrl))}&request_uri={Uri.EscapeDataString(requestUri)}";
    }

    /// <summary>Finishes a login from the callback. Saves the account and returns it.</summary>
    public async Task<AtmosphereAccount> CompleteAsync(string? state, string? code, string? iss, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(state) || !_pending.TryRemove(state, out var p) || p.ExpiresAt < DateTime.UtcNow)
            throw new AtprotoException("This sign-in link has expired. Start again.");
        if (string.IsNullOrEmpty(code)) throw new AtprotoException("The sign-in did not return a code. Start again.");
        if (!string.Equals(iss, p.Server.Issuer, StringComparison.Ordinal))
            throw new AtprotoException("The sign-in came back from an unexpected server. Start again.");

        var publicUrl = PublicUrl() ?? throw new AtprotoException("Sign-in with OAuth is not set up on this server.");
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = RedirectUri(publicUrl),
            ["code_verifier"] = p.Verifier,
            ["client_id"] = ClientId(publicUrl),
        };

        using var json = await PostToAuthServerAsync(p.Server, p.Server.TokenEndpoint, fields, p.DpopKey, publicUrl, ct);
        var tokens = ReadTokens(json.RootElement);

        // The account that signed in must be the one we resolved, else someone else's server answered.
        if (!string.Equals(tokens.Sub, p.Identity.Did, StringComparison.Ordinal))
            throw new AtprotoException("You signed in with a different account than the one you typed. Start again.");

        var old = _store.Get(p.JellyfinUserId);
        var sameAccount = old != null && old.Did == p.Identity.Did;
        var account = sameAccount ? old! : new AtmosphereAccount { JellyfinUserId = p.JellyfinUserId };
        account.Did = p.Identity.Did;
        account.Handle = p.Identity.Handle;
        account.PdsUrl = p.Identity.PdsUrl;
        account.AuthMethod = AuthMethods.OAuth;
        account.AppPassword = string.Empty;
        account.Issuer = p.Server.Issuer;
        account.TokenEndpoint = p.Server.TokenEndpoint;
        account.RevocationEndpoint = p.Server.RevocationEndpoint ?? string.Empty;
        account.DpopKey = p.DpopKey;
        account.AccessToken = tokens.AccessToken;
        account.RefreshToken = tokens.RefreshToken;
        account.AccessExpiresAt = tokens.ExpiresAt;
        account.Scope = tokens.Scope;
        account.ConnectedAt = DateTime.UtcNow;
        account.LastRefreshAt = DateTime.UtcNow;
        account.NeedsReconnect = false;
        account.LastError = null;
        if (!sameAccount) account.ListsCheckedAt = DateTime.MinValue;

        _store.Save(account);
        _logger.LogInformation("Connected {Handle} ({Did}) with OAuth for Jellyfin user {User}", account.Handle, account.Did, account.JellyfinUserId);
        return account;
    }

    // ======================== REFRESH / REVOKE ========================

    public async Task<OAuthTokens> RefreshAsync(AtmosphereAccount a, CancellationToken ct = default)
    {
        var publicUrl = PublicUrl() ?? throw new SessionDeadException("The server address for OAuth is no longer set. An admin has to fix it, then connect again.");
        var server = new AuthServer(a.Issuer, string.Empty, string.Empty, a.TokenEndpoint, a.RevocationEndpoint);
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = a.RefreshToken,
            ["client_id"] = ClientId(publicUrl),
        };

        using var json = await PostToAuthServerAsync(server, a.TokenEndpoint, fields, a.DpopKey, publicUrl, ct);
        var tokens = ReadTokens(json.RootElement);
        if (!string.Equals(tokens.Sub, a.Did, StringComparison.Ordinal))
            throw new SessionDeadException("The server returned a token for another account.");
        return tokens;
    }

    public async Task RevokeAsync(AtmosphereAccount a)
    {
        var publicUrl = PublicUrl();
        if (publicUrl == null || string.IsNullOrEmpty(a.RevocationEndpoint) || string.IsNullOrEmpty(a.RefreshToken)) return;
        try
        {
            var server = new AuthServer(a.Issuer, string.Empty, string.Empty, a.TokenEndpoint, a.RevocationEndpoint);
            var fields = new Dictionary<string, string> { ["token"] = a.RefreshToken, ["client_id"] = ClientId(publicUrl) };
            using var _ = await PostToAuthServerAsync(server, a.RevocationEndpoint, fields, a.DpopKey, publicUrl, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "Revoking the session of {Handle} failed (it is removed here anyway)", a.Handle);
        }
    }

    // ======================== PLUMBING ========================

    private async Task<AuthServer> DiscoverAuthServerAsync(string pdsUrl, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpNames.Atproto);

        string issuer;
        try
        {
            using var pr = JsonDocument.Parse(await client.GetStringAsync($"{pdsUrl}/.well-known/oauth-protected-resource", ct));
            issuer = pr.RootElement.GetProperty("authorization_servers")[0].GetString()!.TrimEnd('/');
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No OAuth protected resource metadata at {Pds}", pdsUrl);
            throw new AtprotoException("Your server does not support OAuth sign-in yet. Use an app password instead.");
        }

        using var meta = JsonDocument.Parse(await client.GetStringAsync($"{issuer}/.well-known/oauth-authorization-server", ct));
        var m = meta.RootElement;
        string Need(string name) => m.TryGetProperty(name, out var v) && v.GetString() is { Length: > 0 } s
            ? s : throw new AtprotoException($"Your sign-in server is missing {name}.");

        if (Need("issuer").TrimEnd('/') != issuer) throw new AtprotoException("Your sign-in server describes itself wrongly. Use an app password instead.");
        if (m.TryGetProperty("token_endpoint_auth_methods_supported", out var methods) &&
            !methods.EnumerateArray().Any(x => x.GetString() == "private_key_jwt"))
            throw new AtprotoException("Your sign-in server does not support this kind of app. Use an app password instead.");

        return new AuthServer(
            issuer,
            Need("pushed_authorization_request_endpoint"),
            Need("authorization_endpoint"),
            Need("token_endpoint"),
            m.TryGetProperty("revocation_endpoint", out var rev) ? rev.GetString() : null);
    }

    /// <summary>
    /// Form POST to the authorization server with client authentication and a DPoP proof.
    /// Retries once when the server asks for a (new) DPoP nonce, as the spec requires.
    /// </summary>
    private async Task<JsonDocument> PostToAuthServerAsync(
        AuthServer server, string url, Dictionary<string, string> fields, string dpopKeyPkcs8, string publicUrl, CancellationToken ct)
    {
        var (kid, clientKeyPkcs8) = _store.GetClientKey();
        using var clientKey = Jose.LoadKey(clientKeyPkcs8);
        using var dpopKey = Jose.LoadKey(dpopKeyPkcs8);
        using var client = _http.CreateClient(HttpNames.Atproto);
        var origin = new Uri(url).GetLeftPart(UriPartial.Authority);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var form = new Dictionary<string, string>(fields)
            {
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = Jose.ClientAssertion(clientKey, kid, ClientId(publicUrl), server.Issuer),
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(form) };
            Nonces.TryGetValue(origin, out var nonce);
            req.Headers.Add("DPoP", Jose.DpopProof(dpopKey, "POST", url, nonce));

            using var resp = await client.SendAsync(req, ct);
            if (resp.Headers.TryGetValues("DPoP-Nonce", out var n)) Nonces[origin] = n.First();
            var body = await resp.Content.ReadAsStringAsync(ct);

            if (resp.IsSuccessStatusCode)
                return string.IsNullOrWhiteSpace(body) ? JsonDocument.Parse("{}") : JsonDocument.Parse(body);

            var error = ErrorCode(body);
            if (error == "use_dpop_nonce" && attempt == 0) continue;

            _logger.LogWarning("OAuth request to {Url} failed: {Status} {Body}", url, (int)resp.StatusCode, body);
            if (error == "invalid_grant") throw new SessionDeadException("The sign-in has expired or was revoked. Connect again.");
            throw new AtprotoException($"Your sign-in server refused the request ({error ?? ((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture)}).");
        }

        throw new AtprotoException("Your sign-in server keeps asking for a new nonce. Try again.");
    }

    private static OAuthTokens ReadTokens(JsonElement t)
    {
        string S(string name) => t.TryGetProperty(name, out var v) ? v.GetString() ?? string.Empty : string.Empty;
        if (!string.Equals(S("token_type"), "DPoP", StringComparison.OrdinalIgnoreCase))
            throw new AtprotoException("Your server returned an unexpected token type.");
        if (!S("scope").Split(' ').Contains("atproto"))
            throw new AtprotoException("Your server returned a token without the atproto scope.");

        var expiresIn = t.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var secs) ? secs : 300;
        return new OAuthTokens
        {
            AccessToken = S("access_token"),
            RefreshToken = S("refresh_token"),
            ExpiresAt = DateTime.UtcNow.AddSeconds(expiresIn),
            Scope = S("scope"),
            Sub = S("sub"),
        };
    }

    private static string? ErrorCode(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("error", out var e) ? e.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void PrunePending()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _pending.Where(kv => kv.Value.ExpiresAt < now).ToList()) _pending.TryRemove(kv.Key, out _);
    }

    private sealed record AuthServer(string Issuer, string ParEndpoint, string AuthorizationEndpoint, string TokenEndpoint, string? RevocationEndpoint);

    private sealed record PendingLogin(Guid JellyfinUserId, ResolvedIdentity Identity, AuthServer Server, string Verifier, string DpopKey, DateTime ExpiresAt);

    /// <summary>Remembers the latest DPoP nonce a resource server gave us.</summary>
    internal static void SetNonce(string origin, string nonce) => Nonces[origin] = nonce;

    internal static string? GetNonce(string origin) => Nonces.TryGetValue(origin, out var n) ? n : null;
}
