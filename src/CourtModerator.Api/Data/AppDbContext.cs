using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Data;

public class AppDbContext : DbContext, Microsoft.AspNetCore.DataProtection.EntityFrameworkCore.IDataProtectionKeyContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Case> Cases => Set<Case>();
    public DbSet<Party> Parties => Set<Party>();
    public DbSet<CaseNumber> CaseNumbers => Set<CaseNumber>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<ModerationDecision> ModerationDecisions => Set<ModerationDecision>();
    public DbSet<ProcessedInboundSid> ProcessedInboundSids => Set<ProcessedInboundSid>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<User> Users => Set<User>();
    public DbSet<ConsentRecord> ConsentRecords => Set<ConsentRecord>();
    public DbSet<InvitationCode> InvitationCodes => Set<InvitationCode>();
    public DbSet<CaseFact> CaseFacts => Set<CaseFact>();
    public DbSet<JoinCode> JoinCodes => Set<JoinCode>();
    public DbSet<PendingRouting> PendingRoutings => Set<PendingRouting>();
    public DbSet<RoutingLogEntry> RoutingLog => Set<RoutingLogEntry>();
    public DbSet<OtpChallenge> OtpChallenges => Set<OtpChallenge>();
    public DbSet<UnknownSenderReply> UnknownSenderReplies => Set<UnknownSenderReply>();
    public DbSet<JoinAttempt> JoinAttempts => Set<JoinAttempt>();
    public DbSet<Microsoft.AspNetCore.DataProtection.EntityFrameworkCore.DataProtectionKey> DataProtectionKeys => Set<Microsoft.AspNetCore.DataProtection.EntityFrameworkCore.DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Case
        modelBuilder.Entity<Case>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Status).HasConversion<string>();
            e.Property(c => c.ShortId).HasMaxLength(4);
            e.HasIndex(c => c.ShortId)
                .IsUnique()
                .HasFilter("[Status] <> 'Closed'");
            e.HasMany(c => c.Parties)
                .WithOne(p => p.Case)
                .HasForeignKey(p => p.CaseId);
            e.HasOne(c => c.Number)
                .WithOne(n => n.Case)
                .HasForeignKey<CaseNumber>(n => n.CaseId);
        });

        modelBuilder.Entity<CaseFact>(e =>
        {
            e.HasKey(f => f.Id);
            e.Property(f => f.Topic).HasMaxLength(32);
            e.Property(f => f.Amount).HasPrecision(18, 2);
            e.HasIndex(f => new { f.CaseId, f.Topic, f.SubjectPartyId, f.State });
        });

        // Party
        modelBuilder.Entity<Party>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Role).HasConversion<string>();
            e.HasOne(p => p.User)
                .WithMany()
                .HasForeignKey(p => p.UserId)
                .OnDelete(DeleteBehavior.Restrict)
                .IsRequired(false);
            e.HasIndex(p => new { p.CaseId, p.UserId })
                .IsUnique()
                .HasFilter("[UserId] IS NOT NULL");
        });

        modelBuilder.Entity<ProcessedInboundSid>(e => e.HasKey(x => x.Sid));

        // CaseNumber — non-unique index: many cases share the platform number
        modelBuilder.Entity<CaseNumber>(e =>
        {
            e.HasKey(n => n.Id);
            e.HasIndex(n => n.TwilioNumberE164);
        });

        // Message — filtered unique index on ProviderMessageSid (non-null only)
        modelBuilder.Entity<Message>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Authorship).HasConversion<string>();
            e.Property(m => m.Tier).HasConversion<string>();
            e.Property(m => m.DeliveryState).HasConversion<string>();
            e.HasIndex(m => new { m.DeliveryState, m.FactsExtractedAt });
            e.HasIndex(m => m.ProviderMessageSid)
                .IsUnique()
                .HasFilter("[ProviderMessageSid] IS NOT NULL");
            e.HasIndex(m => m.RelayMessageSid)
                .IsUnique()
                .HasFilter("[RelayMessageSid] IS NOT NULL");
            e.HasIndex(m => m.AutoAnswerSid)
                .IsUnique()
                .HasFilter("[AutoAnswerSid] IS NOT NULL");
            e.HasOne(m => m.FromParty)
                .WithMany()
                .HasForeignKey(m => m.FromPartyId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(m => m.ToParty)
                .WithMany()
                .HasForeignKey(m => m.ToPartyId)
                .OnDelete(DeleteBehavior.Restrict)
                .IsRequired(false);
        });

        // ModerationDecision
        modelBuilder.Entity<ModerationDecision>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Tier).HasConversion<string>();
            e.HasOne(d => d.Message)
                .WithMany()
                .HasForeignKey(d => d.MessageId);
        });

        // AuditEntry — append-only; Seq is the primary key (monotonic long)
        modelBuilder.Entity<AuditEntry>(e =>
        {
            e.HasKey(a => a.Seq);
            e.Property(a => a.Seq).ValueGeneratedNever();
            e.Property(a => a.CaseId).IsRequired();
            e.Property(a => a.EventType).IsRequired();
            e.Property(a => a.PayloadJson).IsRequired();
            e.Property(a => a.PrevHash).IsRequired();
            e.Property(a => a.Hash).IsRequired();
            e.Property(a => a.CreatedAt).IsRequired();
            e.HasIndex(a => a.CaseId);
        });

        modelBuilder.Entity<User>(e =>
        {
            e.HasKey(u => u.Id);
            e.HasIndex(u => u.PhoneE164).IsUnique();
        });

        modelBuilder.Entity<ConsentRecord>(e => e.HasKey(c => c.Id));
        modelBuilder.Entity<InvitationCode>(e => e.HasKey(c => c.Code));
        modelBuilder.Entity<JoinCode>(e => e.HasKey(c => c.Code));
        modelBuilder.Entity<PendingRouting>(e => e.HasKey(p => p.Id));

        modelBuilder.Entity<RoutingLogEntry>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedOnAdd();
            e.HasIndex(r => r.UserId);
        });

        modelBuilder.Entity<OtpChallenge>(e =>
        {
            e.HasKey(o => o.Id);
            e.HasIndex(o => new { o.PhoneE164, o.CreatedAt });
        });

        modelBuilder.Entity<UnknownSenderReply>(e => e.HasKey(r => r.PhoneE164));

        modelBuilder.Entity<JoinAttempt>(e =>
        {
            e.HasKey(a => a.Id);
            e.HasIndex(a => new { a.PhoneE164, a.At });
            e.HasIndex(a => new { a.ClientIp, a.At });
            e.HasIndex(a => new { a.UserId, a.At });
        });
    }
}
