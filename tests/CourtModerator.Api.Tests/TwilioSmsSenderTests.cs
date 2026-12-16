using CourtModerator.Api.Sms;
using Microsoft.Extensions.Configuration;
using Twilio.Clients;
using Twilio.Http;

namespace CourtModerator.Api.Tests;

public sealed class TwilioSmsSenderTests
{
    /// <summary>
    /// Supply a fake ITwilioRestClient; assert SendAsync issues exactly one request
    /// with the correct To, From, and Body POST params.
    /// </summary>
    [Fact]
    public async Task SendsViaTwilioClient()
    {
        const string from = "+15550001111";
        const string to = "+15550002222";
        const string body = "Court hearing scheduled for 9am tomorrow.";

        var fakeClient = new FakeTwilioRestClient();
        var sender = new TwilioSmsSender(fakeClient, Config(null));

        var sid = await sender.SendAsync(from, to, body, CancellationToken.None);

        Assert.Equal("SM_test", sid);

        Assert.Equal(1, fakeClient.RequestCount);

        // PostParams is a List<KeyValuePair<string,string>>
        var postParams = fakeClient.LastRequest!.PostParams;
        Assert.Contains(postParams, kv => kv.Key == "To" && kv.Value == to);
        Assert.Contains(postParams, kv => kv.Key == "From" && kv.Value == from);
        Assert.Contains(postParams, kv => kv.Key == "Body" && kv.Value == body);
        Assert.DoesNotContain(postParams, kv => kv.Key == "StatusCallback");
    }

    [Fact]
    public async Task RelayAsksTwilioToReportDeliveryStatusToThePublicUrl()
    {
        var fakeClient = new FakeTwilioRestClient();
        var sender = new TwilioSmsSender(fakeClient, Config("https://moderator.example.com/"));

        var sid = await sender.RelayAsync("+15550001111", "+15550002222", "hi", CancellationToken.None);

        Assert.Equal("SM_test", sid);
        Assert.Contains(fakeClient.LastRequest!.PostParams,
            kv => kv.Key == "StatusCallback" && kv.Value == "https://moderator.example.com/sms/status");
    }

    [Fact]
    public async Task NoticesDoNotRequestDeliveryStatus()
    {
        var fakeClient = new FakeTwilioRestClient();
        var sender = new TwilioSmsSender(fakeClient, Config("https://moderator.example.com/"));

        await sender.SendAsync("+15550001111", "+15550002222", "hi", CancellationToken.None);

        Assert.DoesNotContain(fakeClient.LastRequest!.PostParams, kv => kv.Key == "StatusCallback");
    }

    private static IConfiguration Config(string? webhookBaseUrl) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Twilio:WebhookBaseUrl"] = webhookBaseUrl })
            .Build();

    // ── minimal fake ─────────────────────────────────────────────────────────

    private sealed class FakeTwilioRestClient : ITwilioRestClient
    {
        public int RequestCount { get; private set; }
        public Request? LastRequest { get; private set; }

        // AccountSid must be non-null; Twilio uses it to build the request URL.
        public string AccountSid => "ACtest00000000000000000000000000000";
        public string? Region => null;
        public Twilio.Http.HttpClient HttpClient => throw new NotSupportedException();

        public Response Request(Request request)
        {
            RequestCount++;
            LastRequest = request;
            return new Response(System.Net.HttpStatusCode.Created,
                "{\"sid\":\"SM_test\",\"status\":\"queued\",\"account_sid\":\"ACtest00000000000000000000000000000\",\"to\":\"+15550002222\",\"from\":\"+15550001111\",\"body\":\"Court hearing scheduled for 9am tomorrow.\",\"num_segments\":\"1\",\"num_media\":\"0\",\"direction\":\"outbound-api\",\"date_created\":null,\"date_updated\":null,\"date_sent\":null,\"price\":null,\"price_unit\":\"USD\",\"error_code\":null,\"error_message\":null,\"uri\":\"/2010-04-01/Accounts/ACtest/Messages/SM_test.json\",\"subresource_uris\":{}}");
        }

        public Task<Response> RequestAsync(Request request)
        {
            return Task.FromResult(Request(request));
        }
    }
}
