using System.Net;
using System.Net.Http;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourtModerator.Api.Tests;

/// <summary>
/// POST /sms/status: Twilio's delivery-status callback for relayed messages. The carrier's final
/// verdict (delivered / undelivered / failed) is recorded on the message and in the floor.
/// </summary>
[Collection(WebHostCollection.Name)]
public sealed class SmsStatusWebhookTests : IAsyncLifetime
{
    private const string RelaySid = "SMrelay0000000000000000000000000001";
    private readonly SmsWebhookFactory _factory = new();
    private Guid _messageId;

    public async Task InitializeAsync()
    {
        await _factory.SeedAsync();
        await using var db = Db();
        var from = await db.Parties.SingleAsync(p => p.PhoneE164 == _factory.PartyAPhone);
        var to = await db.Parties.SingleAsync(p => p.PhoneE164 == _factory.PartyBPhone);
        _messageId = Guid.NewGuid();
        db.Messages.Add(new Message
        {
            Id = _messageId,
            CaseId = _factory.CaseId,
            FromPartyId = from.Id,
            ToPartyId = to.Id,
            ProviderMessageSid = "SMinbound000000000000000000000000001",
            OriginalText = "Pick-up at 5?",
            FinalText = "Pick-up at 5?",
            Authorship = Authorship.User,
            Tier = MessageTier.Clean,
            DeliveryState = DeliveryState.Delivered,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-10),
            DeliveredAt = DateTimeOffset.UtcNow.AddSeconds(-9),
            RelayMessageSid = RelaySid,
        });
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private AppDbContext Db() => _factory.Services.CreateScope().ServiceProvider.GetRequiredService<AppDbContext>();

    private async Task<HttpResponseMessage> PostStatusAsync(
        string status, string? errorCode = null, string sid = RelaySid, bool validSignature = true)
    {
        var form = new Dictionary<string, string>
        {
            ["MessageSid"] = sid,
            ["MessageStatus"] = status,
            ["To"] = _factory.PartyBPhone,
            ["From"] = _factory.TwilioNumber,
        };
        if (errorCode is not null) form["ErrorCode"] = errorCode;

        var request = new HttpRequestMessage(HttpMethod.Post, "/sms/status")
        {
            Content = new FormUrlEncodedContent(form),
        };
        request.Headers.Add("X-Twilio-Signature",
            validSignature ? _factory.ComputeSignature("http://localhost/sms/status", form) : "invalid-signature");
        return await _factory.CreateClient().SendAsync(request);
    }

    private async Task<Message> MessageAsync()
    {
        await using var db = Db();
        return await db.Messages.SingleAsync(m => m.Id == _messageId);
    }

    private async Task<List<AuditEntry>> CarrierEventsAsync()
    {
        await using var db = Db();
        return await db.AuditEntries.Where(e => e.EventType == "message.carrier_status").ToListAsync();
    }

    private const string AnswerSid = "SManswer000000000000000000000000001";

