using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.AtmosphereSync.Web;

/// <summary>
/// Adds one script tag to the web client's index.html as it is served. No file of Jellyfin's is changed, so it is
/// gone when the plugin is. Anything unexpected is passed on untouched.
/// </summary>
public class RatingScriptInjector : IStartupFilter
{
    /// <summary>Changes with every build, so browsers never run an old script.</summary>
    private static readonly string Build = typeof(Plugin).Assembly.ManifestModule.ModuleVersionId.ToString("N")[..12];

    // Relative to /web/, so it also works under a base URL.
    private static readonly string Tag = $"<script defer src=\"../AtmosphereSync/ratings.js?v={Build}\"></script>";

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(InvokeAsync);
        next(app);
    };

    public static bool IsIndex(string? path) =>
        path != null && (path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase));

    public static string AddTag(string html)
    {
        var at = html.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
        return at < 0 ? html : html.Insert(at, Tag);
    }

    private static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || !IsIndex(context.Request.Path.Value) ||
            Plugin.Instance?.Configuration is not { } cfg || !(cfg.ShowRatingStars || cfg.ShowPopFeedScore))
        {
            await next(context);
            return;
        }

        // The whole plain page is needed: no "not modified", no part of it, no compression.
        foreach (var h in new[] { "If-None-Match", "If-Modified-Since", "If-Range", "Range", "Accept-Encoding" }) context.Request.Headers.Remove(h);

        var original = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        finally
        {
            context.Response.Body = original;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == 200 && bytes.Length > 0 && !context.Response.Headers.ContainsKey("Content-Encoding") &&
            (context.Response.ContentType ?? string.Empty).StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
        {
            bytes = Encoding.UTF8.GetBytes(AddTag(Encoding.UTF8.GetString(bytes)));
            // These describe the file on disk, not this page. Without them the page is fetched new each time (3 kB).
            context.Response.Headers.Remove("ETag");
            context.Response.Headers.Remove("Last-Modified");
            context.Response.ContentLength = bytes.Length;
        }

        if (bytes.Length > 0) await original.WriteAsync(bytes, context.RequestAborted);
    }
}
