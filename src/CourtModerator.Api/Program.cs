using CourtModerator.Api.Configuration;
using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Portal;
using CourtModerator.Api.Sms;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Twilio.Clients;

var builder = WebApplication.CreateBuilder(args);

// Fail closed: outside Development/Testing the host will not start without these secrets.
builder.Services.AddRequiredSecretsValidation();

// Resolved lazily from the final configuration. The localdb fallback is Development-only.
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var env = sp.GetRequiredService<IHostEnvironment>();
    var connectionString = config[RequiredSecrets.ConnectionStringKey];
    if (string.IsNullOrWhiteSpace(connectionString))
    {
        connectionString = env.IsDevelopment()
            ? "Server=(localdb)\\mssqllocaldb;Database=CourtModerator;Trusted_Connection=true;"
            : throw new InvalidOperationException($"{RequiredSecrets.ConnectionStringKey} is not configured.");
    }
    options.UseSqlServer(connectionString);
});

// Injectable clock (tests may replace it), e.g. for recipient-question expiry.
builder.Services.TryAddSingleton(TimeProvider.System);

builder.Services.AddSingleton<AuditAppendLock>();
builder.Services.AddScoped<IAuditLog, HashChainAuditLog>();
builder.Services.AddSingleton<IAnthropicInvoker, AnthropicInvoker>();
builder.Services.AddScoped<IModerator, ClaudeModerator>();

builder.Services.AddSingleton<ITwilioRestClient>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    return new TwilioRestClient(
        config["Twilio:AccountSid"] ?? string.Empty,
        config[RequiredSecrets.TwilioAuthTokenKey] ?? string.Empty);
});
builder.Services.AddScoped<ISmsSender, TwilioSmsSender>();

builder.Services.AddSingleton<IRelayQueue, ChannelRelayQueue>();

builder.Services.AddScoped<CourtModerator.Api.Cases.CaseMembership>();
builder.Services.AddScoped<RephraseHandler>();
builder.Services.AddScoped<CourtModerator.Api.Auth.OtpService>();
builder.Services.AddScoped<DecisionApplier>();
builder.Services.AddScoped<CourtModerator.Api.Facts.FactExtractor>();
builder.Services.AddScoped<CourtModerator.Api.Facts.AutoAnswerer>();
builder.Services.AddHostedService<ModerationWorker>();
builder.Services.AddHostedService<CourtModerator.Api.Facts.FactWorker>();

// Behind the Container Apps ingress, which appends the real client address as the right-most
// X-Forwarded-For value: trust exactly one hop so per-IP limits and consent IPs are the client's.
builder.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor
        | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto;
    o.ForwardLimit = 1;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});
builder.Services.AddPortalAuth(builder.Configuration);

var app = builder.Build();

// Production applies pending EF migrations before the worker starts. Safe because the
// container app is pinned to a single replica (see infra/main.bicep: maxReplicas = 1).
if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    using var scope = app.Services.CreateScope();
    scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.Migrate();
}

// First, so every later component sees the client's address (see the options above).
app.UseForwardedHeaders();

// Public pages (wwwroot): home, sign-up, privacy policy and terms, served at extensionless paths
// because A2P 10DLC campaign reviewers are given these exact URLs.
app.UsePublicPages();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => "ok");
app.MapSmsWebhook();
app.MapSmsStatusWebhook();
app.MapPortalApi();

app.Run();

public partial class Program { }
