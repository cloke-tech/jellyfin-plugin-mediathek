using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Jellyfin.Plugin.Mediathek.Api;

/// <summary>Adds one script to Jellyfin's web client while it is delivered; no file is changed. The script adds
/// "Speichern" to the details page of Mediathek programmes.</summary>
public class WebClientFilter : IStartupFilter
{
    /// <inheritdoc />
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(AddScriptAsync);
        next(app);
    };

    private static async Task AddScriptAsync(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!HttpMethods.IsGet(context.Request.Method)
            || !(path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase) || path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase))
            || !Plugin.Config.EnableSaveButton)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        foreach (var name in new[] { "Accept-Encoding", "If-None-Match", "If-Modified-Since", "Range" })
        {
            context.Request.Headers.Remove(name);
        }

        var body = context.Response.Body;
        using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context).ConfigureAwait(false);
        }
        finally
        {
            context.Response.Body = body;
        }

        var bytes = buffer.ToArray();
        if (context.Response.StatusCode == StatusCodes.Status200OK && context.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true)
        {
            var page = Encoding.UTF8.GetString(bytes);
            var end = page.LastIndexOf("</body>", StringComparison.OrdinalIgnoreCase);
            if (end >= 0)
            {
                bytes = Encoding.UTF8.GetBytes(page.Insert(end, "<script defer src=\"../Mediathek/Embed.js\"></script>"));
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.CacheControl = "no-cache";
                context.Response.ContentLength = bytes.Length;
            }
        }

        if (bytes.Length > 0)
        {
            await body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
