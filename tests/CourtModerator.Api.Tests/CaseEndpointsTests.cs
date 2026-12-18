using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using CourtModerator.Api.Cases;
using CourtModerator.Api.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourtModerator.Api.Tests;

[Collection(WebHostCollection.Name)]
public class CaseEndpointsTests
{
    private const string PhoneA = "+15550001111";
    private const string PhoneB = "+15550002222";
    private const string PhoneC = "+15550003333";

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

    private static async Task<string> AddInvitationAsync(PortalFactory f, string code)
    {
        await f.WithDbAsync(async db =>
        {
            db.InvitationCodes.Add(new InvitationCode
            {
                Code = code, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(14),
            });
            await db.SaveChangesAsync();
        });
        return code;
    }

    private static async Task<CreatedCase> CreateCaseAsync(PortalFactory f, User inviter, string other, string invite)
    {
        await AddInvitationAsync(f, invite);
        using var scope = f.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<CaseMembership>();
        var db = scope.ServiceProvider.GetRequiredService<CourtModerator.Api.Data.AppDbContext>();
        var u = await db.Users.FirstAsync(x => x.Id == inviter.Id);
        return await m.CreateAsync(u, other, invite, CancellationToken.None);
    }

    private static async Task<HttpClient> SignedInAsync(PortalFactory f, string phone)
    {
        var c = f.NewAppClient();
        (await f.SignInAsync(c, phone)).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task ListsOnlyMyCases()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        var b = await AddUserAsync(f, PhoneB, "Bob");
        var c = await AddUserAsync(f, PhoneC, "Cara");
        var mine = await CreateCaseAsync(f, a, "Stephanie", "INV-AAAAAA");
        await CreateCaseAsync(f, b, "Dan", "INV-BBBBBB");
        var client = await SignedInAsync(f, PhoneA);

        var list = await JsonOf(await client.GetAsync("/api/cases"));

        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal(mine.Case.Id, list[0].GetProperty("id").GetGuid());
        Assert.Equal("pending", list[0].GetProperty("status").GetString());
        Assert.Equal("Stephanie", list[0].GetProperty("otherName").GetString());
        Assert.Equal("inviter", list[0].GetProperty("role").GetString());
        Assert.Equal(mine.Case.ShortId, list[0].GetProperty("shortId").GetString());
        _ = c;
    }

    [Fact]
    public async Task OtherUsersCaseIsNotFound()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        await AddUserAsync(f, PhoneB, "Bob");
        var created = await CreateCaseAsync(f, a, "Stephanie", "INV-AAAAAA");
        var stranger = await SignedInAsync(f, PhoneB);
        var missing = Guid.NewGuid();

