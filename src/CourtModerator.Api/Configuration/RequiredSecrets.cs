using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CourtModerator.Api.Configuration;

/// <summary>
/// Secrets the service cannot run safely without. Outside the Development and Testing
/// environments, startup fails (ValidateOnStart) if any of them is missing or empty, instead
/// of failing open (an empty Twilio token makes webhook signatures forgeable).
/// </summary>
public sealed class RequiredSecrets
{
    public const string TwilioAuthTokenKey = "Twilio:AuthToken";
    public const string AnthropicApiKeyKey = "Anthropic:ApiKey";
    public const string OtpKeyKey = "Auth:OtpKey";
    public const string ConnectionStringKey = "ConnectionStrings:Default";

    public IReadOnlyDictionary<string, string?> Values { get; set; } = new Dictionary<string, string?>();

    /// <summary>Development and Testing may run without real secrets.</summary>
    public static bool IsLenientEnvironment(IHostEnvironment env) =>
        env.IsDevelopment() || env.IsEnvironment("Testing");
}

internal sealed class RequiredSecretsValidator(IHostEnvironment env) : IValidateOptions<RequiredSecrets>
{
    public ValidateOptionsResult Validate(string? name, RequiredSecrets options)
    {
        if (RequiredSecrets.IsLenientEnvironment(env)) return ValidateOptionsResult.Success;

        var missing = options.Values.Where(kv => string.IsNullOrWhiteSpace(kv.Value)).Select(kv => kv.Key).ToList();
        return missing.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"Required configuration is missing or empty in environment '{env.EnvironmentName}': {string.Join(", ", missing)}");
    }
}

public static class RequiredSecretsExtensions
{
    public static IServiceCollection AddRequiredSecretsValidation(this IServiceCollection services)
    {
        services.AddSingleton<IValidateOptions<RequiredSecrets>, RequiredSecretsValidator>();
        services.AddOptions<RequiredSecrets>()
            .Configure<IConfiguration>((o, cfg) => o.Values = new Dictionary<string, string?>
            {
                [RequiredSecrets.TwilioAuthTokenKey] = cfg[RequiredSecrets.TwilioAuthTokenKey],
                [RequiredSecrets.AnthropicApiKeyKey] = cfg[RequiredSecrets.AnthropicApiKeyKey],
                [RequiredSecrets.OtpKeyKey] = cfg[RequiredSecrets.OtpKeyKey],
                [RequiredSecrets.ConnectionStringKey] = cfg[RequiredSecrets.ConnectionStringKey],
            })
            .ValidateOnStart();
        return services;
    }
}
