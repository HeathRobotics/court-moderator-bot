namespace CourtModerator.Api.Tests;

/// <summary>
/// Test classes that boot the real Program through WebApplicationFactory share this collection
/// so they never run in parallel: the factory intercepts host construction through a
/// process-global DiagnosticListener, and concurrent boots can pick up each other's
/// environment/configuration (observed once as a flaky StartupSecretsTests failure).
/// </summary>
[CollectionDefinition(Name)]
public sealed class WebHostCollection
{
    public const string Name = "WebHost";
}
