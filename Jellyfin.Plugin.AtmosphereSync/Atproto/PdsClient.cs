using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Jellyfin.Plugin.AtmosphereSync.Services;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Atproto;

public sealed class PdsResponse
{
    public bool Ok { get; init; }

    /// <summary>HTTP status, or 0 when the request never got an answer (network, no account, dead session).</summary>
    public int Status { get; init; }

    public string Body { get; init; } = string.Empty;

    public JsonElement Json()
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(Body) ? "{}" : Body);
        return doc.RootElement.Clone();
    }
}

/// <summary>
/// The one way this plugin talks to a user's PDS. Every call goes through SendAsync, which:
/// adds the right auth (OAuth DPoP or app-password Bearer), answers a DPoP nonce challenge once,
/// and on an expired token refreshes once and retries, building a fresh HttpContent for every attempt.
/// Refreshes are serialised per account, because OAuth refresh tokens are single-use.
/// </summary>
public class PdsClient
{
    private static readonly TimeSpan RefreshEarly = TimeSpan.FromSeconds(60);

    /// <summary>Refresh at least this often even when idle, so the session never runs out (OAuth refresh tokens last 3 months).</summary>
    public static readonly TimeSpan KeepAliveEvery = TimeSpan.FromDays(7);

    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _refreshLocks = new();
    private readonly IHttpClientFactory _http;
    private readonly AccountStore _store;
    private readonly OAuthClient _oauth;
    private readonly IdentityResolver _identity;
    private readonly ILogger<PdsClient> _logger;

    public PdsClient(IHttpClientFactory http, AccountStore store, OAuthClient oauth, IdentityResolver identity, ILogger<PdsClient> logger)
    {
        _http = http;
        _store = store;
        _oauth = oauth;
        _identity = identity;
        _logger = logger;
    }

    public Task<PdsResponse> GetAsync(Guid userId, string xrpcWithQuery, CancellationToken ct = default) =>
        SendAsync(userId, HttpMethod.Get, xrpcWithQuery, null, ct);

    public Task<PdsResponse> PostJsonAsync(Guid userId, string xrpc, object body, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(body);
        return SendAsync(userId, HttpMethod.Post, xrpc, () => new StringContent(json, Encoding.UTF8, "application/json"), ct);
    }

