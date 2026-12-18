using Microsoft.Extensions.Configuration;
using Twilio.Clients;
using Twilio.Rest.Api.V2010.Account;
using Twilio.Types;

namespace CourtModerator.Api.Sms;

/// <summary>
/// Production implementation of <see cref="ISmsSender"/> backed by the Twilio SDK.
/// Accepts an injected <see cref="ITwilioRestClient"/> so the static global is never
/// initialised; this keeps the class fully testable without real credentials.
/// </summary>
public sealed class TwilioSmsSender : ISmsSender
{
    private readonly ITwilioRestClient _client;
    private readonly Uri? _statusCallback;

    public TwilioSmsSender(ITwilioRestClient client, IConfiguration config)
    {
        _client = client;
        // Twilio reports each message's final carrier status here (see SmsStatusWebhook).
        // Without a public base URL there is nowhere to report to, so no callback is requested.
        var baseUrl = config["Twilio:WebhookBaseUrl"];
        if (!string.IsNullOrWhiteSpace(baseUrl))
            _statusCallback = new Uri($"{baseUrl.TrimEnd('/')}/sms/status");
    }

    public Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct) =>
        CreateAsync(fromE164, toE164, body, statusCallback: null);

    public Task<string?> RelayAsync(string fromE164, string toE164, string body, CancellationToken ct) =>
        CreateAsync(fromE164, toE164, body, _statusCallback);

    public Task<string?> SendTrackedAsync(string fromE164, string toE164, string body, CancellationToken ct) =>
        CreateAsync(fromE164, toE164, body, _statusCallback);

    private async Task<string?> CreateAsync(string fromE164, string toE164, string body, Uri? statusCallback)
    {
        var message = await MessageResource.CreateAsync(
            to: new PhoneNumber(toE164),
            from: new PhoneNumber(fromE164),
            body: body,
            statusCallback: statusCallback,
            client: _client);
        return message.Sid;
    }
}
