using LogisticsTenderDemo.Core;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace LogisticsTenderDemo.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    // Unique constraints that two users can violate without a programming error. Services name the ones they
    // expect when they save, see DbContextExtensions.SaveOrConflictAsync.
    public const string OneWinnerPerTender = "UX_Offers_OneWinnerPerTender";
    public const string OneContractPerTender = "IX_Contracts_TenderId";
    public const string OneContractPerOffer = "IX_Contracts_OfferId";
    public const string OneRecordPerSignatureEvent = "PK_ProcessedSignatureEvents";

    public DbSet<Tender> Tenders => Set<Tender>();
    public DbSet<Offer> Offers => Set<Offer>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<ProcessedSignatureEvent> ProcessedSignatureEvents => Set<ProcessedSignatureEvent>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();

    /// <summary>Cookie encryption keys. Stored here so that logins survive a container restart.</summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    // The application validates first to give good messages. The constraints below are the last line of
    // defence: they also hold for concurrent requests and for anyone who writes SQL directly.
    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Tender>(e =>
        {
            e.Property(t => t.Id).ValueGeneratedNever();
            e.Property(t => t.Title).HasMaxLength(Tender.TitleMaxLength);
            e.Property(t => t.Origin).HasMaxLength(Tender.PlaceMaxLength);
            e.Property(t => t.Destination).HasMaxLength(Tender.PlaceMaxLength);
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(t => t.Version).IsRowVersion(); // Npgsql maps this to the system column xmin.
            e.HasIndex(t => t.DeadlineUtc);
            e.ToTable(t => t.HasCheckConstraint("CK_Tenders_Status", StatusIn<TenderStatus>()));
        });

        model.Entity<Offer>(e =>
        {
            e.Property(o => o.Id).ValueGeneratedNever();
            e.Property(o => o.CarrierName).HasMaxLength(Offer.CarrierNameMaxLength);
            e.Property(o => o.PriceEur).HasPrecision(12, 2);
            e.HasOne<Tender>().WithMany().HasForeignKey(o => o.TenderId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(o => o.TenderId);
            // Partial unique index: many losing offers, but at most one winner per tender.
            e.HasIndex(o => o.TenderId, OneWinnerPerTender).IsUnique().HasFilter("\"IsWinner\"");
            e.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Offers_Price", "\"PriceEur\" > 0");
                t.HasCheckConstraint("CK_Offers_DeliveryDays", "\"DeliveryDays\" > 0");
            });
        });

        model.Entity<Contract>(e =>
        {
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(c => c.SignatureRequestId).HasMaxLength(64);
            e.Property(c => c.ArchiveName).HasMaxLength(Contract.ArchiveNameMaxLength);
            // The archive worker looks for signed contracts without an archive copy.
            e.HasIndex(c => c.Status).HasFilter("\"ArchiveName\" IS NULL").HasDatabaseName("IX_Contracts_NotArchived");
            e.Property(c => c.Version).IsRowVersion();
            e.Ignore(c => c.SignatureIdempotencyKey);
            e.HasOne<Tender>().WithMany().HasForeignKey(c => c.TenderId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Offer>().WithMany().HasForeignKey(c => c.OfferId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(c => c.TenderId).IsUnique().HasDatabaseName(OneContractPerTender);
            e.HasIndex(c => c.OfferId).IsUnique().HasDatabaseName(OneContractPerOffer);
            e.HasIndex(c => c.SignatureRequestId).IsUnique();
            e.ToTable(t => t.HasCheckConstraint("CK_Contracts_Status", StatusIn<ContractStatus>()));
        });

        model.Entity<ProcessedSignatureEvent>(e =>
        {
            e.HasKey(p => p.EventId).HasName(OneRecordPerSignatureEvent);
            e.Property(p => p.EventId).HasMaxLength(128);
            e.Property(p => p.RequestId).HasMaxLength(64);
            e.Property(p => p.Outcome).HasConversion<string>().HasMaxLength(20);
            e.HasOne<Contract>().WithMany().HasForeignKey(p => p.ContractId).OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<AuditEntry>(e =>
        {
            e.Property(a => a.EntityType).HasMaxLength(40);
            e.Property(a => a.FromStatus).HasMaxLength(20);
            e.Property(a => a.ToStatus).HasMaxLength(20);
            e.Property(a => a.Actor).HasMaxLength(80);
            e.HasIndex(a => new { a.EntityType, a.EntityId });
        });
    }

    private static string StatusIn<TEnum>() where TEnum : struct, Enum =>
        $"\"Status\" IN ({string.Join(", ", Enum.GetNames<TEnum>().Select(n => $"'{n}'"))})";
}
