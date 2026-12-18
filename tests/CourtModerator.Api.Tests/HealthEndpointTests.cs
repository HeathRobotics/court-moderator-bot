using Microsoft.Extensions.DependencyInjection;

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

    [Fact]
    public void ProductionContainerBuildsDecisionApplierWithAutoAnswerer()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var scope = factory.Services.CreateScope();
        var applier = scope.ServiceProvider.GetRequiredService<CourtModerator.Api.Worker.DecisionApplier>();
        Assert.True(applier.HasAutoAnswerer);
    }
}
