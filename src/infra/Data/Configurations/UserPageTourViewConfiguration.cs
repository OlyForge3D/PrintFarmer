using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Farm.Infrastructure.Data.Configurations;

public class UserPageTourViewConfiguration : IEntityTypeConfiguration<UserPageTourView>
{
    public void Configure(EntityTypeBuilder<UserPageTourView> builder)
    {
        // The composite key is the concurrency guard: racing first visits collide on insert.
        _ = builder.HasKey(v => new { v.UserId, v.TourId });
        _ = builder.Property(v => v.TourId).IsRequired().HasMaxLength(64);
        _ = builder.HasOne(v => v.User)
            .WithMany()
            .HasForeignKey(v => v.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
