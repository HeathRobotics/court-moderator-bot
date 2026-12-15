namespace CourtModerator.Api.Tests;

[Collection(WebHostCollection.Name)]
public class HealthEndpointTests
{
    [Fact]
    public async Task ReturnsOk()
    {
        var factory = new WebApplicationFactory<Program>();
        var client = factory.CreateClient();

        var response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var content = await response.Content.ReadAsStringAsync();
        Assert.Equal("ok", content);
    }
}
