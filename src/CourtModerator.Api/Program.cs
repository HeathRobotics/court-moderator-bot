using CourtModerator.Api.Data;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using CourtModerator.Api.Moderation;
using CourtModerator.Api.Sms;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Twilio.Clients;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration["ConnectionStrings:DefaultConnection"]
    ?? "Server=(localdb)\\mssqllocaldb;Database=CourtModerator;Trusted_Connection=true;";

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddScoped<IAuditLog, HashChainAuditLog>();
builder.Services.AddSingleton<IAnthropicInvoker, AnthropicInvoker>();
builder.Services.AddScoped<IModerator, ClaudeModerator>();

var twilioAccountSid = builder.Configuration["Twilio:AccountSid"] ?? string.Empty;
var twilioAuthToken = builder.Configuration["Twilio:AuthToken"] ?? string.Empty;
builder.Services.AddSingleton<ITwilioRestClient>(
    new TwilioRestClient(twilioAccountSid, twilioAuthToken));
builder.Services.AddScoped<ISmsSender, TwilioSmsSender>();

builder.Services.AddSingleton<IRelayQueue, ChannelRelayQueue>();

var app = builder.Build();

app.MapGet("/health", () => "ok");
app.MapSmsWebhook();

app.Run();

public partial class Program { }
