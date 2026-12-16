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

    public async Task<string?> SendAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        var message = await MessageResource.CreateAsync(
            to: new PhoneNumber(toE164),
            from: new PhoneNumber(fromE164),
            body: body,
            statusCallback: _statusCallback,
            client: _client);
        return message.Sid;
    }
}
