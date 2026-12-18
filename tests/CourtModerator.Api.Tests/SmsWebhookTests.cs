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
using CourtModerator.Api.Worker;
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
    public CourtModerator.Api.Tests.Fakes.CommandHookInterceptor CommandHook { get; } = new();
    public CourtModerator.Api.Tests.Fakes.SavingHookInterceptor SavingHook { get; } = new();
    public CourtModerator.Api.Tests.Fakes.FakeSmsSender Sms { get; } = new();

    // Seeded data, set during ConfigureWebHost
    public Guid CaseId { get; private set; }
    public string TwilioNumber { get; } = "+15550001000";
    public string PartyAPhone { get; } = "+15550001111";
    public string PartyBPhone { get; } = "+15550002222";
    public string UnknownPhone { get; } = "+15550009999";
    public string PartyCPhone { get; } = "+15550003333";
    public Guid UserAId { get; private set; }
    public Guid UserBId { get; private set; }
    public Guid UserCId { get; private set; }
    public Guid SecondCaseId { get; private set; }
    public const string FirstShortId = "1006";
    public const string SecondShortId = "2007";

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
                .AddInterceptors(FailingSave, SavingHook, CommandHook)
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
            var workers = services.Where(d => (d.ImplementationType == typeof(CourtModerator.Api.Worker.ModerationWorker) || d.ImplementationType == typeof(CourtModerator.Api.Facts.FactWorker))).ToList();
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

        UserAId = Guid.NewGuid();
        UserBId = Guid.NewGuid();
        db.Users.Add(new User { Id = UserAId, PhoneE164 = PartyAPhone, DisplayName = "Party A", CreatedAt = DateTimeOffset.UtcNow });
        db.Users.Add(new User { Id = UserBId, PhoneE164 = PartyBPhone, DisplayName = "Party B", CreatedAt = DateTimeOffset.UtcNow });

        var caseEntity = new Case
        {
            Id = caseId,
            CreatedAt = DateTimeOffset.UtcNow,
            ShortId = FirstShortId,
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
            UserId = UserAId,
        });

        db.Parties.Add(new Party
        {
            Id = Guid.NewGuid(),
            CaseId = caseId,
            DisplayName = "Party B",
            PhoneE164 = PartyBPhone,
            Role = PartyRole.Invitee,
            UserId = UserBId,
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
    /// Gives Party A a second Active case with a third user, "Party C". Call after <see cref="SeedAsync"/>.
    /// From A's side the options are then "Party B" (case 1006) and "Party C" (case 2007).
    /// </summary>
    public async Task SeedMultiCaseAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        UserCId = Guid.NewGuid();
        db.Users.Add(new User { Id = UserCId, PhoneE164 = PartyCPhone, DisplayName = "Party C", CreatedAt = DateTimeOffset.UtcNow });

        SecondCaseId = Guid.NewGuid();
        db.Cases.Add(new Case
        {
            Id = SecondCaseId,
            CreatedAt = DateTimeOffset.UtcNow,
            ShortId = SecondShortId,
            Status = CaseStatus.Active,
        });
        db.Parties.Add(new Party
        {
            Id = Guid.NewGuid(),
            CaseId = SecondCaseId,
            DisplayName = "Party A",
            PhoneE164 = PartyAPhone,
            Role = PartyRole.Inviter,
            UserId = UserAId,
        });
        db.Parties.Add(new Party
        {
            Id = Guid.NewGuid(),
            CaseId = SecondCaseId,
            DisplayName = "Party C",
            PhoneE164 = PartyCPhone,
            Role = PartyRole.Invitee,
            UserId = UserCId,
        });
        db.CaseNumbers.Add(new CaseNumber
        {
            Id = Guid.NewGuid(),
            CaseId = SecondCaseId,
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

        // Shared number: an unknown sender belongs to no case, so nothing goes on a case floor.
        // They get the unknown-sender reply from the number they texted.
        await using var db = CreateDbContext();
        Assert.Empty(await db.AuditEntries.ToListAsync());
        Assert.Equal(0, await db.Messages.CountAsync());
        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(_factory.UnknownPhone, sent.To);
        Assert.Equal(_factory.TwilioNumber, sent.From);
        Assert.Equal(SmsCopy.UnknownSender, sent.Body);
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
        var abandoned = Assert.Single(await db.AuditEntries.Where(e => e.EventType == "rephrase.abandoned").ToListAsync());
        // Same case: the superseding message is referenced, as before.
        using var payload = System.Text.Json.JsonDocument.Parse(abandoned.PayloadJson);
        Assert.Equal(created.Id, payload.RootElement.GetProperty("supersededByMessageId").GetGuid());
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

    // ─────────────────────────────────────────────────────────────────────
    // Shared-number routing
    // ─────────────────────────────────────────────────────────────────────

    private static readonly string WhichPersonAB =
        "Do you mean to send this message to 1) Party B or 2) Party C? Reply with the number or name.";

    private async Task<HttpResponseMessage> TextAsync(string from, string body, string sid)
    {
        var client = _factory.CreateClient();
        var r = await client.SendAsync(_factory.BuildRequest(from, _factory.TwilioNumber, body, sid));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return r;
    }

    private Task<HttpResponseMessage> FromAAsync(string body, string sid) => TextAsync(_factory.PartyAPhone, body, sid);

    private async Task<List<PendingRouting>> RoutingsAsync()
    {
        await using var db = CreateDbContext();
        return (await db.PendingRoutings.ToListAsync()).OrderBy(p => p.ReceivedAt).ToList();
    }

    private async Task<List<string>> RoutingEventsAsync()
    {
        await using var db = CreateDbContext();
        return (await db.RoutingLog.OrderBy(r => r.Id).ToListAsync()).Select(r => r.EventType).ToList();
    }

    [Fact]
    public async Task MultiCaseTextWithoutPrefixAsksAndHolds()
    {
        await _factory.SeedMultiCaseAsync();

        await FromAAsync("running late", "SM_ask_01");

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(_factory.PartyAPhone, sent.To);
        Assert.Equal(_factory.TwilioNumber, sent.From);
        Assert.Equal(WhichPersonAB, sent.Body);
        Assert.Empty(_factory.Queue.Jobs);

        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        var held = Assert.Single(await db.PendingRoutings.ToListAsync());
        Assert.Null(held.ResolvedAt);
        Assert.Equal("running late", held.Body);
        Assert.Equal("SM_ask_01", held.MessageSid);
        Assert.Equal(_factory.UserAId, held.UserId);
        Assert.Equal(TimeSpan.FromMinutes(30), held.ExpiresAt - held.ReceivedAt);
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_ask_01" && p.CaseId == Guid.Empty));
        // Pre-routing events stay off the case floors.
        Assert.Empty(await db.AuditEntries.ToListAsync());
        Assert.Equal(["routing.asked"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task AskRetryDoesNotAskTwice()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_ask_retry");
        await FromAAsync("running late", "SM_ask_retry");

        Assert.Single(_factory.Sms.Sent);
        Assert.Single(await RoutingsAsync());
    }

    [Fact]
    public async Task AnswerByNumberRoutesHeldText()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_held_01");

        await FromAAsync("2", "SM_answer_01");

        await using var db = CreateDbContext();
        var message = await db.Messages.Include(m => m.ToParty).SingleAsync();
        Assert.Equal(_factory.SecondCaseId, message.CaseId);
        Assert.Equal(_factory.PartyCPhone, message.ToParty!.PhoneE164);
        Assert.Equal("running late", message.OriginalText);
        Assert.Equal("question", message.RoutedBy);
        Assert.Equal("SM_held_01", message.ProviderMessageSid);

        var held = Assert.Single(await RoutingsAsync());
        Assert.Equal("routed", held.Resolution);
        Assert.Equal(_factory.SecondCaseId, held.RoutedCaseId);
        Assert.Equal(held.ReceivedAt, message.CreatedAt);
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_answer_01" && p.CaseId == _factory.SecondCaseId));

        var job = Assert.Single(_factory.Queue.Jobs);
        Assert.Equal(message.Id, job.MessageId);
        Assert.Equal(["routing.asked", "routing.answered"], await RoutingEventsAsync());
        Assert.Single(_factory.Sms.Sent); // only the question; no extra notice
    }

    [Fact]
    public async Task AnswerByNameRoutesHeldText()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("pickup at 5", "SM_held_02");

        await FromAAsync("party b", "SM_answer_02");

        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.CaseId, message.CaseId);
        Assert.Equal("pickup at 5", message.OriginalText);
        Assert.Equal("question", message.RoutedBy);
        Assert.Single(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task AnswerByCaseIdRoutesHeldText()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("pickup at 5", "SM_held_03");

        await FromAAsync("#2007", "SM_answer_03");

        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.SecondCaseId, message.CaseId);
        Assert.Single(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task AnswerNumberingUsesTheStoredQuestionOrder()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("pickup at 5", "SM_held_order");

        // Reverse the stored order: the question that was "shown" listed case 2007 first.
        await using (var db = CreateDbContext())
        {
            var held = await db.PendingRoutings.SingleAsync();
            held.OptionCaseIdsJson = System.Text.Json.JsonSerializer.Serialize(new[] { _factory.SecondCaseId, _factory.CaseId });
            await db.SaveChangesAsync();
        }

        await FromAAsync("1", "SM_answer_order");

        await using var db2 = CreateDbContext();
        Assert.Equal(_factory.SecondCaseId, (await db2.Messages.SingleAsync()).CaseId);
    }

    [Fact]
    public async Task ShortTypoReasksOnce()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_typo_held");

        await FromAAsync("Alcie", "SM_typo_1");
        Assert.Equal([WhichPersonAB, WhichPersonAB], _factory.Sms.Sent.Select(s => s.Body));
        var first = Assert.Single(await RoutingsAsync());
        Assert.True(first.Reasked);
        Assert.Null(first.ResolvedAt);

        await FromAAsync("Alcei", "SM_typo_2");
        Assert.Equal(
            [WhichPersonAB, WhichPersonAB, SmsCopy.RoutingAbandoned, WhichPersonAB],
            _factory.Sms.Sent.Select(s => s.Body));

        var routings = await RoutingsAsync();
        Assert.Equal(2, routings.Count);
        Assert.Equal("abandoned", routings[0].Resolution);
        Assert.Null(routings[1].ResolvedAt);
        Assert.Equal("Alcei", routings[1].Body);
        Assert.False(routings[1].Reasked);
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Equal(
            ["routing.asked", "routing.reasked", "routing.abandoned", "routing.asked"],
            await RoutingEventsAsync());
    }

    [Fact]
    public async Task LongReplyAbandonsAndIsANewMessage()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_long_held");

        await FromAAsync("Party C: actually I'm on time today", "SM_long_new");

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingAbandoned], _factory.Sms.Sent.Select(s => s.Body));
        var held = Assert.Single(await RoutingsAsync());
        Assert.Equal("abandoned", held.Resolution);

        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.SecondCaseId, message.CaseId);
        Assert.Equal("actually I'm on time today", message.OriginalText);
        Assert.Equal("name", message.RoutedBy);
        Assert.Equal("SM_long_new", message.ProviderMessageSid);
        Assert.Single(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task AskingAbandonsAnOpenRephraseOffer()
    {
        await _factory.SeedMultiCaseAsync();
        var pendingId = await SeedPendingAsync();

        await FromAAsync("we need to talk about Friday", "SM_ask_rephrase");

        Assert.Equal([WhichPersonAB], _factory.Sms.Sent.Select(s => s.Body));
        await using var db = CreateDbContext();
        var offer = await db.Messages.SingleAsync(m => m.Id == pendingId);
        Assert.NotNull(offer.RephraseResolvedAt);
        var abandoned = Assert.Single(await db.AuditEntries.Where(e => e.EventType == "rephrase.abandoned").ToListAsync());
        Assert.Equal(_factory.CaseId, abandoned.CaseId);
        // The held text is not in any case yet: nothing about it goes on the offer's case floor.
        AssertPayloadIsOnly(abandoned, pendingId);
        Assert.Single(await RoutingsAsync());
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task KeywordWhileQuestionOpenLeavesQuestionOpen()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_kw_held");

        await FromAAsync("HELP", "SM_kw_help");

        Assert.Equal(
            [WhichPersonAB, SmsCopy.HelpMenu + SmsCopy.HelpMultiCaseSuffix],
            _factory.Sms.Sent.Select(s => s.Body));
        var held = Assert.Single(await RoutingsAsync());
        Assert.Null(held.ResolvedAt);
        Assert.False(held.Reasked);

        // Two active cases: the command is logged per user, not on a case floor.
        await using var db = CreateDbContext();
        Assert.Empty(await db.AuditEntries.ToListAsync());
        Assert.Equal(["routing.asked", "command.help"], await RoutingEventsAsync());

        // The question still works afterwards.
        await FromAAsync("1", "SM_kw_answer");
        await using var db2 = CreateDbContext();
        Assert.Equal(_factory.CaseId, (await db2.Messages.SingleAsync()).CaseId);
    }

    [Fact]
    public async Task StopWhileQuestionOpenLeavesQuestionOpen()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_stop_held");

        await FromAAsync("STOP", "SM_stop_kw");

        Assert.Single(_factory.Sms.Sent);
        var held = Assert.Single(await RoutingsAsync());
        Assert.Null(held.ResolvedAt);
        Assert.False(held.Reasked);
        Assert.Equal(["routing.asked", "command.stop"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task ExpiredQuestionIsReportedOnNextText()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_exp_held");
        await using (var db = CreateDbContext())
        {
            var held = await db.PendingRoutings.SingleAsync();
            held.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await FromAAsync("hi", "SM_exp_next");

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingExpired, WhichPersonAB], _factory.Sms.Sent.Select(s => s.Body));
        var routings = await RoutingsAsync();
        Assert.Equal(2, routings.Count);
        Assert.Equal("expired", routings[0].Resolution);
        Assert.Equal("hi", routings[1].Body);
        Assert.Null(routings[1].ResolvedAt);
        Assert.Equal(["routing.asked", "routing.expired", "routing.asked"], await RoutingEventsAsync());
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task QuestionWhoseCasesClosedIsExpired()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_closed_held");
        await using (var db = CreateDbContext())
        {
            foreach (var c in await db.Cases.ToListAsync()) c.Status = CaseStatus.Closed;
            await db.SaveChangesAsync();
        }

        await FromAAsync("1", "SM_closed_answer");

        // "1" answers the expired question; it is dropped, not handled as a new text.
        Assert.Equal([WhichPersonAB, SmsCopy.RoutingExpired], _factory.Sms.Sent.Select(s => s.Body));
        Assert.Equal("expired", Assert.Single(await RoutingsAsync()).Resolution);
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Equal(["routing.asked", "routing.expired", "routing.late-answer"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task RetriedAnswerSidRoutesOnce()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_retry_held");

        await FromAAsync("2", "SM_retry_answer");
        await FromAAsync("2", "SM_retry_answer");
        // A retry of the held text itself is also a no-op.
        await FromAAsync("running late", "SM_retry_held");

        await using var db = CreateDbContext();
        Assert.Equal(1, await db.Messages.CountAsync());
        Assert.Single(_factory.Queue.Jobs);
        Assert.Single(_factory.Sms.Sent);
        Assert.Single(await RoutingsAsync());
    }

    [Fact]
    public async Task CaseIdPrefixRoutesDirectly()
    {
        await _factory.SeedMultiCaseAsync();

        await FromAAsync("#2007 running late", "SM_prefix_01");

        Assert.Empty(_factory.Sms.Sent);
        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.SecondCaseId, message.CaseId);
        Assert.Equal("running late", message.OriginalText);
        Assert.Equal("case-id", message.RoutedBy);
        Assert.Equal("SM_prefix_01", message.ProviderMessageSid);
        Assert.Single(_factory.Queue.Jobs);
        Assert.Empty(await RoutingsAsync());
    }

    [Fact]
    public async Task EmptyAfterPrefixIsNotSent()
    {
        await _factory.SeedMultiCaseAsync();

        await FromAAsync("#2007", "SM_prefix_empty");

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(SmsCopy.EmptyAfterPrefix("Party C"), sent.Body);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Empty(await db.AuditEntries.ToListAsync());
        Assert.Equal(["routing.empty-after-prefix"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task SingleCaseTextRoutesAsOnlyCase()
    {
        await FromAAsync("hello", "SM_only_case");

        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.CaseId, message.CaseId);
        Assert.Equal("only-case", message.RoutedBy);
    }

    private async Task<string> SeedUserAsync(string phone, string name, CaseStatus? soleCaseStatus)
    {
        await using var db = CreateDbContext();
        var user = new User { Id = Guid.NewGuid(), PhoneE164 = phone, DisplayName = name, CreatedAt = DateTimeOffset.UtcNow };
        db.Users.Add(user);
        if (soleCaseStatus is { } status)
        {
            var caseId = Guid.NewGuid();
            db.Cases.Add(new Case { Id = caseId, CreatedAt = DateTimeOffset.UtcNow, ShortId = "3008", Status = status });
            db.Parties.Add(new Party { Id = Guid.NewGuid(), CaseId = caseId, DisplayName = name, PhoneE164 = phone, Role = PartyRole.Inviter, UserId = user.Id });
            db.Parties.Add(new Party { Id = Guid.NewGuid(), CaseId = caseId, DisplayName = "Party E", PhoneE164 = string.Empty, Role = PartyRole.Invitee });
        }
        await db.SaveChangesAsync();
        return phone;
    }

    [Fact]
    public async Task OnlyPendingCaseGetsNotJoinedYet()
    {
        var phone = await SeedUserAsync("+15550004444", "Party D", CaseStatus.Pending);

        await TextAsync(phone, "hello?", "SM_pending_01");

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(phone, sent.To);
        Assert.Equal(_factory.TwilioNumber, sent.From);
        Assert.Equal(SmsCopy.NotJoinedYet("Party E"), sent.Body);
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Empty(await db.AuditEntries.ToListAsync());
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_pending_01" && p.CaseId == Guid.Empty));
        Assert.Equal(["routing.only-pending"], await RoutingEventsAsync());
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task NoCaseGetsNoOpenCase()
    {
        var phone = await SeedUserAsync("+15550005555", "Party F", soleCaseStatus: null);

        await TextAsync(phone, "hello?", "SM_nocase_01");
        await TextAsync(phone, "hello?", "SM_nocase_01"); // retry: no second notice

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(SmsCopy.NoOpenCase, sent.Body);
        Assert.Equal(["routing.no-open-case"], await RoutingEventsAsync());
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task UnknownPhoneGetsOneReplyPerDay()
    {
        await TextAsync(_factory.UnknownPhone, "hi", "SM_unknown_1");
        await TextAsync(_factory.UnknownPhone, "hello?", "SM_unknown_2");

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(SmsCopy.UnknownSender, sent.Body);
        Assert.Equal(_factory.UnknownPhone, sent.To);

        await using (var db = CreateDbContext())
        {
            Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_unknown_2" && p.CaseId == Guid.Empty));
            var reply = await db.UnknownSenderReplies.SingleAsync();
            reply.LastRepliedAt = DateTimeOffset.UtcNow.AddHours(-25);
            await db.SaveChangesAsync();
        }

        await TextAsync(_factory.UnknownPhone, "anyone?", "SM_unknown_3");
        Assert.Equal(2, _factory.Sms.Sent.Count);
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task UnknownPhoneStopGetsNoReply()
    {
        await TextAsync(_factory.UnknownPhone, "STOP", "SM_unknown_stop");

        Assert.Empty(_factory.Sms.Sent);
        Assert.Empty(_factory.Queue.Jobs);
        await using var db = CreateDbContext();
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_unknown_stop" && p.CaseId == Guid.Empty));
        Assert.Empty(await db.UnknownSenderReplies.ToListAsync());
    }

    [Fact]
    public async Task SingleCaseHelpHasNoMultiCaseSuffixAndIsOnTheFloor()
    {
        await FromAAsync("HELP", "SM_help_single");
        Assert.Equal(SmsCopy.HelpMenu, Assert.Single(_factory.Sms.Sent).Body);
        Assert.Empty(await RoutingEventsAsync());
    }

    [Fact]
    public async Task ShortPrefixedTextWhileQuestionOpenIsANewMessage()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_pfx_held");

        await FromAAsync("#2007 ok", "SM_pfx_new");

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingAbandoned], _factory.Sms.Sent.Select(s => s.Body));
        Assert.Equal("abandoned", Assert.Single(await RoutingsAsync()).Resolution);
        await using var db = CreateDbContext();
        var message = await db.Messages.SingleAsync();
        Assert.Equal(_factory.SecondCaseId, message.CaseId);
        Assert.Equal("ok", message.OriginalText);
        Assert.Single(_factory.Queue.Jobs);
    }

    /// <summary>A cross-case or held-text supersession leaves only the offer's id and a reason.</summary>
    private static void AssertPayloadIsOnly(AuditEntry abandoned, Guid offerId)
    {
        using var payload = System.Text.Json.JsonDocument.Parse(abandoned.PayloadJson);
        var props = payload.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n).ToList();
        Assert.Equal(["messageId", "reason"], props);
        Assert.Equal(offerId, payload.RootElement.GetProperty("messageId").GetGuid());
        Assert.Equal("newer-text", payload.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task CrossCaseTextAbandonsOfferWithoutForeignIds()
    {
        await _factory.SeedMultiCaseAsync();
        var pendingId = await SeedPendingAsync(); // offer in case 1006

        await FromAAsync("#2007 running late", "SM_cross_case");

        await using var db = CreateDbContext();
        var routed = await db.Messages.SingleAsync(m => m.ProviderMessageSid == "SM_cross_case");
        Assert.Equal(_factory.SecondCaseId, routed.CaseId);
        var abandoned = Assert.Single(await db.AuditEntries.Where(e => e.EventType == "rephrase.abandoned").ToListAsync());
        Assert.Equal(_factory.CaseId, abandoned.CaseId);
        AssertPayloadIsOnly(abandoned, pendingId);
        Assert.DoesNotContain("SM_cross_case", abandoned.PayloadJson);
        Assert.DoesNotContain(routed.Id.ToString(), abandoned.PayloadJson);
    }

    [Fact]
    public async Task QuestionWithOneCaseClosedDoesNotRenumber()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_renum_held");
        await using (var db = CreateDbContext())
        {
            (await db.Cases.SingleAsync(c => c.Id == _factory.CaseId)).Status = CaseStatus.Closed;
            await db.SaveChangesAsync();
        }

        // "1" meant Party B (now closed); it must not become Party C.
        await FromAAsync("1", "SM_renum_answer");

        await using var db2 = CreateDbContext();
        Assert.Equal(0, await db2.Messages.CountAsync());
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Equal("expired", Assert.Single(await RoutingsAsync()).Resolution);
        Assert.Equal([WhichPersonAB, SmsCopy.RoutingExpired], _factory.Sms.Sent.Select(s => s.Body));
    }

    [Fact]
    public async Task LateAnswerAfterTimeoutIsNotRelayed()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_late_held");
        await using (var db = CreateDbContext())
        {
            (await db.PendingRoutings.SingleAsync()).ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await FromAAsync("Party C", "SM_late_answer");
        await FromAAsync("Party C", "SM_late_answer"); // retry is a no-op

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingExpired], _factory.Sms.Sent.Select(s => s.Body));
        await using var db2 = CreateDbContext();
        Assert.Equal(0, await db2.Messages.CountAsync());
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Single(await RoutingsAsync());
    }

    [Fact]
    public async Task MultiWordShortReplyIsANewMessage()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_multi_held");

        await FromAAsync("be there at 5", "SM_multi_new");

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingAbandoned, WhichPersonAB], _factory.Sms.Sent.Select(s => s.Body));
        var routings = await RoutingsAsync();
        Assert.Equal(2, routings.Count);
        Assert.Equal("abandoned", routings[0].Resolution);
        Assert.Equal("be there at 5", routings[1].Body);
        Assert.Null(routings[1].ResolvedAt);
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task OptOutWithExpiredQuestionExpiresSilently()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_optout_held");
        await using (var db = CreateDbContext())
        {
            (await db.PendingRoutings.SingleAsync()).ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        await FromAAsync("STOP", "SM_optout_stop");

        Assert.Equal([WhichPersonAB], _factory.Sms.Sent.Select(s => s.Body));
        Assert.Equal("expired", Assert.Single(await RoutingsAsync()).Resolution);
        Assert.Equal(["routing.asked", "routing.expired", "command.stop"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task AfterAnOfferSupersedesTheQuestionOneIsARephraseReply()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_r5_held");
        var pendingId = await SeedPendingAsync(); // the worker created an offer after the question

        // What the worker does before sending the offer (ruling R5).
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await OpenRoutingQuestion.AbandonForRephraseOfferAsync(
                db, _factory.Sms, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                _factory.UserAId, _factory.TwilioNumber, _factory.PartyAPhone, CancellationToken.None);
        }

        await FromAAsync("1", "SM_r5_reply");

        Assert.Equal([WhichPersonAB, SmsCopy.RoutingAbandoned], _factory.Sms.Sent.Select(s => s.Body));
        Assert.Equal("abandoned", Assert.Single(await RoutingsAsync()).Resolution);
        var job = Assert.Single(_factory.Queue.Jobs);
        Assert.Equal(pendingId, job.MessageId);
        Assert.Equal("1", job.RephraseReply);
        await using var db2 = CreateDbContext();
        Assert.Equal(1, await db2.Messages.CountAsync()); // only the seeded offer; the held text was not routed
    }

    // ── JOIN by text ─────────────────────────────────────────────────────

    private async Task<string> SeedPendingCaseAsync(string shortId = "4821")
    {
        await using var db = CreateDbContext();
        var caseId = Guid.NewGuid();
        db.Cases.Add(new Case { Id = caseId, CreatedAt = DateTimeOffset.UtcNow, ShortId = shortId, Status = CaseStatus.Pending });
        db.Parties.Add(new Party { Id = Guid.NewGuid(), CaseId = caseId, DisplayName = "Party A", PhoneE164 = _factory.PartyAPhone, Role = PartyRole.Inviter, UserId = _factory.UserAId });
        db.Parties.Add(new Party { Id = Guid.NewGuid(), CaseId = caseId, DisplayName = "Dana", PhoneE164 = "", Role = PartyRole.Invitee });
        db.CaseNumbers.Add(new CaseNumber { Id = Guid.NewGuid(), CaseId = caseId, TwilioNumberE164 = _factory.TwilioNumber });
        db.JoinCodes.Add(new JoinCode { Code = "123456", CaseId = caseId, CreatedAt = DateTimeOffset.UtcNow, ExpiresAt = DateTimeOffset.UtcNow.AddDays(14) });
        await db.SaveChangesAsync();
        return "123456";
    }

    [Fact]
    public async Task JoinTextFromUnknownPhoneJoins()
    {
        var code = await SeedPendingCaseAsync();

        await TextAsync(_factory.UnknownPhone, $"join {code}", "SM_join_1");
        await TextAsync(_factory.UnknownPhone, $"join {code}", "SM_join_1"); // Twilio retry

        await using var db = CreateDbContext();
        var user = await db.Users.SingleAsync(u => u.PhoneE164 == _factory.UnknownPhone);
        Assert.Equal("Dana", user.DisplayName);
        var consent = await db.ConsentRecords.SingleAsync(c => c.UserId == user.Id);
        Assert.Equal("sms-join", consent.Method);
        Assert.Equal(CourtModerator.Api.Auth.ConsentText.Version, consent.ConsentTextVersion);
        var @case = await db.Cases.SingleAsync(c => c.ShortId == "4821");
        Assert.Equal(CaseStatus.Active, @case.Status);
        Assert.Contains(await db.Parties.Where(p => p.CaseId == @case.Id).ToListAsync(),
            p => p.UserId == user.Id && p.PhoneE164 == _factory.UnknownPhone);
        Assert.Equal(2, _factory.Sms.Sent.Count);
        Assert.Contains(_factory.Sms.Sent, s => s.To == _factory.UnknownPhone && s.Body == SmsCopy.OptInConfirmation);
        Assert.Contains(_factory.Sms.Sent, s => s.To == _factory.PartyAPhone && s.Body == SmsCopy.JoinedNotice("Dana", "4821"));
    }

    [Fact]
    public async Task InvalidJoinTextCreatesNoUser()
    {
        await TextAsync(_factory.UnknownPhone, "JOIN 999999", "SM_join_bad");

        await using var db = CreateDbContext();
        Assert.False(await db.Users.AnyAsync(u => u.PhoneE164 == _factory.UnknownPhone));
        Assert.Empty(await db.ConsentRecords.ToListAsync());
        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(SmsCopy.JoinInvalid, sent.Body);
        Assert.Equal(_factory.UnknownPhone, sent.To);
    }

    [Fact]
    public async Task InviterTextingOwnJoinCodeGetsInvalidReply()
    {
        var code = await SeedPendingCaseAsync();

        await FromAAsync($"JOIN {code}", "SM_join_self");

        var sent = Assert.Single(_factory.Sms.Sent);
        Assert.Equal(SmsCopy.JoinInvalid, sent.Body);
        await using var db = CreateDbContext();
        Assert.Equal(CaseStatus.Pending, (await db.Cases.SingleAsync(c => c.ShortId == "4821")).Status);
        Assert.Contains(await db.RoutingLog.ToListAsync(), e => e.EventType == "join.already-member");
        Assert.Empty(await db.ConsentRecords.ToListAsync());
    }

    [Fact]
    public async Task KnownUserJoiningByTextKeepsNameAndRecordsConsent()
    {
        var code = await SeedPendingCaseAsync();

        await TextAsync(_factory.PartyBPhone, $"JOIN {code}", "SM_join_known");

        await using var db = CreateDbContext();
        Assert.Equal("Party B", (await db.Users.SingleAsync(u => u.Id == _factory.UserBId)).DisplayName);
        Assert.Equal("sms-join", (await db.ConsentRecords.SingleAsync(c => c.UserId == _factory.UserBId)).Method);
        Assert.Equal(CaseStatus.Active, (await db.Cases.SingleAsync(c => c.ShortId == "4821")).Status);
        Assert.Empty(_factory.Queue.Jobs);
    }

    [Fact]
    public async Task SixthFailedJoinIsIgnored()
    {
        var code = await SeedPendingCaseAsync();
        for (var i = 0; i < 5; i++)
            await TextAsync(_factory.UnknownPhone, "JOIN 999999", $"SM_bad_{i}");
        Assert.Equal(5, _factory.Sms.Sent.Count(s => s.Body == SmsCopy.JoinInvalid));

        await TextAsync(_factory.UnknownPhone, $"JOIN {code}", "SM_bad_valid");

        Assert.Equal(5, _factory.Sms.Sent.Count);
        await using var db = CreateDbContext();
        Assert.Equal(CaseStatus.Pending, (await db.Cases.SingleAsync(c => c.ShortId == "4821")).Status);
        Assert.False(await db.Users.AnyAsync(u => u.PhoneE164 == _factory.UnknownPhone));
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_bad_valid"));
    }

    [Fact]
    public async Task FailedJoinsOlderThanADayDontCount()
    {
        var code = await SeedPendingCaseAsync();
        await using (var db = CreateDbContext())
        {
            for (var i = 0; i < 5; i++)
                db.JoinAttempts.Add(new JoinAttempt { PhoneE164 = _factory.UnknownPhone, At = DateTimeOffset.UtcNow.AddHours(-25), Succeeded = false });
            await db.SaveChangesAsync();
        }

        await TextAsync(_factory.UnknownPhone, $"JOIN {code}", "SM_old_fails");

        await using var db2 = CreateDbContext();
        Assert.Equal(CaseStatus.Active, (await db2.Cases.SingleAsync(c => c.ShortId == "4821")).Status);
    }

    // ── Races (simulated deterministically) ──────────────────────────────

    /// <summary>
    /// Another request resolves the question just before this request's next write to
    /// PendingRoutings, through the same connection and transaction.
    /// </summary>
    private void ResolveConcurrentlyBeforeNextRoutingUpdate(Guid pendingRoutingId, string resolution) =>
        ResolveConcurrently(sql => sql.Contains("UPDATE \"PendingRoutings\"", StringComparison.Ordinal), pendingRoutingId, resolution);

    /// <summary>
    /// Another request resolves (and commits) the question just before the answer path looks up
    /// the user's open rephrase offer, i.e. after the question was loaded and before the route is
    /// written. Running outside any transaction, the write is committed as a racing request's is.
    /// </summary>
    private void ResolveConcurrentlyBeforeOfferLookup(Guid pendingRoutingId, string resolution) =>
        ResolveConcurrently(
            sql => sql.Contains("FROM \"Messages\"", StringComparison.Ordinal) && sql.Contains("JOIN \"Parties\"", StringComparison.Ordinal),
            pendingRoutingId, resolution);

    private void ResolveConcurrently(Func<string, bool> before, Guid pendingRoutingId, string resolution)
    {
        _factory.CommandHook.Arm(before, async command =>
        {
            await using var race = command.Connection!.CreateCommand();
            race.Transaction = command.Transaction;
            race.CommandText = "UPDATE \"PendingRoutings\" SET \"ResolvedAt\" = $at, \"Resolution\" = $resolution WHERE \"Id\" = $id";
            race.Parameters.Add(new SqliteParameter("$at", DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFFzzz")));
            race.Parameters.Add(new SqliteParameter("$resolution", resolution));
            race.Parameters.Add(new SqliteParameter("$id", pendingRoutingId.ToString().ToUpperInvariant()));
            Assert.Equal(1, await race.ExecuteNonQueryAsync());
        });
    }

    [Fact]
    public async Task DuplicateOpenQuestionsTellTheSenderTheOlderTextWasNotSent()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("first text", "SM_dup_1");
        // A concurrent second text also asked, so two questions are open.
        await using (var db = CreateDbContext())
        {
            var first = await db.PendingRoutings.SingleAsync();
            db.PendingRoutings.Add(new PendingRouting
            {
                Id = Guid.NewGuid(), UserId = _factory.UserAId, Body = "second text", MessageSid = "SM_dup_2",
                FromE164 = _factory.PartyAPhone, ToE164 = _factory.TwilioNumber,
                ReceivedAt = first.ReceivedAt.AddSeconds(1), ExpiresAt = first.ExpiresAt.AddSeconds(1),
                OptionCaseIdsJson = first.OptionCaseIdsJson,
            });
            await db.SaveChangesAsync();
        }

        await FromAAsync("1", "SM_dup_answer");

        var abandoned = Assert.Single(_factory.Sms.Sent, s => s.Body == SmsCopy.RoutingAbandoned);
        Assert.Equal(_factory.PartyAPhone, abandoned.To);
        Assert.Equal(_factory.TwilioNumber, abandoned.From);
        var routings = await RoutingsAsync();
        Assert.Equal(["abandoned", "routed"], routings.Select(r => r.Resolution));
        await using var db2 = CreateDbContext();
        Assert.Equal("second text", (await db2.Messages.SingleAsync()).OriginalText);
        Assert.Equal(["routing.asked", "routing.abandoned", "routing.answered"], await RoutingEventsAsync());
    }

    [Fact]
    public async Task AnswerToAQuestionResolvedConcurrentlyIsNotRelayed()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_race_held");
        var held = Assert.Single(await RoutingsAsync());
        ResolveConcurrentlyBeforeOfferLookup(held.Id, "abandoned");

        await FromAAsync("2", "SM_race_answer");

        Assert.True(_factory.CommandHook.Fired);
        Assert.Empty(_factory.Queue.Jobs);
        Assert.Single(_factory.Sms.Sent); // only the question
        await using var db = CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync());
        Assert.Equal("abandoned", (await db.PendingRoutings.SingleAsync()).Resolution);
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_race_answer"));
    }

    [Fact]
    public async Task AbandoningAQuestionRoutedConcurrentlySendsNoNotice()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_race2_held");
        var held = Assert.Single(await RoutingsAsync());
        ResolveConcurrentlyBeforeNextRoutingUpdate(held.Id, "routed");

        await FromAAsync("this is a longer text that is not an answer", "SM_race2_new");

        Assert.True(_factory.CommandHook.Fired);
        Assert.DoesNotContain(_factory.Sms.Sent, s => s.Body == SmsCopy.RoutingAbandoned);
        var routings = await RoutingsAsync();
        Assert.Equal("routed", routings[0].Resolution);
        // The new text is still handled as a new text: it gets its own question.
        Assert.Equal("SM_race2_new", routings[1].MessageSid);
        Assert.Equal(2, _factory.Sms.Sent.Count(s => s.Body == WhichPersonAB));
    }

    [Fact]
    public async Task ExpiringAQuestionResolvedConcurrentlySendsNoNotice()
    {
        await _factory.SeedMultiCaseAsync();
        await FromAAsync("running late", "SM_race3_held");
        await using (var db = CreateDbContext())
        {
            var open = await db.PendingRoutings.SingleAsync();
            open.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }
        var held = Assert.Single(await RoutingsAsync());
        ResolveConcurrentlyBeforeNextRoutingUpdate(held.Id, "routed");

        await FromAAsync("this is a longer text that is not an answer", "SM_race3_new");

        Assert.True(_factory.CommandHook.Fired);
        Assert.DoesNotContain(_factory.Sms.Sent, s => s.Body == SmsCopy.RoutingExpired);
        Assert.Equal("routed", (await RoutingsAsync())[0].Resolution);
        Assert.DoesNotContain("routing.expired", await RoutingEventsAsync());
    }

    [Fact]
    public async Task ConcurrentFirstTextsFromAnUnknownPhoneDoNotFail()
    {
        // The racing first text records the reply row after this request found none.
        _factory.SavingHook.Arm(
            ctx => ctx.ChangeTracker.Entries<UnknownSenderReply>().Any(e => e.State == EntityState.Added),
            async _ =>
            {
                await using var other = CreateDbContext();
                other.UnknownSenderReplies.Add(new UnknownSenderReply { PhoneE164 = _factory.UnknownPhone, LastRepliedAt = DateTimeOffset.UtcNow });
                await other.SaveChangesAsync();
            });

        await TextAsync(_factory.UnknownPhone, "hi", "SM_unknown_race");

        Assert.True(_factory.SavingHook.Fired);
        Assert.Empty(_factory.Sms.Sent); // the racing request replied; this one is not due
        await using var db = CreateDbContext();
        Assert.True(await db.ProcessedInboundSids.AnyAsync(p => p.Sid == "SM_unknown_race" && p.CaseId == Guid.Empty));
        Assert.Single(await db.UnknownSenderReplies.ToListAsync());
    }
}
