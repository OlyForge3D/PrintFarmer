using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Farm.Infrastructure.Data.Configurations;

public class PrusaConnectLocalServerConfiguration : IEntityTypeConfiguration<PrusaConnectLocalServer>
{
    public void Configure(EntityTypeBuilder<PrusaConnectLocalServer> builder)
    {
        _ = builder.ToTable("PrusaConnectLocalServers");
        _ = builder.HasKey(s => s.Id);
        _ = builder.Property(s => s.Name).IsRequired().HasMaxLength(200);
        _ = builder.Property(s => s.BaseUrl).IsRequired().HasMaxLength(512);
        _ = builder.Property(s => s.EncryptedApiKey).HasMaxLength(2048);
        _ = builder.Property(s => s.LastSyncError).HasMaxLength(500);
        _ = builder.HasIndex(s => s.BaseUrl).IsUnique();
        _ = builder.HasMany(s => s.Devices)
            .WithOne(d => d.Server)
            .HasForeignKey(d => d.ServerId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class PrusaConnectLocalSyncLeaseConfiguration : IEntityTypeConfiguration<PrusaConnectLocalSyncLease>
{
    public void Configure(EntityTypeBuilder<PrusaConnectLocalSyncLease> builder)
    {
        _ = builder.ToTable("PrusaConnectLocalSyncLeases");
        _ = builder.HasKey(l => l.Id);
        _ = builder.Property(l => l.Id).ValueGeneratedNever();
        _ = builder.Property(l => l.OwnerName).HasMaxLength(200);

        // Acquisition only ever updates this row, so it must exist before the first sync.
        _ = builder.HasData(new PrusaConnectLocalSyncLease { Id = PrusaConnectLocalSyncLease.SingletonId });
    }
}

public class PrusaConnectLocalDeviceConfiguration : IEntityTypeConfiguration<PrusaConnectLocalDevice>
{
    public void Configure(EntityTypeBuilder<PrusaConnectLocalDevice> builder)
    {
        _ = builder.ToTable("PrusaConnectLocalDevices");
        _ = builder.HasKey(d => d.Id);
        _ = builder.Property(d => d.Name).HasMaxLength(200);
        _ = builder.Property(d => d.Model).HasMaxLength(100);
        _ = builder.Property(d => d.Serial).HasMaxLength(100);
        _ = builder.Property(d => d.Firmware).HasMaxLength(100);
        _ = builder.Property(d => d.StateDetail).HasMaxLength(500);
        _ = builder.Property(d => d.State).HasConversion<string>().HasMaxLength(32);
        _ = builder.Property(d => d.RollbackSnapshot).HasMaxLength(4000);
        _ = builder.Property(d => d.ResolvedBy).HasMaxLength(256);
        _ = builder.HasIndex(d => new { d.ServerId, d.DeviceId }).IsUnique();
        _ = builder.HasIndex(d => d.Serial);

        // One printer maps to at most one ledger entry.
        _ = builder.HasIndex(d => d.PrinterId).IsUnique();
        _ = builder.HasOne(d => d.Printer)
            .WithMany()
            .HasForeignKey(d => d.PrinterId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class PrusaConnectLocalResolutionAuditEntryConfiguration : IEntityTypeConfiguration<PrusaConnectLocalResolutionAuditEntry>
{
    public void Configure(EntityTypeBuilder<PrusaConnectLocalResolutionAuditEntry> builder)
    {
        _ = builder.ToTable("PrusaConnectLocalResolutionAuditEntries");
        _ = builder.HasKey(e => e.Id);
        _ = builder.Property(e => e.Actor).IsRequired().HasMaxLength(256);
        _ = builder.Property(e => e.Action).HasConversion<string>().HasMaxLength(32);
        _ = builder.Property(e => e.ServerName).HasMaxLength(200);
        _ = builder.Property(e => e.DeviceName).HasMaxLength(200);
        _ = builder.Property(e => e.PrinterName).HasMaxLength(256);
        _ = builder.Property(e => e.PreviousBackend).HasConversion<string>().HasMaxLength(32);
        _ = builder.Property(e => e.NewBackend).HasConversion<string>().HasMaxLength(32);
        _ = builder.HasIndex(e => e.PrinterId);
        _ = builder.HasIndex(e => e.OccurredAtUtc);
    }
}
