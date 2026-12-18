using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using CourtModerator.Api.Data;
using CourtModerator.Api.Tests.Fakes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CourtModerator.Api.Tests;

/// <summary>
/// Boots the real app on in-memory SQLite with a fake SMS sender, for the portal API tests.
/// Clients use an https base address and keep cookies so the Secure session cookie round-trips.
/// </summary>
internal sealed class PortalFactory : WebApplicationFactory<Program>
{
    public const string PlatformNumber = "+15550001000";
    public const string OperatorPhone = "+15550007777";
    public const string AppHeader = "X-Court-Moderator";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public FakeSmsSender Sms { get; } = new();

    /// <summary>One-shot hook before a matching database command (unarmed: does nothing).</summary>
    public CommandHookInterceptor CommandHook { get; } = new();

    public PortalFactory()
    {
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Auth:OtpKey"] = "test-otp-key-000000000000000000000000",
                ["Twilio:PlatformNumber"] = PlatformNumber,
                ["Twilio:AccountSid"] = "ACtest00000000000000000000000000000",
                ["Twilio:AuthToken"] = "test-auth-token-00000000000000000000",
                ["Admin:Phones"] = OperatorPhone,
            });
        });

        builder.ConfigureTestServices(services =>
        {
            var toRemove = services.Where(d =>
                d.ServiceType == typeof(AppDbContext) ||
                d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                d.ServiceType == typeof(DbContextOptions) ||
                (d.ServiceType.IsGenericType &&
                 d.ServiceType.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Options.IConfigureOptions<>) &&
                 d.ServiceType.GenericTypeArguments[0] == typeof(DbContextOptions<AppDbContext>))).ToList();
            foreach (var d in toRemove) services.Remove(d);

            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).AddInterceptors(CommandHook).Options;
            services.AddSingleton(options);
            services.AddScoped(sp => new AppDbContext(sp.GetRequiredService<DbContextOptions<AppDbContext>>()));

            foreach (var d in services.Where(d => d.ServiceType == typeof(CourtModerator.Api.Sms.ISmsSender)).ToList())
                services.Remove(d);
            services.AddSingleton<CourtModerator.Api.Sms.ISmsSender>(Sms);

            foreach (var d in services.Where(d => (d.ImplementationType == typeof(CourtModerator.Api.Worker.ModerationWorker) || d.ImplementationType == typeof(CourtModerator.Api.Facts.FactWorker))).ToList())
                services.Remove(d);
        });
    }

    /// <summary>Changes a configuration value while the app is running.</summary>
    public void SetConfig(string key, string value)
    {
        var root = (IConfigurationRoot)Services.GetRequiredService<IConfiguration>();
        foreach (var p in root.Providers.OfType<Microsoft.Extensions.Configuration.Memory.MemoryConfigurationProvider>())
            p.Set(key, value);
    }

    /// <summary>Creates the schema. Call once after construction.</summary>
    public async Task InitAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureCreatedAsync();
    }

    public HttpClient NewClient() =>
        CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            HandleCookies = true,
            AllowAutoRedirect = false,
        });

    /// <summary>A client with the app header set on every request.</summary>
    public HttpClient NewAppClient()
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Add(AppHeader, "1");
        return client;
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task WithDbAsync(Func<AppDbContext, Task> action) =>
        await WithDbAsync<int>(async db => { await action(db); return 0; });

    /// <summary>The most recent sign-in code texted to <paramref name="phone"/>.</summary>
    public string LastCodeFor(string phone)
    {
        var body = Sms.Sent.Last(s => s.To == phone).Body;
        return Regex.Match(body, @"\d{6}").Value;
    }

    /// <summary>Signs an existing user in: requests a code, reads it from the fake SMS, verifies it.</summary>
    public async Task<HttpResponseMessage> SignInAsync(HttpClient client, string phone)
    {
        var request = await client.PostAsJsonAsync("/api/auth/code", new { phone, mode = "signin" });
        request.EnsureSuccessStatusCode();
        return await client.PostAsJsonAsync("/api/auth/verify", new { phone, otp = LastCodeFor(phone) });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _connection.Dispose();
    }
}
