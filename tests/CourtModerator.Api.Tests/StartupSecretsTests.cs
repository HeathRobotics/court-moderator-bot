using CourtModerator.Api.Moderation;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace CourtModerator.Api.Tests;

/// <summary>Hosts the real Program in a chosen environment with chosen configuration.</summary>
internal sealed class EnvironmentFactory(string environment, Dictionary<string, string?> settings)
    : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
    }
}

[Collection(WebHostCollection.Name)]
public sealed class StartupSecretsTests
{
    private static Dictionary<string, string?> AllSecrets() => new()
    {
        ["Twilio:AuthToken"] = "tok",
        ["Anthropic:ApiKey"] = "sk-ant-test",
        ["Auth:OtpKey"] = "otp-test-key",
        ["ConnectionStrings:Default"] = "Server=example;Database=cm;User Id=u;Password=p;",
    };

    [Theory]
    [InlineData("Twilio:AuthToken")]
    [InlineData("Anthropic:ApiKey")]
    [InlineData("Auth:OtpKey")]
    [InlineData("ConnectionStrings:Default")]
    public void ProductionFailsToStartWhenASecretIsMissing(string missingKey)
    {
        var settings = AllSecrets();
        settings[missingKey] = string.Empty;
        using var factory = new EnvironmentFactory("Production", settings);

        Exception? ex = null;
        try { factory.CreateClient(); } catch (Exception e) { ex = e; }

        Assert.True(ex is not null, $"Host started in Production without {missingKey}");
        var detail = Flatten(ex);
        Assert.True(detail.Contains(missingKey), $"Startup failed for an unexpected reason: {detail}");
    }

    [Fact]
    public void ProductionRequiresOtpKey()
    {
        var settings = AllSecrets();
        settings.Remove("Auth:OtpKey");
        using var factory = new EnvironmentFactory("Production", settings);

        Exception? ex = null;
        try { factory.CreateClient(); } catch (Exception e) { ex = e; }

        Assert.True(ex is not null, "Host started in Production without Auth:OtpKey");
        Assert.Contains("Auth:OtpKey", Flatten(ex));
    }

    [Fact]
    public async Task ProductionStartsWhenAllSecretsArePresent()
    {
        using var factory = new EnvironmentFactory("Production", AllSecrets());
        var response = await factory.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TestingEnvironmentStartsWithoutSecrets()
    {
        using var factory = new EnvironmentFactory("Testing", new Dictionary<string, string?>());
        var response = await factory.CreateClient().GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public void AnthropicClientUsesConfiguredApiKey()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "sk-ant-from-config" })
            .Build();

        var invoker = new AnthropicInvoker(config);

        Assert.Equal("sk-ant-from-config", invoker.Client.ApiKey);
    }

    private static string Flatten(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException) parts.Add(e.Message);
        if (ex is AggregateException agg) parts.AddRange(agg.Flatten().InnerExceptions.Select(e => e.Message));
        return string.Join(" | ", parts);
    }
}
