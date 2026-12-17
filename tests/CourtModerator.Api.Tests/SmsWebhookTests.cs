using System.Collections.Generic;
using System.Collections.Specialized;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using CourtModerator.Api.Data;
using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using CourtModerator.Api.Inbound;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Twilio.Security;
using Xunit;

namespace CourtModerator.Api.Tests;

// ───────────────────────────────────────────────────────────────────────────
// Capturing fake for IRelayQueue
// ───────────────────────────────────────────────────────────────────────────
internal sealed class CapturingRelayQueue : IRelayQueue
{
    private readonly List<RelayJob> _jobs = new();

    public IReadOnlyList<RelayJob> Jobs => _jobs;

    public ValueTask EnqueueAsync(RelayJob job, CancellationToken ct)
    {
        _jobs.Add(job);
        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<RelayJob> DequeueAllAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var j in _jobs)
        {
            yield return j;
            await Task.Yield();
        }
    }
}

/// <summary>Throws a DbUpdateException on save when armed, simulating a transient DB failure.</summary>
internal sealed class FailingSaveInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
{
    public bool Armed { get; set; }

    public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
        Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
        Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (Armed) throw new DbUpdateException("simulated transient failure");
        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}

// ───────────────────────────────────────────────────────────────────────────
// Custom WebApplicationFactory
// ───────────────────────────────────────────────────────────────────────────
internal sealed class SmsWebhookFactory : WebApplicationFactory<Program>, IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly string _authToken;
    public const string DefaultAuthToken = "test-auth-token-00000000000000000000";

    public CapturingRelayQueue Queue { get; } = new CapturingRelayQueue();
    public FailingSaveInterceptor FailingSave { get; } = new();
    public CourtModerator.Api.Tests.Fakes.FakeSmsSender Sms { get; } = new();

    // Seeded data, set during ConfigureWebHost
    public Guid CaseId { get; private set; }
    public string TwilioNumber { get; } = "+15550001000";
    public string PartyAPhone { get; } = "+15550001111";
    public string PartyBPhone { get; } = "+15550002222";
    public string UnknownPhone { get; } = "+15550009999";

    public SmsWebhookFactory(string authToken = DefaultAuthToken)
    {
        _authToken = authToken;
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Twilio:AuthToken"] = _authToken,
                ["Twilio:AccountSid"] = "ACtest00000000000000000000000000000",
                // Override webhook base URL so signature is computed against http://localhost
                ["Twilio:WebhookBaseUrl"] = "http://localhost",
                // Keep the status callback's wait for a not-yet-saved relay short in tests.
                ["Twilio:StatusMatchWaitMs"] = "1500",
            });
        });

        builder.ConfigureTestServices(services =>
        {
            // Remove ALL AppDbContext and DbContextOptions registrations so only SQLite remains.
            // ConfigureTestServices runs last (after the app's ConfigureServices) so this wins.
            var toRemove = services
                .Where(d =>
                    d.ServiceType == typeof(AppDbContext) ||
                    d.ServiceType == typeof(DbContextOptions<AppDbContext>) ||
                    d.ServiceType == typeof(DbContextOptions) ||
                    // Also remove IConfigureOptions<DbContextOptions<AppDbContext>> registered by AddDbContext
                    d.ServiceType.IsGenericType &&
                    d.ServiceType.GetGenericTypeDefinition() == typeof(Microsoft.Extensions.Options.IConfigureOptions<>) &&
                    d.ServiceType.GenericTypeArguments.Length == 1 &&
                    d.ServiceType.GenericTypeArguments[0] == typeof(DbContextOptions<AppDbContext>))
                .ToList();
            foreach (var d in toRemove) services.Remove(d);

            // Build options directly from the shared connection and register as a singleton
            var sqliteOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(_connection)
                .AddInterceptors(FailingSave)
                .Options;
            services.AddSingleton(sqliteOptions);
            services.AddScoped<AppDbContext>(sp =>
            {
                var opts = sp.GetRequiredService<DbContextOptions<AppDbContext>>();
                return new AppDbContext(opts);
            });

            // Replace IRelayQueue with the capturing fake
            var queueDescriptor = services.SingleOrDefault(
                d => d.ServiceType == typeof(IRelayQueue));
            if (queueDescriptor != null) services.Remove(queueDescriptor);
            services.AddSingleton<IRelayQueue>(Queue);

            // No background worker in webhook tests: jobs are only captured, never moderated.
            var workers = services.Where(d => d.ImplementationType == typeof(CourtModerator.Api.Worker.ModerationWorker)).ToList();
            foreach (var d in workers) services.Remove(d);

            var smsDescriptors = services.Where(d => d.ServiceType == typeof(CourtModerator.Api.Sms.ISmsSender)).ToList();
            foreach (var d in smsDescriptors) services.Remove(d);
            services.AddSingleton<CourtModerator.Api.Sms.ISmsSender>(Sms);
        });
    }

    /// <summary>Seed the database and return once the schema + data are ready.</summary>
    public async Task SeedAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.EnsureCreatedAsync();

        var caseId = Guid.NewGuid();
        CaseId = caseId;

        var caseEntity = new Case
        {
            Id = caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            ShortId = "1006",
            Status = CaseStatus.Active,
        };
        db.Cases.Add(caseEntity);

        db.Parties.Add(new Party
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DisplayName = "Party A",
            PhoneE164 = PartyAPhone,
            Role = PartyRole.Inviter,
        });

        db.Parties.Add(new Party
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DisplayName = "Party B",
            PhoneE164 = PartyBPhone,
            Role = PartyRole.Invitee,
        });

        db.CaseNumbers.Add(new CaseNumber
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            TwilioNumberE164 = TwilioNumber,
            MessagingServiceSid = "MG00000000000000000000000000000000",
        });

        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Compute a valid X-Twilio-Signature for the given URL and POST parameters.
    /// Uses Twilio's standard HMAC-SHA1 algorithm via RequestValidator.
    /// </summary>
    public string ComputeSignature(string url, Dictionary<string, string> postParams)
    {
        // Build HMAC-SHA1 signature manually: url + sorted key/value pairs concatenated
        // then HMAC-SHA1 with authToken, base64 encoded.
        // We use RequestValidator's internal logic by calling BuildSignature via reflection
        // — or we reimplement the well-known algorithm here.
        var sortedParams = new SortedDictionary<string, string>(postParams);
        var sb = new System.Text.StringBuilder(url);
        foreach (var kv in sortedParams)
        {
            sb.Append(kv.Key);
            sb.Append(kv.Value);
        }

        using var hmac = new System.Security.Cryptography.HMACSHA1(
            System.Text.Encoding.UTF8.GetBytes(_authToken));
        var hash = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToBase64String(hash);
    }

    /// <summary>Build a form-encoded POST to /sms/inbound with a valid signature.</summary>
    public HttpRequestMessage BuildRequest(
        string from,
        string to,
        string body,
        string messageSid,
        bool useValidSignature = true)
    {
        var postParams = new Dictionary<string, string>
        {
            ["From"] = from,
            ["To"] = to,
            ["Body"] = body,
            ["MessageSid"] = messageSid,
        };

        var url = "http://localhost/sms/inbound";
        var signature = useValidSignature
            ? ComputeSignature(url, postParams)
            : "invalid-signature";

        var request = new HttpRequestMessage(HttpMethod.Post, "/sms/inbound")
        {
            Content = new FormUrlEncodedContent(postParams),
        };
        request.Headers.Add("X-Twilio-Signature", signature);
        return request;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            _connection.Close();
            _connection.Dispose();
        }
    }
}

