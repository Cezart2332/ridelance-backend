using Domain.Uber;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Infrastructure.Uber;

internal sealed class UberPaymentConfiguration : IEntityTypeConfiguration<UberPayment>
{
    public void Configure(EntityTypeBuilder<UberPayment> builder)
    {
        builder.HasKey(p => p.Id);

        builder.HasIndex(p => new { p.PfaRegistrationId, p.TransactionUuid }).IsUnique();
        builder.HasIndex(p => new { p.PfaRegistrationId, p.ProcessedAtUtc });
        builder.HasIndex(p => new { p.PfaRegistrationId, p.TripUuid });

        builder.Property(p => p.TransactionUuid).HasMaxLength(64);
        builder.Property(p => p.TripUuid).HasMaxLength(64);
        builder.Property(p => p.Description).HasMaxLength(128);
        builder.Property(p => p.Earnings).HasPrecision(18, 2);
        builder.Property(p => p.CashCollected).HasPrecision(18, 2);

        builder.HasOne(p => p.User)
            .WithMany()
            .HasForeignKey(p => p.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(p => p.PfaRegistration)
            .WithMany()
            .HasForeignKey(p => p.PfaRegistrationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(p => p.UberCsvImport)
            .WithMany()
            .HasForeignKey(p => p.UberCsvImportId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