    public async Task<PdsResponse> SendAsync(Guid userId, HttpMethod method, string xrpc, Func<HttpContent?>? content, CancellationToken ct = default)
    {
        var account = _store.Get(userId);
        if (account == null) return Fail("No Atmosphere account connected.");
        if (account.NeedsReconnect) return Fail("The Atmosphere session has ended. Connect again.");

        if (account.AccessExpiresAt != default && account.AccessExpiresAt - RefreshEarly < DateTime.UtcNow)
            await RefreshAsync(userId, account.AccessToken, ct);

        var refreshed = false;
        var nonceRetried = false;
        using var client = _http.CreateClient(HttpNames.Atproto);
        client.Timeout = TimeSpan.FromSeconds(30);

        while (true)
        {
            account = _store.Get(userId);
            if (account == null || account.NeedsReconnect) return Fail("The Atmosphere session has ended. Connect again.");

            var url = $"{account.PdsUrl}/xrpc/{xrpc}";
            using var req = new HttpRequestMessage(method, url);
            req.Content = content?.Invoke(); // a fresh body per attempt: a sent HttpContent cannot be sent again
            AddAuth(req, account, method.Method, url);

            HttpResponseMessage resp;
            try
            {
                resp = await client.SendAsync(req, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
            {
                _logger.LogWarning("PDS {Pds} did not answer {Xrpc}: {Message}", account.PdsUrl, Strip(xrpc), ex.Message);
                return Fail("Your server did not answer: " + ex.Message);
            }

            using (resp)
            {
                if (resp.Headers.TryGetValues("DPoP-Nonce", out var n)) OAuthClient.SetNonce(Origin(url), n.First());
                var body = await resp.Content.ReadAsStringAsync(ct);
                if (resp.IsSuccessStatusCode) return new PdsResponse { Ok = true, Status = (int)resp.StatusCode, Body = body };

                var status = (int)resp.StatusCode;
                var wwwAuth = string.Join(' ', resp.Headers.WwwAuthenticate.Select(h => h.ToString()));

                if (!nonceRetried && (wwwAuth.Contains("use_dpop_nonce") || body.Contains("use_dpop_nonce")))
                {
                    nonceRetried = true;
                    continue;
                }

                var expired = status == 401 || body.Contains("ExpiredToken") || body.Contains("InvalidToken") || wwwAuth.Contains("invalid_token");
                if (!refreshed && expired)
                {
                    refreshed = true;
                    if (await RefreshAsync(userId, account.AccessToken, ct)) continue;
                }

                _logger.LogWarning("{Xrpc} failed for {Handle}: {Status} {Body}", Strip(xrpc), account.Handle, status, body);
                return new PdsResponse { Ok = false, Status = status, Body = body };
            }
        }
    }

    // ======================== SESSIONS ========================

    /// <summary>
    /// Gets new tokens. If another call already refreshed (the stored token is no longer the one that failed),
    /// uses that instead of spending the refresh token twice.
    /// </summary>
    public async Task<bool> RefreshAsync(Guid userId, string failedAccessToken, CancellationToken ct = default)
    {
        var gate = _refreshLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var a = _store.Get(userId);
            if (a == null || a.NeedsReconnect) return false;
            if (a.AccessToken != failedAccessToken) return true;

            try
            {
                if (a.AuthMethod == AuthMethods.OAuth)
                {
                    var t = await _oauth.RefreshAsync(a, ct);
                    _store.Update(userId, x =>
                    {
                        x.AccessToken = t.AccessToken;
                        x.RefreshToken = string.IsNullOrEmpty(t.RefreshToken) ? x.RefreshToken : t.RefreshToken;
                        x.AccessExpiresAt = t.ExpiresAt;
                        x.Scope = t.Scope;
                        x.LastRefreshAt = DateTime.UtcNow;
                    });
                }
                else
                {
                    await RefreshAppPasswordSessionAsync(a, ct);
                }

                _logger.LogInformation("Refreshed the session of {Handle}", a.Handle);
                return true;
            }
            catch (SessionDeadException ex)
            {
                _logger.LogError("The session of {Handle} has ended: {Message}", a.Handle, ex.Message);
                _store.Update(userId, x => { x.NeedsReconnect = true; x.LastError = ex.Message; });
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Network trouble is not a dead session: keep the tokens and try again later.
                _logger.LogWarning(ex, "Could not refresh the session of {Handle}", a.Handle);
                _store.Update(userId, x => x.LastError = "Could not reach your server to renew the sign-in: " + ex.Message);
                return false;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Called by the background service: renews idle sessions before they can expire.</summary>
    public async Task KeepAliveAsync(CancellationToken ct)
    {
        foreach (var a in _store.All().Where(a => !a.NeedsReconnect && DateTime.UtcNow - a.LastRefreshAt > KeepAliveEvery))
        {
            ct.ThrowIfCancellationRequested();
            await RefreshAsync(a.JellyfinUserId, a.AccessToken, ct);
        }
    }

    /// <summary>App-password sign-in, for servers that are not reachable from the internet.</summary>
    public async Task<AtmosphereAccount> LoginWithAppPasswordAsync(Guid userId, string handle, string appPassword, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(appPassword)) throw new AtprotoException("Enter an app password.");
        var who = await _identity.ResolveAsync(handle, ct);
        var session = await CreateSessionAsync(who.PdsUrl, who.Did, appPassword.Trim(), ct);

        var old = _store.Get(userId);
        var same = old != null && old.Did == who.Did;
        var a = same ? old! : new AtmosphereAccount { JellyfinUserId = userId };
        a.Did = who.Did;
        a.Handle = who.Handle;
        a.PdsUrl = who.PdsUrl;
        a.AuthMethod = AuthMethods.AppPassword;
        a.AppPassword = appPassword.Trim();
        a.AccessToken = session.Access;
        a.RefreshToken = session.Refresh;
        a.AccessExpiresAt = default; // app-password tokens: refresh when the PDS says ExpiredToken
        a.ConnectedAt = a.LastRefreshAt = DateTime.UtcNow;
        a.NeedsReconnect = false;
        a.LastError = null;
        a.Issuer = a.TokenEndpoint = a.RevocationEndpoint = a.DpopKey = a.Scope = string.Empty;
        if (!same) a.ListsCheckedAt = DateTime.MinValue;
        _store.Save(a);
        _logger.LogInformation("Connected {Handle} ({Did}) with an app password for Jellyfin user {User}", a.Handle, a.Did, userId);
        return a;
    }

    private async Task RefreshAppPasswordSessionAsync(AtmosphereAccount a, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpNames.Atproto);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{a.PdsUrl}/xrpc/com.atproto.server.refreshSession");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", a.RefreshToken);
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        (string Access, string Refresh) s;
        if (resp.IsSuccessStatusCode)
        {
            s = ReadSession(body);
        }
        else if (!string.IsNullOrEmpty(a.AppPassword) && (int)resp.StatusCode is 400 or 401)
        {
            // The refresh token ran out; the stored app password can still sign in without the user.
            s = await CreateSessionAsync(a.PdsUrl, a.Did, a.AppPassword, ct);
        }
        else
        {
            throw new SessionDeadException("The sign-in has expired. Connect again.");
        }

        _store.Update(a.JellyfinUserId, x =>
        {
            x.AccessToken = s.Access;
            x.RefreshToken = string.IsNullOrEmpty(s.Refresh) ? x.RefreshToken : s.Refresh;
            x.LastRefreshAt = DateTime.UtcNow;
        });
    }

    private async Task<(string Access, string Refresh)> CreateSessionAsync(string pdsUrl, string identifier, string password, CancellationToken ct)
    {
        using var client = _http.CreateClient(HttpNames.Atproto);
        var json = JsonSerializer.Serialize(new { identifier, password });
        using var resp = await client.PostAsync($"{pdsUrl}/xrpc/com.atproto.server.createSession",
            new StringContent(json, Encoding.UTF8, "application/json"), ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode) return ReadSession(body);

        _logger.LogWarning("createSession at {Pds} failed: {Status} {Body}", pdsUrl, (int)resp.StatusCode, body);
        if ((int)resp.StatusCode is 400 or 401) throw new SessionDeadException("The handle or app password is wrong.");
        throw new AtprotoException("Your server did not accept the sign-in right now. Try again later.");
    }

    private static (string Access, string Refresh) ReadSession(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var access = r.TryGetProperty("accessJwt", out var a) ? a.GetString() : null;
        if (string.IsNullOrEmpty(access)) throw new AtprotoException("Your server returned no session.");
        return (access, r.TryGetProperty("refreshJwt", out var f) ? f.GetString() ?? string.Empty : string.Empty);
    }

    // ======================== HELPERS ========================

    private static void AddAuth(HttpRequestMessage req, AtmosphereAccount a, string method, string url)
    {
        if (a.AuthMethod == AuthMethods.OAuth)
        {
            using var key = Jose.LoadKey(a.DpopKey);
            req.Headers.Authorization = new AuthenticationHeaderValue("DPoP", a.AccessToken);
            req.Headers.Add("DPoP", Jose.DpopProof(key, method, url, OAuthClient.GetNonce(Origin(url)), a.AccessToken));
        }
        else
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", a.AccessToken);
        }
    }

    private static string Origin(string url) => new Uri(url).GetLeftPart(UriPartial.Authority);

    private static string Strip(string xrpc) => xrpc.Split('?')[0];

    private static PdsResponse Fail(string why) => new() { Ok = false, Status = 0, Body = why };
}