// ───────────────────────────────────────────────────────────────────────────
// Tests
// ───────────────────────────────────────────────────────────────────────────
[Collection(WebHostCollection.Name)]
public sealed class SmsWebhookTests : IAsyncLifetime
{
    private readonly SmsWebhookFactory _factory = new SmsWebhookFactory();

    public async Task InitializeAsync() => await _factory.SeedAsync();
    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private AppDbContext CreateDbContext()
    {
        var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<AppDbContext>();
    }

    [Fact]
    public async Task RejectsNonFormBodyWithBadRequest()
    {
        var client = _factory.CreateClient();

        var response = await client.PostAsync("/sms/inbound", content: null);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RejectsMissingSignatureWithForbidden()
    {
        var client = _factory.CreateClient();
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["From"] = _factory.PartyAPhone,
            ["To"] = _factory.TwilioNumber,
            ["Body"] = "Hello",
            ["MessageSid"] = "SM_no_sig_test",
        });

        var response = await client.PostAsync("/sms/inbound", form);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task RejectsBadSignature()
    {
        var client = _factory.CreateClient();
        var request = _factory.BuildRequest(
            from: _factory.PartyAPhone,
            to: _factory.TwilioNumber,
            body: "Hello",
            messageSid: "SM_bad_sig_test",
            useValidSignature: false);

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        await using var db = CreateDbContext();
        var count = await db.Messages.CountAsync();
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task UnknownSenderNotRelayed()
    {
        var client = _factory.CreateClient();
        var request = _factory.BuildRequest(
            from: _factory.UnknownPhone,
            to: _factory.TwilioNumber,
            body: "Who am I?",
            messageSid: "SM_unknown_sender");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // No relay job enqueued
        Assert.Empty(_factory.Queue.Jobs);

        // Exactly one audit entry for inbound.unrecognized
        await using var db = CreateDbContext();
        var auditEntries = await db.AuditEntries
            .Where(e => e.EventType == "inbound.unrecognized")
            .ToListAsync();
        Assert.Single(auditEntries);
        Assert.Equal(_factory.CaseId, auditEntries[0].CaseId);
    }

    [Fact]
    public async Task ValidInboundPersistsAndEnqueues()
    {
        var client = _factory.CreateClient();
        var request = _factory.BuildRequest(
            from: _factory.PartyAPhone,
            to: _factory.TwilioNumber,
            body: "Hello from A",
            messageSid: "SM_valid_inbound_01");

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        await using var db = CreateDbContext();
        var message = await db.Messages
            .Where(m => m.ProviderMessageSid == "SM_valid_inbound_01")
            .SingleOrDefaultAsync();
        Assert.NotNull(message);
        Assert.Equal(_factory.CaseId, message.CaseId);
        Assert.Equal(Authorship.User, message.Authorship);
        Assert.Equal(DeliveryState.Received, message.DeliveryState);

        Assert.Single(_factory.Queue.Jobs);
        Assert.Equal(message.Id, _factory.Queue.Jobs[0].MessageId);
    }

    [Fact]
    public async Task DuplicateSidProcessedOnce()
    {
        var client = _factory.CreateClient();
        const string sid = "SM_duplicate_test_01";

        var req1 = _factory.BuildRequest(
            from: _factory.PartyBPhone,
            to: _factory.TwilioNumber,
            body: "First send",
            messageSid: sid);

        var req2 = _factory.BuildRequest(
            from: _factory.PartyBPhone,
            to: _factory.TwilioNumber,
            body: "First send",
            messageSid: sid);

        var r1 = await client.SendAsync(req1);
        var r2 = await client.SendAsync(req2);

        Assert.Equal(HttpStatusCode.OK, r1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, r2.StatusCode);

        await using var db = CreateDbContext();
        var count = await db.Messages
            .Where(m => m.ProviderMessageSid == sid)
            .CountAsync();
        Assert.Equal(1, count);

        Assert.Single(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task HelpIsNotRelayed()
    {
        var sms = _factory.Sms;
        var client = _factory.CreateClient();
        var response = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "HELP", "SM_help_01"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(_factory.Queue.Jobs);
        var sent = Assert.Single(sms.Sent);
        Assert.Equal(_factory.PartyAPhone, sent.To);
        Assert.Equal(_factory.TwilioNumber, sent.From);
        Assert.Equal(CourtModerator.Api.Worker.SmsCopy.HelpMenu, sent.Body);

        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "command.help").ToListAsync());
    }

    [Fact]
    public async Task StopIsAuditedNotRelayed()
    {
        var client = _factory.CreateClient();
        await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "STOP", "SM_stop_01"));