        foreach (var id in new[] { created.Case.Id, missing })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/cases/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/cases/{id}/messages")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.PostAsync($"/api/cases/{id}/join-code", null)).StatusCode);
        }
    }

    [Fact]
    public async Task RequiresSignIn()
    {
        using var f = await NewFactoryAsync();
        var client = f.NewAppClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cases")).StatusCode);
    }

    [Fact]
    public async Task CreateCaseReturnsJoinCode()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PhoneA, "Alice");
        await AddInvitationAsync(f, "INV-CCCCCC");
        var client = await SignedInAsync(f, PhoneA);

        var res = await client.PostAsJsonAsync("/api/cases", new { invitationCode = "inv-cccccc", otherParentName = "Stephanie" });

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var body = await JsonOf(res);
        Assert.Matches(@"^\d{6}$", body.GetProperty("joinCode").GetString());
        Assert.Matches(@"^\d{4}$", body.GetProperty("shortId").GetString());
        var id = body.GetProperty("id").GetGuid();
        var one = await JsonOf(await client.GetAsync($"/api/cases/{id}"));
        Assert.Equal(body.GetProperty("joinCode").GetString(), one.GetProperty("joinCode").GetString());
    }

    [Fact]
    public async Task CreateCaseWithBadInvitationIsRejected()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PhoneA, "Alice");
        var client = await SignedInAsync(f, PhoneA);

        var res = await client.PostAsJsonAsync("/api/cases", new { invitationCode = "INV-ZZZZZZ", otherParentName = "Stephanie" });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("That invitation code isn't valid.", (await JsonOf(res)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task JoinCodeVisibleOnlyToInviterWhilePending()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        await AddUserAsync(f, PhoneB, "Bob");
        var created = await CreateCaseAsync(f, a, "Bob", "INV-AAAAAA");
        var inviter = await SignedInAsync(f, PhoneA);
        var invitee = await SignedInAsync(f, PhoneB);

        var before = await JsonOf(await inviter.GetAsync($"/api/cases/{created.Case.Id}"));
        Assert.Equal(created.JoinCode, before.GetProperty("joinCode").GetString());

        var regenerated = await JsonOf(await inviter.PostAsync($"/api/cases/{created.Case.Id}/join-code", null));
        Assert.NotEqual(created.JoinCode, regenerated.GetProperty("joinCode").GetString());
        var current = await JsonOf(await inviter.GetAsync($"/api/cases/{created.Case.Id}"));
        Assert.Equal(regenerated.GetProperty("joinCode").GetString(), current.GetProperty("joinCode").GetString());

        var join = await invitee.PostAsJsonAsync("/api/cases/join", new { joinCode = regenerated.GetProperty("joinCode").GetString(), consent = true });
        Assert.Equal(HttpStatusCode.OK, join.StatusCode);
        Assert.Equal(created.Case.Id, (await JsonOf(join)).GetProperty("id").GetGuid());

        var after = await JsonOf(await inviter.GetAsync($"/api/cases/{created.Case.Id}"));
        Assert.False(after.TryGetProperty("joinCode", out _));
        Assert.Equal("active", after.GetProperty("status").GetString());
        Assert.Equal("Bob", after.GetProperty("otherName").GetString());
        var theirs = await JsonOf(await invitee.GetAsync($"/api/cases/{created.Case.Id}"));
        Assert.False(theirs.TryGetProperty("joinCode", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await inviter.PostAsync($"/api/cases/{created.Case.Id}/join-code", null)).StatusCode);
        await f.WithDbAsync(async db => Assert.Single(db.ConsentRecords.Where(r => r.Method == "web" && r.UserId == db.Users.First(u => u.PhoneE164 == PhoneB).Id)));
    }

    [Fact]
    public async Task InviteeCannotRegenerateJoinCode()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        await AddUserAsync(f, PhoneB, "Bob");
        var created = await CreateCaseAsync(f, a, "Bob", "INV-AAAAAA");
        var inviter = await SignedInAsync(f, PhoneA);
        var invitee = await SignedInAsync(f, PhoneB);
        await invitee.PostAsJsonAsync("/api/cases/join", new { joinCode = created.JoinCode, consent = true });
        Assert.Equal(HttpStatusCode.NotFound, (await invitee.PostAsync($"/api/cases/{created.Case.Id}/join-code", null)).StatusCode);
        _ = inviter;
    }

    [Fact]
    public async Task JoinWithoutConsentIsRejected()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        await AddUserAsync(f, PhoneB, "Bob");
        var created = await CreateCaseAsync(f, a, "Bob", "INV-AAAAAA");
        var invitee = await SignedInAsync(f, PhoneB);

        foreach (var body in new object[] { new { joinCode = created.JoinCode }, new { joinCode = created.JoinCode, consent = false } })
        {
            var res = await invitee.PostAsJsonAsync("/api/cases/join", body);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            Assert.Equal("Please agree to receive text messages to continue.", (await JsonOf(res)).GetProperty("error").GetString());
        }
        await f.WithDbAsync(async db =>
        {
            Assert.Empty(db.ConsentRecords);
            Assert.Empty(db.JoinAttempts.Where(j => j.ClientIp != null));
            Assert.Equal(CaseStatus.Pending, (await db.Cases.FirstAsync(c => c.Id == created.Case.Id)).Status);
        });
    }

    [Fact]
    public async Task JoinWithBadCodeIsRejectedAndThrottled()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PhoneB, "Bob");
        var client = await SignedInAsync(f, PhoneB);

        for (var i = 0; i < 5; i++)
        {
            var bad = await client.PostAsJsonAsync("/api/cases/join", new { joinCode = "000000", consent = true });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Equal("That join code isn't valid.", (await JsonOf(bad)).GetProperty("error").GetString());
        }
        var limited = await client.PostAsJsonAsync("/api/cases/join", new { joinCode = "000000", consent = true });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task SignedInJoinGetsOneOptInConfirmationAndTheFloorNamesItsConsentRecord()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        var b = await AddUserAsync(f, PhoneB, "Bob");
        var created = await CreateCaseAsync(f, a, "Bob", "INV-AAAAAA");
        var invitee = await SignedInAsync(f, PhoneB);

        (await invitee.PostAsJsonAsync("/api/cases/join", new { joinCode = created.JoinCode, consent = true })).EnsureSuccessStatusCode();

        Assert.Single(f.Sms.Sent, s => s.To == PhoneB && s.Body == CourtModerator.Api.Worker.SmsCopy.OptInConfirmation);
        await f.WithDbAsync(async db =>
        {
            var record = await db.ConsentRecords.SingleAsync(r => r.UserId == b.Id);
            var joined = await db.AuditEntries.SingleAsync(e => e.CaseId == created.Case.Id && e.EventType == "case.joined");
            using var payload = JsonDocument.Parse(joined.PayloadJson);
            Assert.Equal(record.Id, payload.RootElement.GetProperty("consentRecordId").GetGuid());
        });
    }

    [Fact]
    public async Task SignedInCodeChecksAreThrottledPerUserAndThrottledRequestsWriteNoRows()
    {
        using var f = await NewFactoryAsync();
        var b = await AddUserAsync(f, PhoneB, "Bob");
        await AddUserAsync(f, PhoneC, "Cara");
        var client = await SignedInAsync(f, PhoneB);

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsJsonAsync("/api/cases/join", new { joinCode = "000000", consent = true })).StatusCode);
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.BadRequest,
                (await client.PostAsJsonAsync("/api/cases", new { invitationCode = "INV-ZZZZZ" + i, otherParentName = "Sam" })).StatusCode);

        // The 6th failure in the window is refused, on either endpoint, and leaves no row.
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await client.PostAsJsonAsync("/api/cases/join", new { joinCode = "000000", consent = true })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await client.PostAsJsonAsync("/api/cases", new { invitationCode = "INV-ZZZZZ9", otherParentName = "Sam" })).StatusCode);
        await f.WithDbAsync(async db =>
        {
            Assert.Equal(5, await db.JoinAttempts.CountAsync());
            Assert.Equal(5, await db.JoinAttempts.CountAsync(j => j.UserId == b.Id));
        });

        // Another signed-in user from the same client is unaffected.
        var other = await SignedInAsync(f, PhoneC);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await other.PostAsJsonAsync("/api/cases/join", new { joinCode = "000000", consent = true })).StatusCode);
    }

    [Fact]
    public async Task RegenerateRacingTheOtherParentJoiningIs404()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        var created = await CreateCaseAsync(f, a, "Bob", "INV-AAAAAA");
        var inviter = await SignedInAsync(f, PhoneA);
        // The other parent joins after the endpoint's own check, just before the service re-reads the status.
        f.CommandHook.Arm(sql => sql.StartsWith("SELECT \"c\".\"Status\"", StringComparison.Ordinal), async command =>
        {
            await using var race = command.Connection!.CreateCommand();
            race.Transaction = command.Transaction;
            race.CommandText = "UPDATE \"Cases\" SET \"Status\" = 'Active' WHERE \"Id\" = $id";
            race.Parameters.Add(new Microsoft.Data.Sqlite.SqliteParameter("$id", created.Case.Id.ToString().ToUpperInvariant()));
            Assert.Equal(1, await race.ExecuteNonQueryAsync());
        });

        var res = await inviter.PostAsync($"/api/cases/{created.Case.Id}/join-code", null);

        Assert.True(f.CommandHook.Fired);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task MessagesPageBy50WithEarlierFlag()
    {
        using var f = await NewFactoryAsync();
        var a = await AddUserAsync(f, PhoneA, "Alice");
        var created = await CreateCaseAsync(f, a, "Stephanie", "INV-AAAAAA");
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await f.WithDbAsync(async db =>
        {
            var inviter = await db.Parties.FirstAsync(p => p.CaseId == created.Case.Id && p.Role == PartyRole.Inviter);
            var invitee = await db.Parties.FirstAsync(p => p.CaseId == created.Case.Id && p.Role == PartyRole.Invitee);
            for (var i = 0; i < 60; i++)
                db.Messages.Add(new Message
                {
                    Id = Guid.NewGuid(), CaseId = created.Case.Id, FromPartyId = inviter.Id, ToPartyId = invitee.Id,
                    OriginalText = $"m{i}", FinalText = $"m{i}", DeliveryState = DeliveryState.Delivered,
                    CreatedAt = t0.AddMinutes(i),
                });
            // Hidden: the other party's blocked message must not count toward a page.
            db.Messages.Add(new Message
            {
                Id = Guid.NewGuid(), CaseId = created.Case.Id, FromPartyId = invitee.Id, ToPartyId = inviter.Id,
                OriginalText = "secret", DeliveryState = DeliveryState.Blocked, CreatedAt = t0.AddMinutes(61),
            });
            await db.SaveChangesAsync();
        });
        var client = await SignedInAsync(f, PhoneA);

        var first = await JsonOf(await client.GetAsync($"/api/cases/{created.Case.Id}/messages"));
        var msgs = first.GetProperty("messages");
        Assert.Equal(50, msgs.GetArrayLength());
        Assert.Equal("m10", msgs[0].GetProperty("text").GetString());
        Assert.Equal("m59", msgs[49].GetProperty("text").GetString());
        Assert.True(first.GetProperty("earlier").GetBoolean());

        var cursor = Uri.EscapeDataString(msgs[0].GetProperty("at").GetDateTimeOffset().ToString("O"));
        var second = await JsonOf(await client.GetAsync($"/api/cases/{created.Case.Id}/messages?before={cursor}"));
        var older = second.GetProperty("messages");
        Assert.Equal(10, older.GetArrayLength());
        Assert.Equal("m0", older[0].GetProperty("text").GetString());
        Assert.Equal("m9", older[9].GetProperty("text").GetString());
        Assert.False(second.GetProperty("earlier").GetBoolean());
    }
}
