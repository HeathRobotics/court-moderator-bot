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
    public async Task SigninLooksIdenticalWhenThrottledKnownOrUnknown()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();
        var results = new List<(HttpStatusCode, string)>();
        foreach (var phone in new[] { Phone, "+15550004444", Phone, "+15550004444" })
        {
            var r = await client.PostAsJsonAsync("/api/auth/code", new { phone, mode = "signin" });
            results.Add((r.StatusCode, await r.Content.ReadAsStringAsync()));
        }
        Assert.All(results, r => Assert.Equal(results[0], r));
        Assert.Equal(HttpStatusCode.OK, results[0].Item1);
        Assert.Single(f.Sms.Sent);
    }

    [Fact]
    public async Task SignupCodeFailuresNamingOnePhoneDoNotThrottleThatPhone()
    {
        // Ruling R17: the unauthenticated check is throttled per client IP only, so naming someone's
        // phone in failed signups cannot lock that person out.
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        HttpRequestMessage Req(int i, string code) => new(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", $"203.0.113.{i}" } },
            Content = JsonContent.Create(new { phone = Phone, mode = "signup", code, name = "Alice", consent = true }),
        };
        for (var i = 0; i < 10; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(i, "INV-ZZZZZ" + i))).StatusCode);

        var r = await client.SendAsync(Req(50, "INV-ABC234"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task ThrottledSignupCodeChecksWriteNoAttemptRows()
    {
        using var f = await NewFactoryAsync();
        var client = f.NewAppClient();
        HttpRequestMessage Req(int i) => new(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.9" } },
            Content = JsonContent.Create(new { phone = $"555100{i:D4}", mode = "signup", code = "999999", name = "A", consent = true }),
        };
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(i))).StatusCode);
        var before = await f.WithDbAsync(db => db.JoinAttempts.CountAsync());

        for (var i = 20; i < 23; i++)
            Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(Req(i))).StatusCode);

        Assert.Equal(20, before);
        Assert.Equal(before, await f.WithDbAsync(db => db.JoinAttempts.CountAsync()));
    }

    [Fact]
    public async Task FailedSignupsNamingAPhoneDoNotThrottleThatUsersCreateOrJoin()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddUserAsync(f, Phone, "Victim");
        await AddInvitationAsync(f, "INV-ABC234");
        await AddInvitationAsync(f, "INV-DEF567");
        string join;
        using (var scope = f.Services.CreateScope())
            join = (await scope.ServiceProvider.GetRequiredService<CaseMembership>()
                .CreateAsync(inviter, "Victim", "INV-ABC234", CancellationToken.None)).JoinCode;
        var attacker = f.NewAppClient();
        for (var i = 0; i < 10; i++)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/code")
            {
                Headers = { { "X-Forwarded-For", $"198.51.100.{i}" } },
                Content = JsonContent.Create(new { phone = Phone, mode = "signup", code = "INV-ZZZZZ" + i, name = "X", consent = true }),
            };
            Assert.Equal(HttpStatusCode.BadRequest, (await attacker.SendAsync(req)).StatusCode);
        }
        var victim = f.NewAppClient();
        (await f.SignInAsync(victim, Phone)).EnsureSuccessStatusCode();

        var create = await victim.PostAsJsonAsync("/api/cases", new { invitationCode = "INV-DEF567", otherParentName = "Sam" });
        var joined = await victim.PostAsJsonAsync("/api/cases/join", new { joinCode = join, consent = true });

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.Equal(HttpStatusCode.OK, joined.StatusCode);
    }

    [Fact]
    public async Task WebCodeFailuresDoNotLockTheSmsJoinPath()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddInvitationAsync(f, "INV-ABC234");
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var created = await sp.GetRequiredService<CaseMembership>().CreateAsync(inviter, "Alice", "INV-ABC234", CancellationToken.None);
        var client = f.NewAppClient();
        for (var i = 0; i < 5; i++)
            await client.PostAsJsonAsync("/api/auth/code",
                new { phone = Phone, mode = "signup", code = "INV-ZZZZZ" + i, name = "Alice", consent = true });

        var flow = new CourtModerator.Api.Inbound.InboundFlow(
            sp.GetRequiredService<CourtModerator.Api.Data.AppDbContext>(),
            sp.GetRequiredService<CourtModerator.Api.Floor.IAuditLog>(),
            sp.GetRequiredService<CourtModerator.Api.Inbound.IRelayQueue>(),
            sp.GetRequiredService<CourtModerator.Api.Sms.ISmsSender>(),
            sp.GetRequiredService<CaseMembership>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
        await flow.ProcessAsync(new CourtModerator.Api.Inbound.InboundText(
            Phone, PortalFactory.PlatformNumber, "JOIN " + created.JoinCode, "SMjoin1"), CancellationToken.None);

        await f.WithDbAsync(async db =>
            Assert.Equal(CaseStatus.Active, (await db.Cases.FindAsync(created.Case.Id))!.Status));
    }

    [Fact]
    public async Task SmsJoinFailuresDoNotThrottleWebSignup()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        await f.WithDbAsync(async db =>
        {
            for (var i = 0; i < 6; i++)
                db.JoinAttempts.Add(new JoinAttempt { PhoneE164 = Phone, At = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        var r = await f.NewAppClient().PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "Alice", consent = true });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task TwoValueForwardedForUsesTheRightMostAddress()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", "198.51.100.1, 203.0.113.9" } },
            Content = JsonContent.Create(new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "A", consent = true }),
        };
        (await f.NewAppClient().SendAsync(req)).EnsureSuccessStatusCode();
        await f.WithDbAsync(async db =>
            Assert.Equal("203.0.113.9", (await db.OtpChallenges.SingleAsync()).ClientIp));
    }

    [Fact]
    public async Task SignupCodeGuessingIsThrottledPerClientIpAcrossPhones()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        HttpRequestMessage Req(int i, string code) => new(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.9" } },
            Content = JsonContent.Create(new { phone = $"555100{i:D4}", mode = "signup", code, name = "A", consent = true }),
        };
        for (var i = 0; i < 20; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Req(i, "999999"))).StatusCode);

        var r = await client.SendAsync(Req(99, "INV-ABC234"));

        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
        // A different client IP is unaffected.
        var other = Req(98, "INV-ABC234");
        other.Headers.Remove("X-Forwarded-For");
        other.Headers.Add("X-Forwarded-For", "203.0.113.10");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task ForwardedForIsRecordedAsTheClientIp()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.9" } },
            Content = JsonContent.Create(new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "A", consent = true }),
        };
        (await client.SendAsync(req)).EnsureSuccessStatusCode();
        var verifyReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/verify")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.9" } },
            Content = JsonContent.Create(new { phone = Phone, otp = f.LastCodeFor(Phone) }),
        };
        (await client.SendAsync(verifyReq)).EnsureSuccessStatusCode();

        await f.WithDbAsync(async db =>
        {
            Assert.Equal("203.0.113.9", (await db.OtpChallenges.SingleAsync()).ClientIp);
            Assert.Equal("203.0.113.9", (await db.ConsentRecords.SingleAsync()).ClientIp);
        });
    }

    [Fact]
    public async Task SignupChallengeForAnExistingUserSignsInWithoutJoiningOrConsent()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddUserAsync(f, Phone, "Victim");
        await AddInvitationAsync(f, "INV-ABC234");
        string join;
        Guid caseId;
        using (var scope = f.Services.CreateScope())
        {
            var created = await scope.ServiceProvider.GetRequiredService<CaseMembership>()
                .CreateAsync(inviter, "Victim", "INV-ABC234", CancellationToken.None);
            join = created.JoinCode;
            caseId = created.Case.Id;
        }
        var attacker = f.NewAppClient();
        (await attacker.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = join, name = "X", consent = true })).EnsureSuccessStatusCode();
        var victim = f.NewAppClient();

        var verify = await victim.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) });

        // The code is carried to the join form, which still requires the in-app consent box.
        Assert.Equal($"/app/?join={join}", (await JsonOf(verify)).GetProperty("next").GetString());
        Assert.Equal(HttpStatusCode.OK, (await victim.GetAsync("/api/me")).StatusCode);
        await f.WithDbAsync(async db =>
        {
            Assert.Equal(CaseStatus.Pending, (await db.Cases.FindAsync(caseId))!.Status);
            Assert.Empty(db.ConsentRecords);
        });
    }

    [Fact]
    public async Task SignupWithAnInvitationForAnExistingUserPointsToNewCase()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Phone, "Known");
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "inv-abc234", name = "Known", consent = true })).EnsureSuccessStatusCode();

        var verify = await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) });

        Assert.Equal("/app/new?invite=INV-ABC234", (await JsonOf(verify)).GetProperty("next").GetString());
        await f.WithDbAsync(async db => Assert.Empty(await db.ConsentRecords.ToListAsync()));
    }

    [Fact]
    public async Task InvitationSignupGetsExactlyOneOptInConfirmationAfterConsentIsSaved()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "Alice", consent = true })).EnsureSuccessStatusCode();

        (await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) })).EnsureSuccessStatusCode();

        var confirmation = Assert.Single(f.Sms.Sent, s => s.To == Phone && s.Body == CourtModerator.Api.Worker.SmsCopy.OptInConfirmation);
        Assert.Equal(PortalFactory.PlatformNumber, confirmation.From);
        await f.WithDbAsync(async db => Assert.Single(await db.ConsentRecords.ToListAsync()));
    }

    [Fact]
    public async Task JoinCodeSignupGetsExactlyOneOptInConfirmationAndTheFloorNamesItsConsentRecord()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddInvitationAsync(f, "INV-ABC234");
        CreatedCase created;
        using (var scope = f.Services.CreateScope())
            created = await scope.ServiceProvider.GetRequiredService<CaseMembership>()
                .CreateAsync(inviter, "Alice", "INV-ABC234", CancellationToken.None);
        var client = f.NewAppClient();
        (await client.PostAsJsonAsync("/api/auth/code",
            new { phone = Phone, mode = "signup", code = created.JoinCode, name = "Alice", consent = true })).EnsureSuccessStatusCode();

        (await client.PostAsJsonAsync("/api/auth/verify", new { phone = Phone, otp = f.LastCodeFor(Phone) })).EnsureSuccessStatusCode();

        Assert.Single(f.Sms.Sent, s => s.To == Phone && s.Body == CourtModerator.Api.Worker.SmsCopy.OptInConfirmation);
        await f.WithDbAsync(async db =>
        {
            var record = await db.ConsentRecords.SingleAsync();
            var joined = await db.AuditEntries.SingleAsync(e => e.CaseId == created.Case.Id && e.EventType == "case.joined");
            using var payload = JsonDocument.Parse(joined.PayloadJson);
            Assert.Equal(record.Id, payload.RootElement.GetProperty("consentRecordId").GetGuid());
        });
    }

    [Fact]
    public async Task SmsJoinGetsExactlyOneOptInConfirmationAndTheFloorNamesItsConsentRecord()
    {
        using var f = await NewFactoryAsync();
        var inviter = await AddUserAsync(f, "+15550005555", "Inviter");
        await AddInvitationAsync(f, "INV-ABC234");
        using var scope = f.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var created = await sp.GetRequiredService<CaseMembership>().CreateAsync(inviter, "Alice", "INV-ABC234", CancellationToken.None);
        var flow = new CourtModerator.Api.Inbound.InboundFlow(
            sp.GetRequiredService<CourtModerator.Api.Data.AppDbContext>(),
            sp.GetRequiredService<CourtModerator.Api.Floor.IAuditLog>(),
            sp.GetRequiredService<CourtModerator.Api.Inbound.IRelayQueue>(),
            sp.GetRequiredService<CourtModerator.Api.Sms.ISmsSender>(),
            sp.GetRequiredService<CaseMembership>(), TimeProvider.System,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        await flow.ProcessAsync(new CourtModerator.Api.Inbound.InboundText(
            Phone, PortalFactory.PlatformNumber, "JOIN " + created.JoinCode, "SMjoin1"), CancellationToken.None);

        Assert.Single(f.Sms.Sent, s => s.To == Phone && s.Body == CourtModerator.Api.Worker.SmsCopy.OptInConfirmation);
        await f.WithDbAsync(async db =>
        {
            var record = await db.ConsentRecords.SingleAsync(r => r.Method == "sms-join");
            var joined = await db.AuditEntries.SingleAsync(e => e.CaseId == created.Case.Id && e.EventType == "case.joined");
            using var payload = JsonDocument.Parse(joined.PayloadJson);
            Assert.Equal(record.Id, payload.RootElement.GetProperty("consentRecordId").GetGuid());
        });
    }

    [Fact]
    public async Task ConsentRecordCarriesTheEvidenceFromWhenTheBoxWasTicked()
    {
        using var f = await NewFactoryAsync();
        await AddInvitationAsync(f, "INV-ABC234");
        var client = f.NewAppClient();
        var codeReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/code")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.9" }, { "User-Agent", "TickedTheBox/1.0" } },
            Content = JsonContent.Create(new { phone = Phone, mode = "signup", code = "INV-ABC234", name = "A", consent = true }),
        };
        (await client.SendAsync(codeReq)).EnsureSuccessStatusCode();
        var afterCode = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        var verifyReq = new HttpRequestMessage(HttpMethod.Post, "/api/auth/verify")
        {
            Headers = { { "X-Forwarded-For", "203.0.113.50" }, { "User-Agent", "Verifier/2.0" } },
            Content = JsonContent.Create(new { phone = Phone, otp = f.LastCodeFor(Phone) }),
        };
        (await client.SendAsync(verifyReq)).EnsureSuccessStatusCode();

        await f.WithDbAsync(async db =>
        {
            var record = await db.ConsentRecords.SingleAsync();
            Assert.Equal("203.0.113.9", record.ClientIp);
            Assert.Equal("TickedTheBox/1.0", record.UserAgent);
            Assert.True(record.At <= afterCode, $"consent At {record.At:O} should be no later than {afterCode:O}");
            Assert.Equal(ConsentText.Version, record.ConsentTextVersion);
        });
    }

    [Fact]
    public async Task RemovingAnOperatorPhoneFromConfigRevokesTheClaimWithoutReLogin()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PortalFactory.OperatorPhone, "Op");
        var client = f.NewAppClient();
        await f.SignInAsync(client, PortalFactory.OperatorPhone);
        Assert.True((await JsonOf(await client.GetAsync("/api/me"))).GetProperty("isOperator").GetBoolean());

        f.SetConfig("Admin:Phones", "");

        Assert.False((await JsonOf(await client.GetAsync("/api/me"))).GetProperty("isOperator").GetBoolean());
    }

    [Fact]
    public async Task SessionForADeletedUserIsRejected()
    {
        using var f = await NewFactoryAsync();
        var user = await AddUserAsync(f, Phone, "Known");
        var client = f.NewAppClient();
        await f.SignInAsync(client, Phone);
        await f.WithDbAsync(async db =>
        {
            db.Users.Remove(await db.Users.FindAsync(user.Id) ?? throw new InvalidOperationException());
            await db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/me")).StatusCode);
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
