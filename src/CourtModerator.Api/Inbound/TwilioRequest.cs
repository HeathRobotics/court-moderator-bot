using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Twilio.Security;

namespace CourtModerator.Api.Inbound;

/// <summary>
/// Reads a Twilio webhook's form body and verifies its X-Twilio-Signature. Shared by every
/// endpoint Twilio calls, so none of them can act on an unsigned request.
/// </summary>
public static class TwilioRequest
{
    /// <summary>
    /// Returns the form parameters, or a rejection (400 for a non-form body, 403 for a missing,
    /// invalid or unverifiable signature) that the endpoint must return as-is.
    /// </summary>
    /// <param name="path">The endpoint's path, e.g. "/sms/inbound"; signed against the public URL.</param>
    public static async Task<(IResult? Rejection, Dictionary<string, string> Params)> ReadValidatedFormAsync(
        HttpRequest request, string path, IConfiguration config, ILogger logger, CancellationToken ct)
    {
        var empty = new Dictionary<string, string>(StringComparer.Ordinal);

        // Never validate with an empty key: an HMAC over an empty key is forgeable.
        var authToken = config["Twilio:AuthToken"];
        if (string.IsNullOrEmpty(authToken))
        {
            logger.LogError("Twilio:AuthToken is not configured; rejecting webhook {Path}.", path);
            return (Results.StatusCode(StatusCodes.Status403Forbidden), empty);
        }

        // Behind ingress the request's own scheme/host are not what Twilio signed.
        var webhookBaseUrl = config["Twilio:WebhookBaseUrl"];
        var requestUrl = !string.IsNullOrWhiteSpace(webhookBaseUrl)
            ? $"{webhookBaseUrl.TrimEnd('/')}{path}"
            : $"{request.Scheme}://{request.Host}{path}";

        // Twilio always posts a form; anything else is not Twilio.
        if (!request.HasFormContentType)
            return (Results.BadRequest(), empty);

        var form = await request.ReadFormAsync(ct);
        var postParams = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in form.Keys)
            postParams[key] = form[key].ToString();

        var signature = request.Headers["X-Twilio-Signature"].ToString();
        // The Twilio validator throws on an empty signature rather than returning false.
        if (string.IsNullOrEmpty(signature)
            || !new RequestValidator(authToken).Validate(requestUrl, postParams, signature))
        {
            return (Results.StatusCode(StatusCodes.Status403Forbidden), empty);
        }

        return (null, postParams);
    }
}
