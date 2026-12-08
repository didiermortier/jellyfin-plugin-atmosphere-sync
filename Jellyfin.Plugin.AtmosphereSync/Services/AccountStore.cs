using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Jellyfin.Plugin.AtmosphereSync.Atproto;
using Jellyfin.Plugin.AtmosphereSync.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// Keeps the Atmosphere accounts (one per Jellyfin user) and the OAuth client key in the plugin
/// data folder. Singleton, thread safe. Callers get copies; every change goes through Update,
/// which saves at once, so a refreshed token is never lost or overwritten by a stale copy.
/// </summary>
public class AccountStore
{
    private const int MaxActivity = 10;

    private readonly object _lock = new();
    private readonly ILogger<AccountStore> _logger;
    private List<AtmosphereAccount>? _accounts;
    private ClientKeyFile? _clientKey;

    public AccountStore(ILogger<AccountStore> logger)
    {
        _logger = logger;
    }

    private static string? Folder => Plugin.Instance?.DataFolderPath;

    public AtmosphereAccount? Get(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            var a = Load().FirstOrDefault(x => x.JellyfinUserId == jellyfinUserId);
            return a == null ? null : Clone(a);
        }
    }

    public List<AtmosphereAccount> All()
    {
        lock (_lock) return Load().Select(Clone).ToList();
    }

    /// <summary>Adds or replaces the account of account.JellyfinUserId.</summary>
    public void Save(AtmosphereAccount account)
    {
        lock (_lock)
        {
            var list = Load();
            list.RemoveAll(x => x.JellyfinUserId == account.JellyfinUserId);
            list.Add(Clone(account));
            Persist(list);
        }
    }

    /// <summary>Changes one account in place and saves. Returns the new copy, or null if there is no account.</summary>
    public AtmosphereAccount? Update(Guid jellyfinUserId, Action<AtmosphereAccount> change)
    {
        lock (_lock)
        {
            var list = Load();
            var a = list.FirstOrDefault(x => x.JellyfinUserId == jellyfinUserId);
            if (a == null) return null;
            change(a);
            Persist(list);
            return Clone(a);
        }
    }

    public bool Remove(Guid jellyfinUserId)
    {
        lock (_lock)
        {
            var list = Load();
            if (list.RemoveAll(x => x.JellyfinUserId == jellyfinUserId) == 0) return false;
            Persist(list);
            return true;
        }
    }

    public void AddActivity(Guid jellyfinUserId, string text, bool ok)
    {
        Update(jellyfinUserId, a =>
        {
            a.RecentActivity.Insert(0, new ActivityEntry { At = DateTime.UtcNow, Text = text, Ok = ok });
            if (a.RecentActivity.Count > MaxActivity)
                a.RecentActivity.RemoveRange(MaxActivity, a.RecentActivity.Count - MaxActivity);
            if (ok && !a.NeedsReconnect) a.LastError = null;
        });
    }

    // ======================== OAUTH CLIENT KEY ========================

    /// <summary>The ES256 key this server signs client assertions with. Created on first use.</summary>
    public (string Kid, string KeyPkcs8) GetClientKey()
    {
        lock (_lock)
        {
            if (_clientKey != null) return (_clientKey.Kid, _clientKey.Key);

            var path = PathOf("client-key.json");
            if (path != null && File.Exists(path))
            {
                try
                {
                    _clientKey = JsonSerializer.Deserialize<ClientKeyFile>(File.ReadAllText(path));
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "client-key.json is unreadable, creating a new key. Connected OAuth accounts must connect again");
                }
            }

            if (_clientKey == null || string.IsNullOrEmpty(_clientKey.Key))
            {
                _clientKey = new ClientKeyFile { Kid = "as-" + Jose.RandomToken(8), Key = Jose.NewKeyPkcs8() };
                WriteAtomic(path, JsonSerializer.Serialize(_clientKey));
                _logger.LogInformation("Created the OAuth client key {Kid}", _clientKey.Kid);
            }

            return (_clientKey.Kid, _clientKey.Key);
        }
    }

    // ======================== MIGRATION FROM 1.x ========================

    /// <summary>
    /// 1.x had one account for the whole server, in the plugin config. Moves it to ownerUserId
    /// and clears the old fields. Returns true if an account was moved.
    /// </summary>
    public bool MigrateLegacy(PluginConfiguration cfg, Guid ownerUserId)
    {
        if (string.IsNullOrEmpty(cfg.AtProtocolDid) ||
            (string.IsNullOrEmpty(cfg.AtProtocolRefreshToken) && string.IsNullOrEmpty(cfg.AtProtocolPassword))) return false;

        lock (_lock)
        {
            if (Load().All(a => a.JellyfinUserId != ownerUserId))
            {
                var host = string.IsNullOrEmpty(cfg.AtProtocolPdsHost) ? "popfeed.social" : cfg.AtProtocolPdsHost.Trim();
                var account = new AtmosphereAccount
                {
                    JellyfinUserId = ownerUserId,
                    Did = cfg.AtProtocolDid,
                    Handle = cfg.AtProtocolHandle,
                    PdsUrl = host.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? host.TrimEnd('/') : "https://" + host.TrimEnd('/'),
                    AuthMethod = AuthMethods.AppPassword,
                    AppPassword = cfg.AtProtocolPassword,
                    AccessToken = cfg.AtProtocolAccessToken,
                    RefreshToken = cfg.AtProtocolRefreshToken,
                    ConnectedAt = DateTime.UtcNow,
                    LastRefreshAt = DateTime.UtcNow,
                    SyncMovies = cfg.AutoPostMovies,
                    SyncTvShows = cfg.AutoPostTvShows,
                    WatchedMoviesListUri = cfg.WatchedMoviesListUri,
                    CurrentlyWatchingTvShowsListUri = cfg.CurrentlyWatchingTvShowsListUri,
                    WatchedTvShowsListUri = cfg.WatchedTvShowsListUri,
                    MovieWatchlistUri = cfg.MovieWatchlistUri,
                    TvShowWatchlistUri = cfg.TvShowWatchlistUri,
                    ListsCheckedAt = DateTime.UtcNow,
                };
                var list = Load();
                list.Add(account);
                Persist(list);
            }
        }

        cfg.AtProtocolHandle = cfg.AtProtocolPassword = cfg.AtProtocolPdsHost = cfg.AtProtocolDid = string.Empty;
        cfg.AtProtocolAccessToken = cfg.AtProtocolRefreshToken = string.Empty;
        cfg.WatchedMoviesListUri = cfg.CurrentlyWatchingTvShowsListUri = cfg.WatchedTvShowsListUri = string.Empty;
        cfg.MovieWatchlistUri = cfg.TvShowWatchlistUri = string.Empty;
        return true;
    }

    // ======================== FILE ========================

    private List<AtmosphereAccount> Load()
    {
        if (_accounts != null) return _accounts;

        _accounts = new List<AtmosphereAccount>();
        var path = PathOf("accounts.json");
        if (path == null || !File.Exists(path)) return _accounts;

        try
        {
            _accounts = JsonSerializer.Deserialize<List<AtmosphereAccount>>(File.ReadAllText(path)) ?? new List<AtmosphereAccount>();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "accounts.json is unreadable, moving it to .bad. Users must connect again");
            try { File.Move(path, path + ".bad", true); } catch (Exception) { /* best effort */ }
        }

        return _accounts;
    }

    private void Persist(List<AtmosphereAccount> list) =>
        WriteAtomic(PathOf("accounts.json"), JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));

    private void WriteAtomic(string? path, string text)
    {
        if (path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, true);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not write {Path}", path);
        }
    }

    private static string? PathOf(string name) => string.IsNullOrEmpty(Folder) ? null : Path.Combine(Folder!, name);

    private static AtmosphereAccount Clone(AtmosphereAccount a) =>
        JsonSerializer.Deserialize<AtmosphereAccount>(JsonSerializer.Serialize(a))!;

    private sealed class ClientKeyFile
    {
        public string Kid { get; set; } = string.Empty;
        public string Key { get; set; } = string.Empty;
    }
}
