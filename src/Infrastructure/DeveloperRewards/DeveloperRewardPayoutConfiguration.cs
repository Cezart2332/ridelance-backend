using Domain.DeveloperRewards;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Infrastructure.DeveloperRewards;

internal sealed class DeveloperRewardPayoutConfiguration : IEntityTypeConfiguration<DeveloperRewardPayout>
{
    public void Configure(EntityTypeBuilder<DeveloperRewardPayout> builder)
    {
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.Year, p.Quarter }).IsUnique();
        builder.HasMany(p => p.Items).WithOne().HasForeignKey(i => i.PayoutId).OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class DeveloperRewardPayoutItemConfiguration : IEntityTypeConfiguration<DeveloperRewardPayoutItem>
{
    public void Configure(EntityTypeBuilder<DeveloperRewardPayoutItem> builder)
    {
        builder.HasKey(i => i.Id);

        // Baza, nu doar codul, refuză a doua plată a aceluiași bonus.
        builder.HasIndex(i => new { i.UserId, i.Kind }).IsUnique();
        builder.Property(i => i.ClientName).HasMaxLength(256);
        builder.Property(i => i.ClientType).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.Kind).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.Rate).HasPrecision(5, 4);
    }
}
