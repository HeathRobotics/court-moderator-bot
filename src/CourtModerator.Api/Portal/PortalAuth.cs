using System.Security.Claims;
using CourtModerator.Api.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CourtModerator.Api.Portal;

/// <summary>Cookie sessions for the web portal. The API answers 401/403, never a redirect.</summary>
public static class PortalAuth
{
    public const string CookieName = "cm_session";
    public const string OperatorClaim = "cm:operator";
    public const string OperatorPolicy = "Operator";

    public static IServiceCollection AddPortalAuth(this IServiceCollection services, IConfiguration config)
    {
        // Keys live in the database so sessions survive restarts and redeploys.
        services.AddDataProtection()
            .PersistKeysToDbContext<AppDbContext>()
            .SetApplicationName("court-moderator");

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = CookieName;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromDays(7);
                options.SlidingExpiration = true;
                options.Events.OnValidatePrincipal = ValidateAsync;
                options.Events.OnRedirectToLogin = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = ctx =>
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(OperatorPolicy, p => p.RequireAuthenticatedUser().RequireClaim(OperatorClaim, "true"));
        return services;
    }

    /// <summary>
    /// Runs on every request: the user must still exist, and the operator claim is recomputed from the
    /// current <c>Admin:Phones</c> so removing a phone revokes access without waiting for the cookie to expire.
    /// </summary>
    private static async Task ValidateAsync(CookieValidatePrincipalContext ctx)
    {
        var services = ctx.HttpContext.RequestServices;
        var idText = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = Guid.TryParse(idText, out var id)
            ? await services.GetRequiredService<AppDbContext>().Users.AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == id, ctx.HttpContext.RequestAborted)
            : null;
        if (user is null)
        {
            ctx.RejectPrincipal();
            await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return;
        }

        var isOperator = IsOperatorPhone(services.GetRequiredService<IConfiguration>(), user.PhoneE164);
        if (ctx.Principal!.HasClaim(OperatorClaim, isOperator ? "true" : "false")) return;

        var identity = new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(OperatorClaim, isOperator ? "true" : "false"),
            ],
            CookieAuthenticationDefaults.AuthenticationScheme);
        ctx.ReplacePrincipal(new ClaimsPrincipal(identity));
        ctx.ShouldRenew = true;
    }

    public static Guid UserId(ClaimsPrincipal principal) =>
        Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new InvalidOperationException("No signed-in user."));

    /// <summary>True when <paramref name="phoneE164"/> is listed in <c>Admin:Phones</c> (comma-separated).</summary>
    public static bool IsOperatorPhone(IConfiguration config, string phoneE164) =>
        (config["Admin:Phones"] ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains(phoneE164);
}