        Assert.Empty(_factory.Queue.Jobs);
        Assert.Empty(_factory.Sms.Sent);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "command.stop").ToListAsync());
    }

    private async Task<Guid> SeedPendingAsync()
    {
        Guid pendingId;
        await using (var db = CreateDbContext())
        {
            var parties = await db.Parties.Where(p => p.CaseId == _factory.CaseId).ToListAsync();
            var a = parties.Single(p => p.PhoneE164 == _factory.PartyAPhone);
            var b = parties.Single(p => p.PhoneE164 == _factory.PartyBPhone);
            pendingId = Guid.NewGuid();
            db.Messages.Add(new Message
            {
                Id = pendingId,
                CaseId = _factory.CaseId,
                FromPartyId = a.Id,
                ToPartyId = b.Id,
                OriginalText = "heated",
                Authorship = Authorship.User,
                Tier = MessageTier.Heated,
                DeliveryState = DeliveryState.PendingRephrase,
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
            db.ModerationDecisions.Add(new ModerationDecision
            {
                Id = Guid.NewGuid(),
                MessageId = pendingId,
                Tier = MessageTier.Heated,
                Relevant = true,
                Rationale = "r",
                SuggestedRewrite = "calmer",
                ModelId = "m",
                RawJson = "{}",
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        return pendingId;
    }

    [Fact]
    public async Task ReplyToPendingEnqueuesRephraseJob()
    {
        var pendingId = await SeedPendingAsync();

        var client = _factory.CreateClient();
        var response = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "2", "SM_reply_01"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db2 = CreateDbContext();
        Assert.Equal(1, await db2.Messages.CountAsync());
        var job = Assert.Single(_factory.Queue.Jobs);
        Assert.Equal(pendingId, job.MessageId);
        Assert.Equal("2", job.RephraseReply);
        Assert.Single(await db2.AuditEntries.Where(e => e.EventType == "rephrase.reply").ToListAsync());
    }

    [Fact]
    public async Task HelpRetryIsDeduplicated()
    {
        var client = _factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            var r = await client.SendAsync(_factory.BuildRequest(
                _factory.PartyAPhone, _factory.TwilioNumber, "HELP", "SM_help_retry"));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        Assert.Single(_factory.Sms.Sent);
        await using var db = CreateDbContext();
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "command.help").ToListAsync());
    }

    [Fact]
    public async Task RephraseReplyRetryIsDeduplicated()
    {
        await SeedPendingAsync();
        var client = _factory.CreateClient();
        for (var i = 0; i < 2; i++)
        {
            var r = await client.SendAsync(_factory.BuildRequest(
                _factory.PartyAPhone, _factory.TwilioNumber, "2", "SM_reply_retry"));
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        Assert.Single(_factory.Queue.Jobs);
        await using var db = CreateDbContext();
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "rephrase.reply").ToListAsync());
    }

    [Fact]
    public async Task HelpSendFailureStillReturnsOk()
    {
        _factory.Sms.ThrowOnSend = new InvalidOperationException("boom");
        var client = _factory.CreateClient();
        var r = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "HELP", "SM_help_fail"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await using var db = CreateDbContext();
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "command.help").ToListAsync());
    }

    [Fact]
    public async Task NonConflictSaveFailurePropagatesAndLeavesNoSideEffects()
    {
        var client = _factory.CreateClient();
        _factory.FailingSave.Armed = true;
        var failed = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "HELP", "SM_help_transient"));
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        _factory.FailingSave.Armed = false;

        Assert.Empty(_factory.Sms.Sent);
        await using var db = CreateDbContext();
        Assert.Empty(await db.AuditEntries.Where(e => e.EventType == "command.help").ToListAsync());

        // A genuine retry afterwards is processed normally.
        var r = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "HELP", "SM_help_transient"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Single(_factory.Sms.Sent);
    }

    [Fact]
    public async Task EmptyAuthTokenRejectsEvenCorrectlySignedRequests()
    {
        // An empty key makes HMAC signatures trivially forgeable; never validate with it.
        using var factory = new SmsWebhookFactory(authToken: string.Empty);
        await factory.SeedAsync();
        var client = factory.CreateClient();

        var response = await client.SendAsync(factory.BuildRequest(
            factory.PartyAPhone, factory.TwilioNumber, "forged", "SM_forged_01"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Empty(factory.Queue.Jobs);
    }

    [Fact]
    public async Task NewTextWhilePendingIsModeratedAsANewMessage()
    {
        var pendingId = await SeedPendingAsync();
        var client = _factory.CreateClient();

        var response = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "we're at the ER with Sam", "SM_er_01"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var db = CreateDbContext();
        var created = await db.Messages.SingleAsync(m => m.ProviderMessageSid == "SM_er_01");
        Assert.Equal("we're at the ER with Sam", created.OriginalText);
        Assert.Equal(DeliveryState.Received, created.DeliveryState);

        var job = Assert.Single(_factory.Queue.Jobs);
        Assert.Equal(created.Id, job.MessageId);
        Assert.Null(job.RephraseReply);

        // The pending offer is abandoned, so a later "2" cannot resurrect it.
        var pending = await db.Messages.SingleAsync(m => m.Id == pendingId);
        Assert.NotNull(pending.RephraseResolvedAt);
        Assert.Empty(await db.AuditEntries.Where(e => e.EventType == "rephrase.reply").ToListAsync());
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "rephrase.abandoned").ToListAsync());
    }

    [Theory]
    [InlineData("STOPALL")]
    [InlineData("UNSUBSCRIBE")]
    [InlineData("cancel")]
    [InlineData("End")]
    [InlineData("QUIT")]
    [InlineData("START")]
    [InlineData("UNSTOP")]
    public async Task OptOutKeywordsAreAuditedNeverRelayed(string keyword)
    {
        var client = _factory.CreateClient();
        var r = await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, keyword, $"SM_kw_{keyword}"));

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Empty(_factory.Sms.Sent);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        var expected = "command." + keyword.Trim().ToLowerInvariant();
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == expected).ToListAsync());
    }

    [Fact]
    public async Task InfoSendsHelpMenu()
    {
        var client = _factory.CreateClient();
        await client.SendAsync(_factory.BuildRequest(
            _factory.PartyAPhone, _factory.TwilioNumber, "info", "SM_info_01"));

        Assert.Empty(_factory.Queue.Jobs);
        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(_factory.PartyAPhone, sent.To);
        Assert.Equal(CourtModerator.Api.Worker.SmsCopy.HelpMenu, sent.Body);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Single(await db.AuditEntries.Where(e => e.EventType == "command.info").ToListAsync());
    }
}
