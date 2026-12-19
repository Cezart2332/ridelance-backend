using Domain.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Infrastructure.Invoicing;

internal sealed class IssuedInvoiceConfiguration : IEntityTypeConfiguration<IssuedInvoice>
{
    public void Configure(EntityTypeBuilder<IssuedInvoice> builder)
    {
        builder.HasKey(i => i.Id);

        builder.HasIndex(i => i.PaymentRecordId);
        builder.HasIndex(i => i.ServiceOrderId);
        builder.HasIndex(i => i.UserId);
        builder.HasIndex(i => i.CreatedAtUtc);

        builder.Property(i => i.ClientName).HasMaxLength(256);
        builder.Property(i => i.ClientCif).HasMaxLength(32);
        builder.Property(i => i.ClientEmail).HasMaxLength(256);
        builder.Property(i => i.Description).HasMaxLength(512);
        builder.Property(i => i.Currency).HasMaxLength(8);
        builder.Property(i => i.SeriesName).HasMaxLength(32);
        builder.Property(i => i.Number).HasMaxLength(32);
        builder.Property(i => i.Link).HasMaxLength(512);
        builder.Property(i => i.ErrorMessage).HasMaxLength(1024);
        builder.Property(i => i.Status).HasConversion<string>().HasMaxLength(16);

        builder.Property(i => i.Provider).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.Kind).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.SpvStatus).HasConversion<string>().HasMaxLength(16);
        builder.Property(i => i.ClientRegCom).HasMaxLength(64);
        builder.Property(i => i.ClientAddress).HasMaxLength(256);
        builder.Property(i => i.ClientCity).HasMaxLength(128);
        builder.Property(i => i.ClientCounty).HasMaxLength(64);
        builder.Property(i => i.SpvUploadId).HasMaxLength(64);
        builder.Property(i => i.SpvDownloadId).HasMaxLength(64);
        builder.Property(i => i.SpvError).HasMaxLength(2000);

        // Un număr o singură dată în serie, o singură factură pe plată: le ține baza, nu codul.
        builder.HasIndex(i => new { i.SeriesName, i.SequenceNumber }).IsUnique().HasFilter("provider = 'Ridelance'");
        builder.HasIndex(i => i.PaymentRecordId, "ix_issued_invoices_own_payment").IsUnique().HasFilter("provider = 'Ridelance' AND payment_record_id IS NOT NULL");
        builder.HasIndex(i => i.ServiceOrderId, "ix_issued_invoices_own_order").IsUnique().HasFilter("provider = 'Ridelance' AND service_order_id IS NOT NULL");
        // Nu e unic: o factură se poate storna parțial de mai multe ori. Suma o ține emiterea.
        builder.HasIndex(i => i.StornoOfInvoiceId).HasFilter("storno_of_invoice_id IS NOT NULL");
        builder.HasIndex(i => i.SpvStatus);
    }
}
