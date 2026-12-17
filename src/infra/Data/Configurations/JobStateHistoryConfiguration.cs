using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Farm.Infrastructure.Data.Configurations;

/// <summary>
/// Entity Framework configuration for the JobStateHistory entity (Phase 3C).
/// Extracted from AppDbContext.OnModelCreating for better maintainability.
/// </summary>
public class JobStateHistoryConfiguration : IEntityTypeConfiguration<JobStateHistory>
{
    public void Configure(EntityTypeBuilder<JobStateHistory> builder)
    {
        builder.HasKey(h => h.Id);

        // Basic properties
        builder.Property(h => h.JobId).IsRequired();
        builder.Property(h => h.FromState).IsRequired().HasMaxLength(50);
        builder.Property(h => h.ToState).IsRequired().HasMaxLength(50);
        builder.Property(h => h.TransitionedAtUtc).IsRequired();
        builder.Property(h => h.DurationInState).HasConversion<long>();
        builder.Property(h => h.Notes).HasMaxLength(500);
        builder.Property(h => h.CreatedAt).IsRequired();

        // Keep the existing occurrence index and column names across the Abort upgrades.
        builder.Property(h => h.RetiredPrinterId).HasColumnName("AbortedPrinterId");
        builder.Property(h => h.RetiredBackendJobId).HasColumnName("AbortedBackendJobId").HasMaxLength(512);
        builder.Property(h => h.RetiredEndpointHash).HasColumnName("AbortedEndpointHash").HasMaxLength(64);
        builder.Property(h => h.RetiredLegacyPrinterRevision).HasColumnName("AbortedLegacyPrinterRevision");
        builder.Property(h => h.RetiredStartMin).HasColumnName("AbortedStartMin");
        builder.Property(h => h.RetiredStartMax).HasColumnName("AbortedStartMax");

        // Foreign Key - relationship configured in PrintJobConfiguration
        builder.HasOne(h => h.PrintJob)
            .WithMany(j => j.StateHistory)
            .HasForeignKey(h => h.JobId)
            .OnDelete(DeleteBehavior.Cascade);

        // Indexes
        builder.HasIndex(h => h.JobId);
        builder.HasIndex(h => new { h.RetiredPrinterId, h.RetiredBackendJobId });
        builder.HasIndex(h => h.TransitionedAtUtc).IsDescending();
    }
}
