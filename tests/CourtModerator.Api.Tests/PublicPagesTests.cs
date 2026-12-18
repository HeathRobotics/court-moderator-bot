using System.IO;
using Microsoft.AspNetCore.Hosting;

namespace CourtModerator.Api.Tests;

/// <summary>
/// The public pages the A2P 10DLC campaign reviewers check: they must be reachable without
/// signing in and carry the wording carriers require.
/// </summary>
[Collection(WebHostCollection.Name)]
public class PublicPagesTests
{
    private static async Task<string> GetHtmlAsync(string path)
    {
        var client = new WebApplicationFactory<Program>().CreateClient();
        var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        return await response.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task PrivacyPolicyHasTheRequiredStatementAndBrand()
    {
        var html = await GetHtmlAsync("/privacy");

        Assert.Contains("<title>Privacy Policy", html);
        Assert.Contains("<h1>Privacy Policy</h1>", html);
        Assert.Contains(
            "We do not sell or share your SMS opt-in data or personal information with third parties for marketing purposes",
            html);
        Assert.Contains("HashRate LLC", html);
    }

    [Fact]
    public async Task TermsCarryTheSmsProgramDisclosures()
    {
        var html = await GetHtmlAsync("/terms");

        Assert.Contains("<h1>Terms and Conditions</h1>", html);
        Assert.Contains("Message and data rates may apply", html);
        Assert.Contains("Message frequency varies", html);
        Assert.Contains("HELP", html);
        Assert.Contains("STOP", html);
        Assert.Contains("HashRate LLC", html);
    }

    [Fact]
    public async Task SignUpShowsAnUncheckedConsentBoxAndLinksThePolicies()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("type=\"checkbox\"", html);
        Assert.DoesNotContain(" checked", html);
        Assert.Contains("Msg &amp; data rates may apply", html);
        Assert.Contains("href=\"/privacy\"", html);
        Assert.Contains("href=\"/terms\"", html);
    }

    [Fact]
    public async Task SignupPostsToTheApi()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("/api/auth/code", html);
        Assert.Contains("/api/auth/verify", html);
    }

    [Fact]
    public async Task SignupLinksToSignIn()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("Already signed up?", html);
        Assert.Contains("href=\"/app/signin\"", html);
    }

    [Fact]
    public async Task SignupWarnsStopCoversAllCases()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("Replying STOP stops texts for all of your cases, because every case uses the same number.", html);
    }

    [Fact]
    public async Task SignupOffersResendBackAndGuardsTheRedirect()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("Resend code", html);
        Assert.Contains("Use a different number", html);
        Assert.Contains(@"/^\/app\/(?![\/\\])/", html);
    }

    [Fact]
    public async Task HomePageLinksEveryPublicPage()
    {
        var html = await GetHtmlAsync("/");

        Assert.Contains("href=\"/signup\"", html);
        Assert.Contains("href=\"/privacy\"", html);
        Assert.Contains("href=\"/terms\"", html);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/signup")]
    [InlineData("/privacy")]
    [InlineData("/terms")]
    public async Task EveryPageNamesTheOperatingCompany(string path)
    {
        var html = await GetHtmlAsync(path);

        Assert.Contains("&copy; 2026 HashRate LLC", html);
        Assert.DoesNotContain("court-moderator-bot", html);
    }

    [Theory]
    [InlineData("/privacy")]
    [InlineData("/terms")]
    public async Task PoliciesListTheSupportEmail(string path)
    {
        var html = await GetHtmlAsync(path);

        Assert.Contains("<a href=\"mailto:todd.heath@hashratetrading.com\">todd.heath@hashratetrading.com</a>", html);
    }

    [Fact]
    public async Task ConsentNamesTheCompanySendingTheTexts()
    {
        var html = await GetHtmlAsync("/signup");

        Assert.Contains("text messages from Court Moderator (HashRate LLC)", html);
    }

    [Fact]
    public async Task UnknownPathsStillReturnNotFound()
    {
        var client = new WebApplicationFactory<Program>().CreateClient();
        var response = await client.GetAsync("/no-such-page");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AppRoutesFallBackToTheSpaShell()
    {
        var root = Path.Combine(Path.GetTempPath(), "cm-web-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "app", "assets"));
        await File.WriteAllTextAsync(Path.Combine(root, "app", "index.html"), "<!doctype html><title>shell</title>");
        await File.WriteAllTextAsync(Path.Combine(root, "app", "assets", "index-abc.js"), "console.log(1)");
        try
        {
            var client = new WebApplicationFactory<Program>()
                .WithWebHostBuilder(b => b.UseEnvironment("Testing").UseSetting(WebHostDefaults.WebRootKey, root))
                .CreateClient();

            foreach (var path in new[] { "/app", "/app/", "/app/signin", "/app/cases/42", "/app/admin/invitations" })
            {
                var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Contains("<title>shell</title>", await response.Content.ReadAsStringAsync());
            }

            var asset = await client.GetAsync("/app/assets/index-abc.js");
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal("console.log(1)", await asset.Content.ReadAsStringAsync());

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/app/assets/missing.js")).StatusCode);
            Assert.NotEqual("<!doctype html><title>shell</title>",
                await (await client.GetAsync("/api/nope")).Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/nope")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/appendix")).StatusCode);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
