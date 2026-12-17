using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using CourtModerator.Api.Domain;

namespace CourtModerator.Api.Tests;

[Collection(WebHostCollection.Name)]
public class AdminEndpointsTests
{
    private const string Other = "+15550001111";

    private static async Task<PortalFactory> NewFactoryAsync()
    {
        var f = new PortalFactory();
        await f.InitAsync();
        return f;
    }

    private static async Task<User> AddUserAsync(PortalFactory f, string phone, string name)
    {
        var user = new User { Id = Guid.NewGuid(), PhoneE164 = phone, DisplayName = name, CreatedAt = DateTimeOffset.UtcNow };
        await f.WithDbAsync(async db => { db.Users.Add(user); await db.SaveChangesAsync(); });
        return user;
    }

    private static async Task<HttpClient> SignedInAsync(PortalFactory f, string phone)
    {
        var c = f.NewAppClient();
        (await f.SignInAsync(c, phone)).EnsureSuccessStatusCode();
        return c;
    }

    private static async Task<JsonElement> JsonOf(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task NonOperatorIsForbidden()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, Other, "Alice");
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.NewAppClient().GetAsync("/api/admin/invitations")).StatusCode);
        var client = await SignedInAsync(f, Other);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/admin/invitations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/admin/invitations", new { note = "x" })).StatusCode);
    }

    [Fact]
    public async Task CreateReturnsCodeValidFor14Days()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PortalFactory.OperatorPhone, "Op");
        var client = await SignedInAsync(f, PortalFactory.OperatorPhone);

        var before = DateTimeOffset.UtcNow;
        var response = await client.PostAsJsonAsync("/api/admin/invitations", new { note = "  Smith family  " });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await JsonOf(response);
        var code = body.GetProperty("code").GetString()!;
        Assert.Matches("^INV-[ABCDEFGHJKMNPQRSTUVWXYZ23456789]{6}$", code);
        var expires = body.GetProperty("expiresAt").GetDateTimeOffset();
        Assert.InRange(expires, before.AddDays(14).AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(14).AddMinutes(1));

        var stored = await f.WithDbAsync(db => Task.FromResult(db.InvitationCodes.Single(i => i.Code == code)));
        Assert.Equal("Smith family", stored.Note);

        var empty = await client.PostAsJsonAsync("/api/admin/invitations", new { note = "   " });
        var emptyCode = (await JsonOf(empty)).GetProperty("code").GetString();
        Assert.Null(await f.WithDbAsync(db => Task.FromResult(db.InvitationCodes.Single(i => i.Code == emptyCode).Note)));

        var tooLong = await client.PostAsJsonAsync("/api/admin/invitations", new { note = new string('x', 101) });
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        Assert.Equal("Keep the note under 100 characters.", (await JsonOf(tooLong)).GetProperty("error").GetString());
    }

    [Fact]
    public async Task ListShowsUsedAndExpired()
    {
        using var f = await NewFactoryAsync();
        await AddUserAsync(f, PortalFactory.OperatorPhone, "Op");
        var alice = await AddUserAsync(f, Other, "Alice");
        var caseId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await f.WithDbAsync(async db =>
        {
            db.Cases.Add(new Case { Id = caseId, ShortId = "4821", CreatedAt = now, Status = CaseStatus.Pending });
            db.InvitationCodes.AddRange(
                new InvitationCode { Code = "INV-UNUSED", CreatedAt = now.AddDays(-1), ExpiresAt = now.AddDays(13), Note = "n" },
                new InvitationCode { Code = "INV-EXPIRD", CreatedAt = now.AddDays(-20), ExpiresAt = now.AddDays(-6) },
                new InvitationCode
                {
                    Code = "INV-USEDXX", CreatedAt = now.AddDays(-3), ExpiresAt = now.AddDays(11),
                    UsedByUserId = alice.Id, UsedAt = now.AddDays(-2), CaseId = caseId,
                });
            await db.SaveChangesAsync();
        });
        var client = await SignedInAsync(f, PortalFactory.OperatorPhone);

        var list = await JsonOf(await client.GetAsync("/api/admin/invitations"));

        Assert.Equal(new[] { "INV-UNUSED", "INV-USEDXX", "INV-EXPIRD" },
            list.EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToArray());
        Assert.Equal("unused", list[0].GetProperty("status").GetString());
        Assert.Equal("used", list[1].GetProperty("status").GetString());
        Assert.Equal("Alice", list[1].GetProperty("usedByName").GetString());
        Assert.Equal("4821", list[1].GetProperty("caseShortId").GetString());
        Assert.Equal("expired", list[2].GetProperty("status").GetString());
    }
}
