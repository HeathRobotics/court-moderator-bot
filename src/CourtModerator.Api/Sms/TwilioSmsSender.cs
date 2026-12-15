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

    public TwilioSmsSender(ITwilioRestClient client)
    {
        _client = client;
    }

    public async Task SendAsync(string fromE164, string toE164, string body, CancellationToken ct)
    {
        await MessageResource.CreateAsync(
            to: new PhoneNumber(toE164),
            from: new PhoneNumber(fromE164),
            body: body,
            client: _client);
    }
}
