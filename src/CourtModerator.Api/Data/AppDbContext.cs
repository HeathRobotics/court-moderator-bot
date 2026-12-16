using CourtModerator.Api.Domain;
using CourtModerator.Api.Floor;
using Microsoft.EntityFrameworkCore;

namespace CourtModerator.Api.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<Case> Cases => Set<Case>();
    public DbSet<Party> Parties => Set<Party>();
    public DbSet<CaseNumber> CaseNumbers => Set<CaseNumber>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<ModerationDecision> ModerationDecisions => Set<ModerationDecision>();
    public DbSet<ProcessedInboundSid> ProcessedInboundSids => Set<ProcessedInboundSid>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Case
        modelBuilder.Entity<Case>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Status).HasConversion<string>();
            e.HasMany(c => c.Parties)
                .WithOne(p => p.Case)
                .HasForeignKey(p => p.CaseId);
            e.HasOne(c => c.Number)
                .WithOne(n => n.Case)
                .HasForeignKey<CaseNumber>(n => n.CaseId);
        });

        // Party
        modelBuilder.Entity<Party>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Role).HasConversion<string>();
        });

        modelBuilder.Entity<ProcessedInboundSid>(e => e.HasKey(x => x.Sid));

        // CaseNumber — unique index on TwilioNumberE164
        modelBuilder.Entity<CaseNumber>(e =>
        {
            e.HasKey(n => n.Id);
            e.HasIndex(n => n.TwilioNumberE164).IsUnique();
        });

        // Message — filtered unique index on ProviderMessageSid (non-null only)
        modelBuilder.Entity<Message>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Authorship).HasConversion<string>();
            e.Property(m => m.Tier).HasConversion<string>();
            e.Property(m => m.DeliveryState).HasConversion<string>();
            e.HasIndex(m => m.ProviderMessageSid)
                .IsUnique()
                .HasFilter("[ProviderMessageSid] IS NOT NULL");
            e.HasIndex(m => m.RelayMessageSid)
                .IsUnique()
                .HasFilter("[RelayMessageSid] IS NOT NULL");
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
    }
}
