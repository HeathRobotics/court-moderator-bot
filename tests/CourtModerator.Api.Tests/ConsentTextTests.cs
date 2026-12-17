using CourtModerator.Api.Auth;

namespace CourtModerator.Api.Tests;

[Collection(WebHostCollection.Name)]
public class ConsentTextTests
{
    [Fact]
    public async Task SignupPageShowsTheRegisteredConsentExactly()
    {
        var client = new WebApplicationFactory<Program>().CreateClient();
        var html = await (await client.GetAsync("/signup")).Content.ReadAsStringAsync();

        Assert.Contains(ConsentText.Web.Replace("&", "&amp;"), html);
    }
}
