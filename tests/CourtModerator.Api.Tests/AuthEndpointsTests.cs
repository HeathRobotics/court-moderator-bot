using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using CourtModerator.Api.Auth;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourtModerator.Api.Tests;

[Collection(WebHostCollection.Name)]
public class AuthEndpointsTests
{
    private const string Phone = "+15550002222";
    private const string SignedOutMessage = "If this number has an account, we texted a code.";

    private static async Task<PortalFactory> NewFactoryAsync()
    {
        var f = new PortalFactory();
        await f.InitAsync();
        return f;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static async Task<User> AddUserAsync(PortalFactory f, string phone, string name)
    {
        var user = new User { Id = Guid.NewGuid(), PhoneE164 = phone, DisplayName = name, CreatedAt = DateTimeOffset.UtcNow };
        await f.WithDbAsync(async db => { db.Users.Add(user); await db.SaveChangesAsync(); });
        return user;
    }

    private static async Task AddInvitationAsync(PortalFactory f, string code)
    {
        await f.WithDbAsync(async db =>
        {
            db.InvitationCodes.Add(new InvitationCode
            {
                Code = code, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(14),
            });
            await db.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task SigninForUnknownPhoneSendsNothingButLooksTheSame()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, "+15550003333", "Known");
        var client = f.NewAppClient();

        var unknown = await client.PostAsJsonAsync("/api/auth/code", new { phone = "(555) 000-4444", mode = "signin" });
        var known = await client.PostAsJsonAsync("/api/auth/code", new { phone = "555-000-3333", mode = "signin" });

        Assert.Equal(HttpStatusCode.OK, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.OK, known.StatusCode);
        Assert.Equal(SignedOutMessage, (await JsonOf(unknown)).GetProperty("message").GetString());
        Assert.Equal(SignedOutMessage, (await JsonOf(known)).GetProperty("message").GetString());
        Assert.DoesNotContain(f.Sms.Sent, s => s.To == "+15550004444");
        Assert.Contains(f.Sms.Sent, s => s.To == "+15550003333");
    }

    [Fact]
    public async Task InvalidPhoneIs400()
    {
        using var f = await NewFactoryAsync();
        var r = await f.NewAppClient().PostAsJsonAsync("/api/auth/code", new { phone = "12345", mode = "signin" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Enter a 10-digit US mobile number.", (await JsonOf(r)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task SecondCodeRequestWithinAMinuteIs429()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code", new { phone = Phone, mode = "signin" })).EnsureSuccessStatusCode();
        var again = await client.PostAsJsonAsync("/api/auth/code", new { phone = Phone, mode = "signin" });
        Assert.Equal(HttpStatusCode.TooManyRequests, again.StatusCode);
        Assert.Equal("Please wait a minute and try again.", (await JsonOf(again)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task SignupWithoutConsentIsRejected()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var r = await f.NewAppClient().PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "Alice", consent = false });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("Please agree to receive text messages to continue.", (await JsonOf(r)).GetProperty("error").GetString());
        Assert.Empty(f.Sms.Sent);
    }

    [Fact]
    public async Task SignupRejectsMissingNameAndBadCode()
    {
        using var f = await NewFactoryAsync();
        var client = f.NewAppClient();
        var noName = await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "INV-ABC234", name = " ", consent = true });
        Assert.Equal("Enter your name.", (await JsonOf(noName)).GetProperty("error").GetString());
        var badCode = await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "INV-ZZZZZZ", name = "Alice", consent = true });
        Assert.Equal(HttpStatusCode.BadRequest, badCode.StatusCode);
        Assert.Equal("That code isn't valid.", (await JsonOf(badCode)).GetProperty("error").GetString());
        Assert.Empty(f.Sms.Sent);
    }

    [Fact]
    public async Task SignupWithInvitationThenVerifyCreatesUserAndConsentAndPointsToNewCase()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PortalTest/1.0");

        var code = await client.PostAsJsonAsync("/api/auth/code",
            new { phone = "5550002222", mode = "signup", code = "INV-ABC234", name = "Alice", consent = true });
        Assert.Equal(HttpStatusCode.OK, code.StatusCode);
        Assert.Equal("We texted you a code.", (await JsonOf(code)).GetProperty("message").GetString());

        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) });
        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal("/app/new?invite=INV-ABC234", (await JsonOf(verify)).GetProperty("next").GetString());

        await f.WithDbAsync(async db =>
        {
            var user = await db.Users.SingleAsync(u => u.PhoneE164 == Phone);
            Assert.Equal("Alice", user.DisplayName);
            var consent = await db.ConsentRecords.SingleAsync(c => c.UserId == user.Id);
            Assert.Equal("web", consent.Method);
            Assert.Equal(ConsentText.Version, consent.ConsentTextVersion);
            Assert.Equal("PortalTest/1.0", consent.UserAgent);
            // The invitation is consumed later, by case creation.
            Assert.Null((await db.InvitationCodes.FindAsync("INV-ABC234"))!.UsedAt);
        });

        var me = await client.GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        Assert.Equal("Alice", (await JsonOf(me)).GetProperty("name").GetString());
    }

    [Fact]
    public async Task SignupWithJoinCodeJoinsTheCase()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddInvitationAsync(f, "INV-ABC234");
        string join;
        Guid caseId;
        using (var scope = f.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<CaseMembership>()
                .CreateAsync(inviter, "Alice", "INV-ABC234", CancellationToken.None);
            join = created.JoinCode;
            caseId = created.Case.Id;
        }
        var client = f.NewAppClient();

        (await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = join, name = "Alice", consent = true })).EnsureSuccessStatusCode();
        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) });

        Assert.Equal("/app/", (await JsonOf(verify)).GetProperty("next").GetString());
        await f.WithDbAsync(async db =>
        {
            var c = await db.Cases.Include(x => x.Parties).SingleAsync(x => x.Id == caseId);
            Assert.Equal(CaseStatus.Active, c.Status);
            Assert.Contains(c.Parties, p => p.PhoneE164 == Phone && p.UserId != null);
            Assert.Single(db.ConsentRecords.Where(r => r.Method == "web"));
        });
    }

    [Fact]
    public async Task SignupWithAnAlreadyUsedJoinCodeStillSignsInAndKeepsConsent()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddInvitationAsync(f, "INV-ABC234");
        string join;
        using (var scope = f.Services.CreateScope())
            join = (await scope.ServiceProvider.GetRequiredService<CaseMembership>()
                .CreateAsync(inviter, "Alice", "INV-ABC234", CancellationToken.None)).JoinCode;
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = join, name = "Alice", consent = true })).EnsureSuccessStatusCode();
        // The code is used up between requesting and verifying.
        await f.WithDbAsync(async db =>
        {
            (await db.JoinCodes.FindAsync(join))!.UsedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        });

        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) });

        Assert.Equal(HttpStatusCode.OK, verify.StatusCode);
        Assert.Equal("/app/", (await JsonOf(verify)).GetProperty("next").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/me")).StatusCode);
        await f.WithDbAsync(async db => Assert.Single(await db.ConsentRecords.ToListAsync()));
    }

    [Fact]
    public async Task WrongOtpIs401()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code", new { phone = Phone, mode = "signin" })).EnsureSuccessStatusCode();
        var wrong = f.LastCodeFor(Phone) == "000000" ? "000001" : "000000";

        var r = await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = wrong });

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal("That code didn't work.", (await JsonOf(r)).GetProperty("error").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task MeRequiresSession()
    {
        using var f = await NewFactoryAsync();
        var r = await f.NewClient().GetAsync("/api/me");
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
    }

    [Fact]
    public async Task PostWithoutAppHeaderIs400()
    {
        using var f = await NewFactoryAsync();
        var r = await f.NewClient().PostAsJsonAsync("/api/auth/code", new { phone = Phone, mode = "signin" });
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task SigninThenMeThenLogout()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();

        var verify = await f.SignInAsync(client, Phone);
        Assert.Equal("/app/", (await JsonOf(verify)).GetProperty("next").GetString());
        var me = await JsonOf(await client.GetAsync("/api/me"));
        Assert.Equal("Known", me.GetProperty("name").GetString());
        Assert.Equal(Phone, me.GetProperty("phone").GetString());
        Assert.False(me.GetProperty("isOperator").GetBoolean());
        Assert.False(me.GetProperty("textsPaused").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync("/api/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
    }

    [Fact]
    public async Task OperatorFlagFromAdminPhones()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PortalFactory.OperatorPhone, "Op");
        var client = f.NewAppClient();
        await f.SignInAsync(client, PortalFactory.OperatorPhone);
        Assert.True((await JsonOf(await client.GetAsync("/api/me"))).GetProperty("isOperator").GetBoolean());
    }

    [Fact]
    public async Task TextsPausedFollowsLatestStopOrStart()
    {
        using var f = await NewFactoryAsync();
        var user = await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();
        await f.SignInAsync(client, Phone);

        async Task Log(string type, int minutesAgo) => await f.WithDbAsync(async db =>
        {
            db.RoutingLog.Add(new RoutingLogEntry
            {
                UserId = user.Id, EventType = type, At = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
            });
            await db.SaveChangesAsync();
        });

        await Log("command.start", 10);
        await Log("command.stop", 5);
        Assert.True((await JsonOf(await client.GetAsync("/api/me"))).GetProperty("textsPaused").GetBoolean());
        await Log("command.start", 1);
        Assert.False((await JsonOf(await client.GetAsync("/api/me"))).GetProperty("textsPaused").GetBoolean());
    }

    [Fact]
    public async Task CookieIsHttpOnlyAndLax()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();

        var verify = await f.SignInAsync(client, Phone);

        var cookie = Assert.Single(verify.Headers.GetValues("Set-Cookie"), c => c.StartsWith("cm_session="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
    }
}