    private async Task<Guid> SeedAutoAnsweredAsync()
    {
        await using var db = Db();
        var from = await db.Parties.SingleAsync(p => p.PhoneE164 == _factory.PartyAPhone);
        var to = await db.Parties.SingleAsync(p => p.PhoneE164 == _factory.PartyBPhone);
        var id = Guid.NewGuid();
        db.Messages.Add(new Message
        {
            Id = id, CaseId = _factory.CaseId, FromPartyId = from.Id, ToPartyId = to.Id,
            ProviderMessageSid = "SMinbound000000000000000000000000002",
            OriginalText = "Are you working Thursday?", FinalText = "Are you working Thursday?",
            Authorship = Authorship.User, Tier = MessageTier.Clean, DeliveryState = DeliveryState.AutoAnswered,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-5),
            AutoAnswerText = "Party B will be working 4:30 PM to 10 PM on Thursday", AutoAnswerFactIds = "[]",
            AutoAnswerSid = AnswerSid,
        });
        await db.SaveChangesAsync();
        return id;
    }

    [Theory]
    [InlineData("undelivered")]
    [InlineData("failed")]
    public async Task UndeliveredAutoAnswerRelaysTheQuestion(string status)
    {
        var id = await SeedAutoAnsweredAsync();

        var response = await PostStatusAsync(status, "30003", AnswerSid);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = Db();
        var m = await db.Messages.SingleAsync(x => x.Id == id);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Null(m.AutoAnswerText);
        Assert.Equal([_factory.PartyBPhone], _factory.Sms.RelayedTo);
        var events = await db.AuditEntries.Where(e => e.CaseId == _factory.CaseId).Select(e => e.EventType).ToListAsync();
        Assert.Contains("question.auto-answer-failed", events);
        Assert.Contains("message.delivered", events);
        Assert.Empty(await CarrierEventsAsync());
    }

    [Fact]
    public async Task DeliveredAutoAnswerChangesNothing()
    {
        var id = await SeedAutoAnsweredAsync();

        var response = await PostStatusAsync("delivered", sid: AnswerSid);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = Db();
        var m = await db.Messages.SingleAsync(x => x.Id == id);
        Assert.Equal(DeliveryState.AutoAnswered, m.DeliveryState);
        Assert.Empty(_factory.Sms.Sent);
        Assert.Empty(await db.AuditEntries.Where(e => e.CaseId == _factory.CaseId).ToListAsync());
    }

    [Fact]
    public async Task DeliveredCallbackConfirmsDelivery()
    {
        var response = await PostStatusAsync("delivered");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var m = await MessageAsync();
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Equal("delivered", m.CarrierStatus);
        Assert.Null(m.CarrierErrorCode);
        Assert.NotNull(m.CarrierStatusAt);

        var p = SnapshotAssert.Snapshot(Assert.Single(await CarrierEventsAsync()));
        Assert.Equal("delivered", p.Str("carrierStatus"));
        Assert.Equal(RelaySid, p.Str("relayMessageSid"));

        // The sender is told, from the case number.
        var receipt = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(_factory.TwilioNumber, receipt.From);
        Assert.Equal(_factory.PartyAPhone, receipt.To);
        Assert.Equal(SmsCopy.Delivered("Party B"), receipt.Body);
        Assert.Equal(receipt.Body, p.Str("senderReceipt"));
    }

    [Theory]
    [InlineData("undelivered", "30034")]
    [InlineData("failed", "30006")]
    public async Task UndeliveredOrFailedCallbackMarksMessageUndelivered(string status, string errorCode)
    {
        var response = await PostStatusAsync(status, errorCode);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var m = await MessageAsync();
        Assert.Equal(DeliveryState.Undelivered, m.DeliveryState);
        Assert.Equal(status, m.CarrierStatus);
        Assert.Equal(int.Parse(errorCode), m.CarrierErrorCode);

        var p = SnapshotAssert.Snapshot(Assert.Single(await CarrierEventsAsync()));
        Assert.Equal("Undelivered", p.Str("deliveryState"));
        Assert.Equal(errorCode, p.Str("carrierErrorCode"));

        var receipt = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(_factory.PartyAPhone, receipt.To);
        Assert.Equal(SmsCopy.NotDelivered("Party B", int.Parse(errorCode)), receipt.Body);
        Assert.Empty(_factory.Sms.RelayedTo); // a receipt is a notice: no receipt for the receipt
    }

    [Fact]
    public async Task ReceiptFailureStillAcknowledgesTheCallback()
    {
        _factory.Sms.ThrowOnSend = new InvalidOperationException("Twilio down");

        var response = await PostStatusAsync("delivered");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("delivered", (await MessageAsync()).CarrierStatus);
        Assert.Single(await CarrierEventsAsync());
    }

    [Theory]
    [InlineData("queued")]
    [InlineData("sent")]
    [InlineData("accepted")]
    public async Task InterimStatusesAreIgnored(string status)
    {
        var response = await PostStatusAsync(status);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var m = await MessageAsync();
        Assert.Null(m.CarrierStatus);
        Assert.Equal(DeliveryState.Delivered, m.DeliveryState);
        Assert.Empty(await CarrierEventsAsync());
        Assert.Empty(_factory.Sms.Sent);
    }

    [Fact]
    public async Task RepeatedCallbackIsRecordedOnce()
    {
        await PostStatusAsync("undelivered", "30034");
        var response = await PostStatusAsync("undelivered", "30034");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Single(await CarrierEventsAsync());
        Assert.Single(_factory.Sms.Sent); // one receipt, not two
    }

    [Fact]
    public async Task CallbackThatBeatsTheRelaySaveIsStillRecorded()
    {
        // Twilio can reject a text (e.g. 30034) and call back before the worker has saved the
        // relay's SID. The callback waits briefly for the SID to appear.
        const string lateSid = "SMlate00000000000000000000000000001";
        await using (var db = Db())
        {
            var m = await db.Messages.SingleAsync(x => x.Id == _messageId);
            m.RelayMessageSid = null;
            await db.SaveChangesAsync();
        }

        var callback = PostStatusAsync("undelivered", "30034", sid: lateSid);
        await Task.Delay(300);
        await using (var db = Db())
        {
            var m = await db.Messages.SingleAsync(x => x.Id == _messageId);
            m.RelayMessageSid = lateSid;
            await db.SaveChangesAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await callback).StatusCode);
        var saved = await MessageAsync();
        Assert.Equal(DeliveryState.Undelivered, saved.DeliveryState);
        Assert.Equal(30034, saved.CarrierErrorCode);
        Assert.Single(await CarrierEventsAsync());
    }

    [Fact]
    public async Task UnknownSidIsAcknowledgedAndIgnored()
    {
        // Notices to the sender (blocked, rephrase options) are not tracked.
        var response = await PostStatusAsync("undelivered", "30034", sid: "SMnotice00000000000000000000000001");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null((await MessageAsync()).CarrierStatus);
        Assert.Empty(await CarrierEventsAsync());
    }

    [Fact]
    public async Task BadSignatureIsRejected()
    {
        var response = await PostStatusAsync("undelivered", "30034", validSignature: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Null((await MessageAsync()).CarrierStatus);
    }

    [Fact]
    public async Task MissingSignatureIsRejected()
    {
        var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["MessageSid"] = RelaySid,
            ["MessageStatus"] = "delivered",
        });

        var response = await _factory.CreateClient().PostAsync("/sms/status", content);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
