using Microsoft.AspNetCore.Http;

namespace CourtModerator.Api.Portal;

public static class PublicPages
{
    /// <summary>Extensionless public paths and the wwwroot file each one serves.</summary>
    private static readonly Dictionary<string, string> Pages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["/"] = "/index.html",
        ["/signup"] = "/signup.html",
        ["/privacy"] = "/privacy.html",
        ["/terms"] = "/terms.html",
    };

    /// <summary>
    /// Rewrites the public page paths to their HTML files so the static file middleware that
    /// follows serves them. Only GET and HEAD are rewritten; anything else falls through.
    /// </summary>
    public static IApplicationBuilder UsePublicPages(this IApplicationBuilder app) =>
        app.Use((context, next) =>
        {
            var request = context.Request;
            var path = request.Path.Value?.TrimEnd('/');
            if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
                && Pages.TryGetValue(string.IsNullOrEmpty(path) ? "/" : path, out var file))
            {
                request.Path = file;
            }
            else if ((HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
                && IsSpaRoute(request.Path))
            {
                // React app routes: serve the shell; real files (assets) and unknown extensions pass through.
                request.Path = "/app/index.html";
            }
            return next(context);
        });

    /// <summary>True for /app and /app/... paths whose last segment has no file extension.</summary>
    private static bool IsSpaRoute(PathString path)
    {
        var value = path.Value ?? string.Empty;
        if (value.Equals("/app", StringComparison.OrdinalIgnoreCase)) return true;
        if (!value.StartsWith("/app/", StringComparison.OrdinalIgnoreCase)) return false;
        var last = value[(value.LastIndexOf('/') + 1)..];
        return !last.Contains('.');
    }
}
