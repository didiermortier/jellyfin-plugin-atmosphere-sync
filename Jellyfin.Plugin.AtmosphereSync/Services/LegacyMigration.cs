using System;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AtmosphereSync.Services;

/// <summary>
/// 1.x had one account for the whole server. 2.0 has one per Jellyfin user, so the old account
/// moves to the first administrator, together with any watches 1.3 left in the retry queue.
/// Safe to call often: it does nothing once the old fields are empty.
/// </summary>
public static class LegacyMigration
{
    private static readonly object Gate = new();

    public static void TryRun(IUserManager users, AccountStore store, WatchRetryQueue queue, ILogger logger)
    {
        var plugin = Plugin.Instance;
        if (plugin == null || string.IsNullOrEmpty(plugin.Configuration.AtProtocolDid)) return;

        lock (Gate)
        {
            var cfg = plugin.Configuration;
            if (string.IsNullOrEmpty(cfg.AtProtocolDid)) return;

            try
            {
                var admin = users.GetUsers().FirstOrDefault(u => u.HasPermission(PermissionKind.IsAdministrator));
                if (admin == null) return; // users not loaded yet; the background service tries again

                var handle = cfg.AtProtocolHandle;
                if (store.MigrateLegacy(cfg, admin.Id))
                {
                    plugin.SaveConfiguration();
                    queue.AssignOwnerless(admin.Id);
                    logger.LogInformation("Moved the 1.x account {Handle} to Jellyfin user {User}. Other users can now connect their own", handle, admin.Username);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not move the 1.x account yet, will try again");
            }
        }
    }
}
