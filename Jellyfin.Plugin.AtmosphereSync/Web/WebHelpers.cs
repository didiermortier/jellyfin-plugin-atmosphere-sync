using System;
using System.Linq;
using System.Security.Claims;

namespace Jellyfin.Plugin.AtmosphereSync.Web;

internal static class WebHelpers
{
    /// <summary>The Jellyfin user behind the request (claim set by Jellyfin's auth handler), or Guid.Empty.</summary>
    public static Guid UserId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirst("Jellyfin-UserId")?.Value, out var id) ? id : Guid.Empty;

    private static readonly string[] SecondLevel = { "co", "com", "net", "org", "gov", "ac", "edu", "ne", "or", "go" };

    /// <summary>
    /// The owner's domain of a server for display: morel.us-east.host.bsky.network becomes bsky.network,
    /// pds.example.co.uk stays example.co.uk.
    /// </summary>
    public static string ShortHost(string url)
    {
        var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
        var parts = host.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length <= 2) return host;
        var keep = parts[^1].Length == 2 && SecondLevel.Contains(parts[^2]) ? 3 : 2;
        return string.Join('.', parts.Skip(Math.Max(0, parts.Length - keep)));
    }
}
