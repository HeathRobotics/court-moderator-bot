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
            return next(context);
        });
}
