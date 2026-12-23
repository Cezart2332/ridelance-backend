using Domain.Accounting;
using Domain.Banking;
using Domain.Documents;
using Domain.PfaRegistrations;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Infrastructure.Accounting;

// Maparea modulului de contabilitate PFA (spec contabilitate B0).
//
// Reguli comune:
// - enum-urile se stochează ca text;
// - sumele au 2 zecimale, cotele 4, cursurile 6;
// - JSON-ul e `jsonb`;
// - toate cheile străine sunt `Restrict`: nicio ștergere nu cascadează peste date fiscale sau
//   contabile, iar fișierele sursă nu pot dispărea de sub documentele care le folosesc.

internal static class AccountingMapping
{
    public const int PeriodLength = 7;
    public const int EnumLength = 48;

    public static PropertyBuilder<TEnum> AsText<TEnum>(this PropertyBuilder<TEnum> property) =>
        property.HasConversion<string>().HasMaxLength(EnumLength);

    public static PropertyBuilder<TValue> AsJson<TValue>(this PropertyBuilder<TValue> property) =>
        property.HasColumnType("jsonb");

    public static PropertyBuilder<decimal> AsMoney(this PropertyBuilder<decimal> property) => property.HasPrecision(18, 2);

    public static PropertyBuilder<decimal?> AsMoney(this PropertyBuilder<decimal?> property) => property.HasPrecision(18, 2);

    public static PropertyBuilder<decimal> AsRate(this PropertyBuilder<decimal> property) => property.HasPrecision(9, 4);

    public static PropertyBuilder<decimal?> AsRate(this PropertyBuilder<decimal?> property) => property.HasPrecision(9, 4);

    public static void RestrictToUser<T>(this EntityTypeBuilder<T> builder, System.Linq.Expressions.Expression<Func<T, object?>> key)
        where T : class =>
        builder.HasOne<User>().WithMany().HasForeignKey(key).OnDelete(DeleteBehavior.Restrict);

    public static void RestrictToDocument<T>(this EntityTypeBuilder<T> builder, System.Linq.Expressions.Expression<Func<T, object?>> key)
        where T : class =>
        builder.HasOne<Document>().WithMany().HasForeignKey(key).OnDelete(DeleteBehavior.Restrict);

    public static void RestrictToPfa<T>(this EntityTypeBuilder<T> builder, System.Linq.Expressions.Expression<Func<T, object?>> key)
        where T : class =>
        builder.HasOne<PfaRegistration>().WithMany().HasForeignKey(key).OnDelete(DeleteBehavior.Restrict);
}

internal sealed class PlatformDocumentConfiguration : IEntityTypeConfiguration<PlatformDocument>
{
    public void Configure(EntityTypeBuilder<PlatformDocument> builder)
    {
        builder.ToTable("platform_documents");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(d => d.Platform).HasConversion<string>().HasMaxLength(AccountingMapping.EnumLength);
        builder.Property(d => d.DocumentType).AsText();
        builder.Property(d => d.Status).AsText();
        builder.Property(d => d.FileHash).HasMaxLength(64).IsRequired();
        builder.Property(d => d.ExtractionError).HasMaxLength(1000);
        builder.Property(d => d.PdfText).HasColumnType("text");

        builder.HasIndex(d => new { d.PfaRegistrationId, d.Period });
        // Același fișier la același PFA e duplicat (B1: 409 cu link spre cel existent). Un document
        // șters nu mai blochează reîncărcarea aceluiași fișier.
        builder.HasIndex(d => new { d.PfaRegistrationId, d.FileHash }).IsUnique().HasFilter("deleted_at_utc IS NULL");
        builder.HasQueryFilter(d => d.DeletedAtUtc == null);

        builder.HasOne(d => d.PfaRegistration).WithMany().HasForeignKey(d => d.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(d => d.SourceDocument).WithMany().HasForeignKey(d => d.SourceDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(d => d.UploadedByUserId);
        builder.RestrictToUser(d => d.ReviewedByUserId);
    }
}

internal sealed class DocumentExtractionConfiguration : IEntityTypeConfiguration<DocumentExtraction>
{
    public void Configure(EntityTypeBuilder<DocumentExtraction> builder)
    {
        builder.ToTable("document_extractions");
        // Citirile unui document șters dispar odată cu el.
        builder.HasQueryFilter(e => e.PlatformDocument.DeletedAtUtc == null);
        builder.HasKey(e => e.Id);
        builder.Property(e => e.SupplierName).HasMaxLength(256);
        builder.Property(e => e.SupplierCountry).HasMaxLength(2);
        builder.Property(e => e.SupplierVatId).HasMaxLength(32);
        builder.Property(e => e.InvoiceNumber).HasMaxLength(64);
        builder.Property(e => e.Currency).HasMaxLength(3);
        builder.Property(e => e.Amount).AsMoney();
        builder.Property(e => e.CommissionAmount).AsMoney();
        builder.Property(e => e.CashAmount).AsMoney();
        builder.Property(e => e.WithheldTax).AsMoney();
        builder.Property(e => e.OtherAmountsJson).AsJson();
        builder.Property(e => e.SourceSnippetsJson).AsJson();
        builder.Property(e => e.ChecksResultJson).AsJson();
        builder.Property(e => e.ManuallyEditedFieldsJson).AsJson();
        builder.Property(e => e.ModelId).HasMaxLength(128);
        builder.Property(e => e.PromptVersion).HasMaxLength(64);
        builder.Property(e => e.EditReason).HasMaxLength(1000);

        builder.HasIndex(e => new { e.PlatformDocumentId, e.Version }).IsUnique();
        // O singură extracție curentă pe document.
        builder.HasIndex(e => e.PlatformDocumentId).IsUnique().HasFilter("is_current");
        // `NOT_DUPLICATE` caută după furnizor + număr.
        builder.HasIndex(e => new { e.SupplierVatId, e.InvoiceNumber });

        builder.HasOne(e => e.PlatformDocument).WithMany(d => d.Extractions).HasForeignKey(e => e.PlatformDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(e => e.CreatedByUserId);
    }
}

internal sealed class SupplierTaxProfileConfiguration : IEntityTypeConfiguration<SupplierTaxProfile>
{
    public void Configure(EntityTypeBuilder<SupplierTaxProfile> builder)
    {
        builder.ToTable("supplier_tax_profiles");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.SupplierName).HasMaxLength(256).IsRequired();
        builder.Property(s => s.Country).HasMaxLength(2).IsRequired();
        builder.Property(s => s.VatId).HasMaxLength(32).IsRequired();
        builder.Property(s => s.IncomeType).HasMaxLength(32).IsRequired();
        builder.Property(s => s.Treaty).HasMaxLength(128);
        builder.Property(s => s.D100Rate).AsRate();
        builder.Property(s => s.Note).HasMaxLength(500);
        builder.HasIndex(s => new { s.VatId, s.ValidFrom });
        builder.RestrictToDocument(s => s.ResidenceCertDocumentId);
        // Furnizorii șterși (logic) nu mai apar nicăieri: registru, verificări, calcul.
        builder.HasQueryFilter(s => s.DeletedAtUtc == null);
    }
}

internal sealed class VatRateConfiguration : IEntityTypeConfiguration<VatRate>
{
    public void Configure(EntityTypeBuilder<VatRate> builder)
    {
        builder.ToTable("vat_rates");
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Rate).AsRate();
        builder.HasIndex(v => v.ValidFrom).IsUnique();
    }
}

internal sealed class D100RuleConfiguration : IEntityTypeConfiguration<D100Rule>
{
    public void Configure(EntityTypeBuilder<D100Rule> builder)
    {
        builder.ToTable("d100_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Code).AsText();
        builder.Property(r => r.Description).HasMaxLength(500).IsRequired();
        builder.Property(r => r.ParametersJson).AsJson();
        builder.HasIndex(r => new { r.Code, r.ValidFrom }).IsUnique();
    }
}

internal sealed class ExchangeRateConfiguration : IEntityTypeConfiguration<ExchangeRate>
{
    public void Configure(EntityTypeBuilder<ExchangeRate> builder)
    {
        builder.ToTable("exchange_rates");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Currency).HasMaxLength(3).IsRequired();
        builder.Property(r => r.Rate).HasPrecision(18, 6);
        builder.Property(r => r.Source).HasMaxLength(64).IsRequired();
        builder.HasIndex(r => new { r.Currency, r.Date, r.Source }).IsUnique();
    }
}

internal sealed class AnafDeclarationSchemaConfiguration : IEntityTypeConfiguration<AnafDeclarationSchema>
{
    public void Configure(EntityTypeBuilder<AnafDeclarationSchema> builder)
    {
        builder.ToTable("anaf_declaration_schemas");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.DeclarationType).AsText();
        builder.Property(s => s.Version).HasMaxLength(64).IsRequired();
        builder.Property(s => s.XsdPath).HasMaxLength(256);
        builder.Property(s => s.ValidatorVersion).HasMaxLength(64);
        builder.HasIndex(s => new { s.DeclarationType, s.ValidFrom }).IsUnique();
    }
}

internal sealed class ExpenseCategoryRuleConfiguration : IEntityTypeConfiguration<ExpenseCategoryRule>
{
    public void Configure(EntityTypeBuilder<ExpenseCategoryRule> builder)
    {
        builder.ToTable("expense_category_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Category).HasMaxLength(64).IsRequired();
        builder.Property(r => r.Label).HasMaxLength(128).IsRequired();
        builder.Property(r => r.DefaultDeductibility).AsText();
        builder.Property(r => r.CounterpartyPattern).HasMaxLength(256);
        builder.Property(r => r.LegalBasis).HasMaxLength(256);
        builder.Property(r => r.RequiredDocument).HasMaxLength(128);
        builder.HasIndex(r => new { r.Category, r.ValidFrom }).IsUnique();
    }
}

internal sealed class RetentionPolicyConfiguration : IEntityTypeConfiguration<RetentionPolicy>
{
    public void Configure(EntityTypeBuilder<RetentionPolicy> builder)
    {
        builder.ToTable("retention_policies");
        builder.HasKey(r => r.Id);
        builder.HasIndex(r => r.ValidFrom).IsUnique();
    }
}

internal sealed class DeclarationConfiguration : IEntityTypeConfiguration<Declaration>
{
    public void Configure(EntityTypeBuilder<Declaration> builder)
    {
        builder.ToTable("declarations");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(d => d.Type).AsText();
        // Idempotența generării (B3): o singură declarație de un tip pe PFA și lună.
        builder.HasIndex(d => new { d.PfaRegistrationId, d.Period, d.Type }).IsUnique();
        builder.HasOne(d => d.PfaRegistration).WithMany().HasForeignKey(d => d.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SpvAgentKeyConfiguration : IEntityTypeConfiguration<SpvAgentKey>
{
    public void Configure(EntityTypeBuilder<SpvAgentKey> builder)
    {
        builder.ToTable("spv_agent_keys");
        builder.HasKey(k => k.Id);
        builder.Property(k => k.Name).HasMaxLength(100).IsRequired();
        builder.Property(k => k.Prefix).HasMaxLength(32).IsRequired();
        builder.Property(k => k.KeyHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(k => k.KeyHash).IsUnique();
        builder.RestrictToUser(k => k.UserId);
    }
}

internal sealed class SpvSyncRunConfiguration : IEntityTypeConfiguration<SpvSyncRun>
{
    public void Configure(EntityTypeBuilder<SpvSyncRun> builder)
    {
        builder.ToTable("spv_sync_runs");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Status).AsText();
        builder.Property(r => r.Machine).HasMaxLength(100);
        builder.Property(r => r.AgentVersion).HasMaxLength(40);
        builder.Property(r => r.Error).HasMaxLength(1000);
        builder.HasIndex(r => new { r.Status, r.StartedAtUtc });
        builder.HasOne<SpvAgentKey>().WithMany().HasForeignKey(r => r.AgentKeyId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SpvMessageConfiguration : IEntityTypeConfiguration<SpvMessage>
{
    public void Configure(EntityTypeBuilder<SpvMessage> builder)
    {
        builder.ToTable("spv_messages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.AnafMessageId).HasMaxLength(64).IsRequired();
        builder.Property(m => m.Cif).HasMaxLength(32).IsRequired();
        builder.Property(m => m.Type).HasMaxLength(100).IsRequired();
        builder.Property(m => m.RequestId).HasMaxLength(64);
        builder.Property(m => m.Details).HasMaxLength(2000);
        builder.Property(m => m.FileHash).HasMaxLength(64);
        builder.Property(m => m.Status).AsText();
        builder.Property(m => m.Note).HasMaxLength(500);
        // Un mesaj ANAF o singură dată: o trimitere reluată nu dublează nimic.
        builder.HasIndex(m => m.AnafMessageId).IsUnique();
        builder.HasIndex(m => new { m.PfaRegistrationId, m.AnafCreatedAtUtc });
        builder.HasIndex(m => m.Status);
        builder.HasOne(m => m.PfaRegistration).WithMany().HasForeignKey(m => m.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToDocument(m => m.DocumentId);
        builder.HasOne<DeclarationVersion>().WithMany().HasForeignKey(m => m.DeclarationVersionId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class SpvRequestConfiguration : IEntityTypeConfiguration<SpvRequest>
{
    public void Configure(EntityTypeBuilder<SpvRequest> builder)
    {
        builder.ToTable("spv_requests");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Cui).HasMaxLength(16).IsRequired();
        builder.Property(r => r.Type).HasMaxLength(100).IsRequired();
        builder.Property(r => r.ParametersJson).AsJson();
        builder.Property(r => r.Status).AsText();
        builder.Property(r => r.AnafRequestId).HasMaxLength(64);
        builder.Property(r => r.Error).HasMaxLength(1000);
        builder.HasIndex(r => r.Status);
        builder.HasIndex(r => r.AnafRequestId);
        builder.HasOne(r => r.PfaRegistration).WithMany().HasForeignKey(r => r.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(r => r.RequestedByUserId);
    }
}

internal sealed class AnafConnectionConfiguration : IEntityTypeConfiguration<AnafConnection>
{
    public void Configure(EntityTypeBuilder<AnafConnection> builder)
    {
        builder.ToTable("anaf_connections");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Status).AsText();
        builder.Property(c => c.AccessTokenProtected).IsRequired();
        builder.Property(c => c.RefreshTokenProtected).IsRequired();
        builder.Property(c => c.LastError).HasMaxLength(1000);
        builder.HasIndex(c => c.Status);
        builder.RestrictToUser(c => c.UserId);
    }
}

internal sealed class AnafAuthorizationRequestConfiguration : IEntityTypeConfiguration<AnafAuthorizationRequest>
{
    public void Configure(EntityTypeBuilder<AnafAuthorizationRequest> builder)
    {
        builder.ToTable("anaf_authorization_requests");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.State).HasMaxLength(64).IsRequired();
        builder.Property(r => r.ReturnPath).HasMaxLength(500).IsRequired();
        builder.HasIndex(r => r.State).IsUnique();
        builder.RestrictToUser(r => r.UserId);
    }
}

internal sealed class AnafPfaLinkConfiguration : IEntityTypeConfiguration<AnafPfaLink>
{
    public void Configure(EntityTypeBuilder<AnafPfaLink> builder)
    {
        builder.ToTable("anaf_pfa_links");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Status).AsText();
        builder.Property(l => l.LastError).HasMaxLength(1000);
        builder.HasIndex(l => l.PfaRegistrationId).IsUnique();
        builder.HasOne(l => l.PfaRegistration).WithMany().HasForeignKey(l => l.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(l => l.EnabledByUserId);
    }
}

internal sealed class EFacturaMessageConfiguration : IEntityTypeConfiguration<EFacturaMessage>
{
    public void Configure(EntityTypeBuilder<EFacturaMessage> builder)
    {
        builder.ToTable("efactura_messages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.AnafMessageId).HasMaxLength(64).IsRequired();
        builder.Property(m => m.Kind).AsText();
        builder.Property(m => m.AnafType).HasMaxLength(100).IsRequired();
        builder.Property(m => m.UploadId).HasMaxLength(64);
        builder.Property(m => m.Details).HasMaxLength(2000);
        builder.Property(m => m.DownloadError).HasMaxLength(1000);
        builder.Property(m => m.InvoiceNumber).HasMaxLength(200);
        builder.Property(m => m.SupplierName).HasMaxLength(500);
        builder.Property(m => m.SupplierCif).HasMaxLength(64);
        builder.Property(m => m.PayeeIbans).HasMaxLength(160);
        builder.Property(m => m.ItemsText).HasMaxLength(1000);
        builder.Property(m => m.ExpenseSummary).HasMaxLength(300);
        builder.Property(m => m.SupplierActivity).HasMaxLength(120);
        builder.Property(m => m.ExpenseCategory).HasMaxLength(64);
        builder.Property(m => m.CustomerName).HasMaxLength(500);
        builder.Property(m => m.CustomerCif).HasMaxLength(64);
        builder.Property(m => m.Currency).HasMaxLength(3);
        builder.Property(m => m.TotalAmount).AsMoney();
        builder.Property(m => m.VatAmount).AsMoney();
        builder.Property(m => m.PaidAmount).AsMoney();
        builder.Property(m => m.PrepaidAmount).AsMoney();
        builder.Property(m => m.PaymentStatus).AsText();
        builder.Property(m => m.Origin).AsText();
        builder.Property(m => m.RidePlatform).AsText();
        // Un mesaj ANAF o singură dată pe PFA: sincronizarea repetată nu dublează.
        builder.HasIndex(m => new { m.PfaRegistrationId, m.AnafMessageId }).IsUnique();
        builder.RestrictToPfa(m => m.PfaRegistrationId);
        builder.RestrictToDocument(m => m.ZipDocumentId);
        builder.RestrictToDocument(m => m.PdfDocumentId);
    }
}

internal sealed class VatRegistrationRequestConfiguration : IEntityTypeConfiguration<VatRegistrationRequest>
{
    public void Configure(EntityTypeBuilder<VatRegistrationRequest> builder)
    {
        builder.ToTable("vat_registration_requests");
        builder.HasKey(r => r.Id);

        // Ca la versiunile declarațiilor: două acțiuni simultane nu se calcă una pe alta.
        builder.Property<uint>("xmin").IsRowVersion();

        builder.Property(r => r.Status).AsText();
        builder.Property(r => r.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(r => r.SnapshotJson).AsJson();
        builder.Property(r => r.ValidationJson).AsJson();
        builder.Property(r => r.StatusHistoryJson).AsJson();
        builder.Property(r => r.MissingData).HasMaxLength(500);
        builder.Property(r => r.RejectionReason).HasMaxLength(1000);
        builder.Property(r => r.VatCode).HasMaxLength(16);

        builder.HasIndex(r => r.PfaRegistrationId);
        builder.HasIndex(r => r.Status);

        builder.HasOne(r => r.PfaRegistration).WithMany().HasForeignKey(r => r.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToDocument(r => r.XmlDocumentId);
        builder.RestrictToDocument(r => r.PdfDocumentId);
        builder.RestrictToDocument(r => r.CertificateDocumentId);
        builder.RestrictToUser(r => r.CreatedByUserId);
    }
}

internal sealed class DeclarationVersionConfiguration : IEntityTypeConfiguration<DeclarationVersion>
{
    public void Configure(EntityTypeBuilder<DeclarationVersion> builder)
    {
        builder.ToTable("declaration_versions");
        builder.HasKey(v => v.Id);

        // Concurența optimistă pe `xmin`, ca la `User`: tranzițiile de status nu se calcă una pe alta.
        builder.Property<uint>("xmin").IsRowVersion();

        builder.Property(v => v.Kind).AsText();
        builder.Property(v => v.Status).AsText();
        builder.Property(v => v.Amount).AsMoney();
        builder.Property(v => v.SnapshotJson).AsJson();
        builder.Property(v => v.ValidationResultJson).AsJson();
        builder.Property(v => v.StatusHistoryJson).AsJson();
        builder.Property(v => v.ReceiptNumber).HasMaxLength(64);
        builder.Property(v => v.AnafIndex).HasMaxLength(64);
        builder.Property(v => v.XmlHash).HasMaxLength(64);
        builder.Property(v => v.RulesetVersion).HasMaxLength(32);
        builder.Property(v => v.ValidatorVersion).HasMaxLength(64);
        builder.Property(v => v.RectificationReason).HasMaxLength(1000);

        builder.HasIndex(v => new { v.DeclarationId, v.VersionNo }).IsUnique();
        builder.HasIndex(v => v.Status);

        builder.HasOne(v => v.Declaration).WithMany(d => d.Versions).HasForeignKey(v => v.DeclarationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(v => v.Schema).WithMany().HasForeignKey(v => v.SchemaId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(v => v.XmlDocument).WithMany().HasForeignKey(v => v.XmlDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(v => v.PdfDocument).WithMany().HasForeignKey(v => v.PdfDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(v => v.ReceiptDocument).WithMany().HasForeignKey(v => v.ReceiptDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(v => v.CreatedByUserId);
    }
}

internal sealed class DeclarationLineConfiguration : IEntityTypeConfiguration<DeclarationLine>
{
    public void Configure(EntityTypeBuilder<DeclarationLine> builder)
    {
        builder.ToTable("declaration_lines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.RuleCode).HasMaxLength(64).IsRequired();
        builder.Property(l => l.AmountInCurrency).AsMoney();
        builder.Property(l => l.Base).AsMoney();
        builder.Property(l => l.Rate).AsRate();
        builder.Property(l => l.Value).AsMoney();
        builder.Property(l => l.Currency).HasMaxLength(3).IsRequired();
        builder.Property(l => l.ExchangeRate).HasPrecision(18, 6);
        builder.Property(l => l.Explanation).HasMaxLength(500).IsRequired();
        builder.Property(l => l.SupplierName).HasMaxLength(256).IsRequired();
        builder.Property(l => l.SupplierCountry).HasMaxLength(2).IsRequired();
        builder.Property(l => l.SupplierVatId).HasMaxLength(32).IsRequired();
        builder.Property(l => l.OperationType).HasMaxLength(2);
        builder.Property(l => l.Treaty).HasMaxLength(128);

        // `includedIn` pe document: toate versiunile care îl referă.
        builder.HasIndex(l => l.SourceDocumentId);

        builder.HasOne(l => l.DeclarationVersion).WithMany(v => v.Lines).HasForeignKey(l => l.DeclarationVersionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne(l => l.SourceDocument).WithMany().HasForeignKey(l => l.SourceDocumentId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PfaAccountingSettingConfiguration : IEntityTypeConfiguration<PfaAccountingSetting>
{
    public void Configure(EntityTypeBuilder<PfaAccountingSetting> builder)
    {
        builder.ToTable("pfa_accounting_settings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Key).HasMaxLength(64).IsRequired();
        builder.Property(s => s.ValueJson).AsJson();
        builder.Property(s => s.Note).HasMaxLength(1000).IsRequired();
        // Append-only: aceeași cheie nu are două valori de la aceeași dată.
        builder.HasIndex(s => new { s.PfaRegistrationId, s.Key, s.ValidFrom }).IsUnique();
        builder.HasOne(s => s.PfaRegistration).WithMany().HasForeignKey(s => s.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(s => s.ChangedByUserId);
    }
}

internal sealed class CashRegisterStateConfiguration : IEntityTypeConfiguration<CashRegisterState>
{
    public void Configure(EntityTypeBuilder<CashRegisterState> builder)
    {
        builder.ToTable("cash_register_states");
        builder.HasKey(c => c.PfaRegistrationId);
        builder.Property(c => c.Status).AsText();
        builder.Property(c => c.C801Status).AsText().HasColumnName("c801_status");
        builder.Property(c => c.C801DocumentId).HasColumnName("c801_document_id");
        builder.Property(c => c.NuiNumber).HasMaxLength(64);
        builder.Property(c => c.VehiclePlate).HasMaxLength(16);
        builder.RestrictToDocument(c => c.C801DocumentId);
        builder.HasOne(c => c.PfaRegistration).WithOne().HasForeignKey<CashRegisterState>(c => c.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(c => c.VerifiedByUserId);
        builder.RestrictToDocument(c => c.EvidenceDocumentId);
    }
}

internal sealed class PfaAccountingEngagementConfiguration : IEntityTypeConfiguration<PfaAccountingEngagement>
{
    public void Configure(EntityTypeBuilder<PfaAccountingEngagement> builder)
    {
        builder.ToTable("pfa_accounting_engagements");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Status).AsText();
        builder.HasIndex(e => new { e.PfaRegistrationId, e.StartDate });
        builder.HasOne(e => e.PfaRegistration).WithMany().HasForeignKey(e => e.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PfaAccountingPeriodConfiguration : IEntityTypeConfiguration<PfaAccountingPeriod>
{
    public void Configure(EntityTypeBuilder<PfaAccountingPeriod> builder)
    {
        builder.ToTable("pfa_accounting_periods");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(p => p.Status).AsText();
        builder.HasIndex(p => new { p.PfaRegistrationId, p.Period }).IsUnique();
        builder.HasOne(p => p.PfaRegistration).WithMany().HasForeignKey(p => p.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(p => p.ClosedByUserId);
    }
}

internal sealed class PfaMonthCheckConfiguration : IEntityTypeConfiguration<PfaMonthCheck>
{
    public void Configure(EntityTypeBuilder<PfaMonthCheck> builder)
    {
        builder.ToTable("pfa_month_checks");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(c => c.Status).AsText();
        builder.Property(c => c.ReasonsJson).AsJson();
        // Un singur rezultat pe PFA și lună; pre-check-ul îl suprascrie (nu e dată fiscală, e o stare).
        builder.HasIndex(c => new { c.PfaRegistrationId, c.Period }).IsUnique();
        builder.HasIndex(c => c.Period);
        builder.RestrictToPfa(c => c.PfaRegistrationId);
    }
}

internal sealed class PeriodCorrectionConfiguration : IEntityTypeConfiguration<PeriodCorrection>
{
    public void Configure(EntityTypeBuilder<PeriodCorrection> builder)
    {
        builder.ToTable("period_corrections");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(c => c.ChangeJson).AsJson();
        builder.Property(c => c.Reason).HasMaxLength(1000).IsRequired();
        builder.HasIndex(c => new { c.PfaRegistrationId, c.Period });
        builder.RestrictToPfa(c => c.PfaRegistrationId);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(c => c.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(c => c.CreatedByUserId);
    }
}

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("audit_logs");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Entity).HasMaxLength(64).IsRequired();
        builder.Property(a => a.EntityId).HasMaxLength(128).IsRequired();
        builder.Property(a => a.Action).HasMaxLength(64).IsRequired();
        builder.Property(a => a.BeforeJson).AsJson();
        builder.Property(a => a.AfterJson).AsJson();
        builder.Property(a => a.Reason).HasMaxLength(1000);
        // Tabul „Istoric” al dosarului și auditul unei entități.
        builder.HasIndex(a => new { a.PfaRegistrationId, a.AtUtc });
        builder.HasIndex(a => new { a.Entity, a.EntityId });
        builder.RestrictToPfa(a => a.PfaRegistrationId);
        builder.RestrictToUser(a => a.UserId);
    }
}

internal sealed class BackgroundJobConfiguration : IEntityTypeConfiguration<BackgroundJob>
{
    public void Configure(EntityTypeBuilder<BackgroundJob> builder)
    {
        builder.ToTable("background_jobs");
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Type).AsText();
        builder.Property(j => j.Status).AsText();
        builder.Property(j => j.ParametersJson).AsJson();
        builder.Property(j => j.ResultJson).AsJson();
        builder.HasIndex(j => new { j.Status, j.CreatedAtUtc });
        builder.RestrictToDocument(j => j.FileDocumentId);
        builder.RestrictToUser(j => j.CreatedByUserId);
    }
}

internal sealed class LedgerEntryConfiguration : IEntityTypeConfiguration<LedgerEntry>
{
    public void Configure(EntityTypeBuilder<LedgerEntry> builder)
    {
        builder.ToTable("ledger_entries");
        builder.HasKey(e => e.Id);
        builder.Property<uint>("xmin").IsRowVersion();

        builder.Property(e => e.DocumentLabel).HasMaxLength(128).IsRequired();
        builder.Property(e => e.Source).AsText();
        builder.Property(e => e.ExternalId).HasMaxLength(128);
        builder.Property(e => e.Counterparty).HasMaxLength(256);
        builder.Property(e => e.Description).HasMaxLength(500).IsRequired();
        builder.Property(e => e.TransactionType).AsText();
        builder.Property(e => e.PaymentMethod).AsText();
        builder.Property(e => e.Amount).AsMoney();
        builder.Property(e => e.Currency).HasMaxLength(3).IsRequired();
        builder.Property(e => e.Category).HasMaxLength(64);
        builder.Property(e => e.DeductibilityType).HasConversion<string>().HasMaxLength(AccountingMapping.EnumLength);
        builder.Property(e => e.DeductiblePercent).HasPrecision(5, 2);
        builder.Property(e => e.DeductibleAmount).AsMoney();
        builder.Property(e => e.Status).AsText();
        builder.Property(e => e.AccountingPeriod).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(e => e.ReconciliationStatus).AsText();
        builder.Property(e => e.PersonalAmount).AsMoney();
        builder.Property(e => e.TaxableIncomeAmount).AsMoney();
        builder.Property(e => e.IncomeSource).AsText();
        builder.Property(e => e.FixedAssetReview).AsText();
        builder.Property(e => e.ProposedClassification).HasConversion<string>().HasMaxLength(AccountingMapping.EnumLength);
        builder.Ignore(e => e.IsCashMovement);
        builder.Ignore(e => e.BusinessAmount);
        builder.Ignore(e => e.NonDeductibleAmount);

        builder.HasIndex(e => new { e.PfaRegistrationId, e.Date });
        builder.HasIndex(e => e.SettlementGroupId).HasFilter("settlement_group_id IS NOT NULL");
        // O înregistrare blocată se stornează o singură dată; corecția următoare se face pe înlocuitoare.
        builder.HasIndex(e => e.StornoOfEntryId).IsUnique().HasFilter("storno_of_entry_id IS NOT NULL");
        builder.HasIndex(e => new { e.PfaRegistrationId, e.AccountingPeriod });
        // Importatorii sunt idempotenți prin (sursă, id extern) — B6.
        builder.HasIndex(e => new { e.Source, e.ExternalId }).IsUnique().HasFilter("external_id IS NOT NULL");

        builder.HasOne(e => e.PfaRegistration).WithMany().HasForeignKey(e => e.PfaRegistrationId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToDocument(e => e.SourceDocumentId);
        builder.HasOne<PlatformDocument>().WithMany().HasForeignKey(e => e.PlatformDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<BankTransaction>().WithMany().HasForeignKey(e => e.BankTransactionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<EFacturaMessage>().WithMany().HasForeignKey(e => e.EFacturaMessageId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(e => e.StornoOfEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(e => e.CorrectsEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PfaAccountingSetting>().WithMany().HasForeignKey(e => e.DeductibilitySettingId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ExpenseCategoryRule>().WithMany().HasForeignKey(e => e.DeductibilityRuleId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(e => e.CreatedByUserId);
    }
}

internal sealed class ExpenseDocumentConfiguration : IEntityTypeConfiguration<ExpenseDocument>
{
    public void Configure(EntityTypeBuilder<ExpenseDocument> builder)
    {
        builder.ToTable("expense_documents");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Merchant).HasMaxLength(256);
        builder.Property(d => d.MerchantCui).HasMaxLength(16);
        builder.Property(d => d.Total).AsMoney();
        builder.Property(d => d.ItemsJson).AsJson();
        builder.Property(d => d.Number).HasMaxLength(64);
        builder.Property(d => d.BeneficiaryCui).HasMaxLength(16);
        builder.Property(d => d.LinesJson).AsJson();
        builder.Property(d => d.PaymentOnReceipt).HasMaxLength(16);
        builder.Property(d => d.PersonalAmount).AsMoney();
        builder.Property(d => d.ContentSha256).HasMaxLength(64);
        builder.Property(d => d.IssuesJson).AsJson();
        builder.HasIndex(d => d.PfaRegistrationId);
        builder.HasIndex(d => new { d.PfaRegistrationId, d.ContentSha256 });
        builder.RestrictToPfa(d => d.PfaRegistrationId);
        builder.RestrictToDocument(d => d.DocumentId);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(d => d.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(d => d.UploadedByUserId);
    }
}

internal sealed class ZReportConfiguration : IEntityTypeConfiguration<ZReport>
{
    public void Configure(EntityTypeBuilder<ZReport> builder)
    {
        builder.ToTable("z_reports");
        builder.HasKey(z => z.Id);
        builder.Property(z => z.ZNumber).HasMaxLength(32).IsRequired();
        builder.Property(z => z.Total).AsMoney();
        builder.Property(z => z.TotalCash).AsMoney();
        builder.Property(z => z.TotalCard).AsMoney();
        builder.Property(z => z.RegisterSerial).HasMaxLength(32);
        builder.HasIndex(z => new { z.PfaRegistrationId, z.RegisterSerial, z.ZNumber, z.Date }).IsUnique().AreNullsDistinct(false).HasFilter("voided_at_utc IS NULL");
        builder.HasQueryFilter(z => z.VoidedAtUtc == null);
        builder.RestrictToUser(z => z.DeclaredByUserId);
        builder.RestrictToPfa(z => z.PfaRegistrationId);
        builder.RestrictToDocument(z => z.DocumentId);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(z => z.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class CashRegisterMonthConfiguration : IEntityTypeConfiguration<CashRegisterMonth>
{
    public void Configure(EntityTypeBuilder<CashRegisterMonth> builder)
    {
        builder.ToTable("cash_register_months");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(m => m.Cash).AsMoney();
        builder.HasIndex(m => new { m.PfaRegistrationId, m.Period }).IsUnique();
        builder.RestrictToPfa(m => m.PfaRegistrationId);
    }
}

internal sealed class CashRegisterMonthDocumentConfiguration : IEntityTypeConfiguration<CashRegisterMonthDocument>
{
    public void Configure(EntityTypeBuilder<CashRegisterMonthDocument> builder)
    {
        builder.ToTable("cash_register_month_documents");
        builder.HasKey(d => d.Id);
        builder.HasIndex(d => d.CashRegisterMonthId);
        builder.HasOne<CashRegisterMonth>().WithMany().HasForeignKey(d => d.CashRegisterMonthId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToDocument(d => d.DocumentId);
    }
}

internal sealed class PfaAssetConfiguration : IEntityTypeConfiguration<PfaAsset>
{
    public void Configure(EntityTypeBuilder<PfaAsset> builder)
    {
        builder.ToTable("pfa_assets");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.InventoryNumber).HasMaxLength(16).IsRequired();
        builder.Property(a => a.Name).HasMaxLength(500).IsRequired();
        builder.Property(a => a.Kind).AsText();
        builder.Property(a => a.Status).AsText();
        builder.Property(a => a.DocumentRef).HasMaxLength(256).IsRequired();
        builder.Property(a => a.SupplierName).HasMaxLength(256);
        builder.Property(a => a.EntryValue).AsMoney();
        builder.Property(a => a.DepreciationClassCode).HasMaxLength(32);
        builder.Property(a => a.Method).HasMaxLength(32).IsRequired();
        builder.Property(a => a.MonthlyDeductionCap).AsMoney();
        builder.Property(a => a.DisposalReason).HasMaxLength(500);
        builder.Ignore(a => a.IsComplete);
        builder.HasIndex(a => new { a.PfaRegistrationId, a.InventoryNumber }).IsUnique();
        // O plată devine cel mult un activ.
        builder.HasIndex(a => a.AcquisitionEntryId).IsUnique().HasFilter("acquisition_entry_id IS NOT NULL");
        builder.RestrictToPfa(a => a.PfaRegistrationId);
        builder.RestrictToDocument(a => a.DocumentId);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(a => a.AcquisitionEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(a => a.CreatedByUserId);
    }
}

internal sealed class FixedAssetRuleConfiguration : IEntityTypeConfiguration<FixedAssetRule>
{
    public void Configure(EntityTypeBuilder<FixedAssetRule> builder)
    {
        builder.ToTable("fixed_asset_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Threshold).AsMoney();
        builder.Property(r => r.DepreciationStart).AsText();
        builder.Property(r => r.ExcludedCategories).HasMaxLength(1000).IsRequired();
        builder.HasIndex(r => r.ValidFrom).IsUnique();
    }
}

internal sealed class TaxRuleConfiguration : IEntityTypeConfiguration<TaxRule>
{
    public void Configure(EntityTypeBuilder<TaxRule> builder)
    {
        builder.ToTable("tax_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.RuleType).HasMaxLength(AccountingMapping.EnumLength).IsRequired();
        builder.Property(r => r.Jurisdiction).HasMaxLength(2).IsRequired();
        builder.Property(r => r.LegalBasis).HasMaxLength(500).IsRequired();
        builder.Property(r => r.Rate).AsRate();
        builder.Property(r => r.Threshold).AsMoney();
        builder.Property(r => r.Formula).HasMaxLength(200);
        builder.Property(r => r.DeclarationCode).HasMaxLength(16);
        builder.Property(r => r.AnafFormVersion).HasMaxLength(64);
        builder.Property(r => r.ValidatorVersion).HasMaxLength(64);
        builder.Property(r => r.SupplierEntityKey).HasMaxLength(32);
        builder.Property(r => r.IncomeType).HasMaxLength(32);
        builder.HasIndex(r => new { r.RuleType, r.Jurisdiction, r.ValidFrom });
    }
}

internal sealed class DeclarationRectificationTaskConfiguration : IEntityTypeConfiguration<DeclarationRectificationTask>
{
    public void Configure(EntityTypeBuilder<DeclarationRectificationTask> builder)
    {
        builder.ToTable("declaration_rectification_tasks");
        builder.HasKey(t => t.Id);
        builder.Property(t => t.DiffJson).AsJson();
        builder.HasIndex(t => t.DeclarationId);
        builder.HasOne<Declaration>().WithMany().HasForeignKey(t => t.DeclarationId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DeclarationVersion>().WithMany().HasForeignKey(t => t.AcceptedVersionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DeclarationVersion>().WithMany().HasForeignKey(t => t.ResolvedByVersionId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class NonResidentPaymentConfiguration : IEntityTypeConfiguration<NonResidentPayment>
{
    public void Configure(EntityTypeBuilder<NonResidentPayment> builder)
    {
        builder.ToTable("non_resident_payments");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.SupplierLegalName).HasMaxLength(256).IsRequired();
        builder.Property(p => p.SupplierCountry).HasMaxLength(2).IsRequired();
        builder.Property(p => p.SupplierTaxId).HasMaxLength(32).IsRequired();
        builder.Property(p => p.GrossIncomeRon).AsMoney();
        builder.Property(p => p.IncomeType).HasMaxLength(32).IsRequired();
        builder.HasIndex(p => new { p.PfaRegistrationId, p.PaymentDate });
        // O înregistrare de comision e o singură plată.
        builder.HasIndex(p => p.LedgerEntryId).IsUnique().HasFilter("ledger_entry_id IS NOT NULL");
        // O factură de comision e un singur rând D100.
        builder.HasIndex(p => p.CommissionInvoiceId).IsUnique().HasFilter("ledger_entry_id IS NULL AND commission_invoice_id IS NOT NULL");
        builder.RestrictToPfa(p => p.PfaRegistrationId);
        builder.HasOne<BankTransaction>().WithMany().HasForeignKey(p => p.BankTransactionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(p => p.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PlatformDocument>().WithMany().HasForeignKey(p => p.CommissionInvoiceId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class NonResidentTaxDecisionConfiguration : IEntityTypeConfiguration<NonResidentTaxDecision>
{
    public void Configure(EntityTypeBuilder<NonResidentTaxDecision> builder)
    {
        builder.ToTable("non_resident_tax_decisions");
        builder.HasKey(d => d.Id);
        builder.Property(d => d.TaxRate).AsRate();
        builder.Property(d => d.TaxDue).AsMoney();
        builder.Property(d => d.ObligationCode).HasMaxLength(16).IsRequired();
        builder.Property(d => d.Status).AsText();
        builder.Property(d => d.Explanation).HasMaxLength(1000).IsRequired();
        builder.Property(d => d.ConfirmationReason).HasMaxLength(1000);
        // O decizie pe plată.
        builder.HasIndex(d => d.PaymentId).IsUnique();
        builder.HasOne<NonResidentPayment>().WithMany().HasForeignKey(d => d.PaymentId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(d => d.ConfirmedByUserId);
    }
}

internal sealed class CounterpartyClassificationRuleConfiguration : IEntityTypeConfiguration<CounterpartyClassificationRule>
{
    public void Configure(EntityTypeBuilder<CounterpartyClassificationRule> builder)
    {
        builder.ToTable("counterparty_classification_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.NameKey).HasMaxLength(256).IsRequired();
        builder.Property(r => r.Iban).HasMaxLength(34);
        builder.Property(r => r.Classification).AsText();
        builder.HasIndex(r => new { r.PfaRegistrationId, r.Incoming, r.NameKey });
        builder.RestrictToPfa(r => r.PfaRegistrationId);
        builder.RestrictToUser(r => r.CreatedByUserId);
    }
}

internal sealed class SupplierCategoryRuleConfiguration : IEntityTypeConfiguration<SupplierCategoryRule>
{
    public void Configure(EntityTypeBuilder<SupplierCategoryRule> builder)
    {
        builder.ToTable("supplier_category_rules");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.NameKey).HasMaxLength(256).IsRequired();
        builder.Property(r => r.Category).HasMaxLength(64).IsRequired();
        builder.HasIndex(r => new { r.PfaRegistrationId, r.NameKey }).IsUnique();
        builder.RestrictToPfa(r => r.PfaRegistrationId);
        builder.RestrictToUser(r => r.CreatedByUserId);
    }
}

internal sealed class PlatformInboxItemConfiguration : IEntityTypeConfiguration<PlatformInboxItem>
{
    public void Configure(EntityTypeBuilder<PlatformInboxItem> builder)
    {
        builder.ToTable("platform_inbox_items");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.FileName).HasMaxLength(500).IsRequired();
        builder.Property(i => i.FileHash).HasMaxLength(64).IsRequired();
        builder.Property(i => i.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(i => i.Status).AsText();
        builder.Property(i => i.MatchedBy).HasConversion<string>().HasMaxLength(AccountingMapping.EnumLength);
        builder.Property(i => i.Reason).HasMaxLength(1000);
        builder.Property(i => i.DetectedCui).HasMaxLength(16);
        builder.Property(i => i.Platform).HasConversion<string>().HasMaxLength(AccountingMapping.EnumLength);
        builder.Property(i => i.DocumentType).AsText();
        builder.Property(i => i.CommissionAmount).AsMoney();
        builder.HasIndex(i => i.Status);
        builder.HasIndex(i => i.FileHash);
        builder.RestrictToDocument(i => i.SourceDocumentId);
        builder.RestrictToPfa(i => i.PfaRegistrationId);
        builder.HasOne<PlatformDocument>().WithMany().HasForeignKey(i => i.PlatformDocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(i => i.UploadedByUserId);
        builder.RestrictToUser(i => i.ResolvedByUserId);
    }
}

internal sealed class RentalContractConfiguration : IEntityTypeConfiguration<RentalContract>
{
    public void Configure(EntityTypeBuilder<RentalContract> builder)
    {
        builder.ToTable("rental_contracts");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.OwnerName).HasMaxLength(256).IsRequired();
        builder.Property(c => c.OwnerCnpEncrypted).HasMaxLength(1024).IsRequired();
        builder.Property(c => c.ContractNumber).HasMaxLength(64).IsRequired();
        builder.Property(c => c.GrossRent).AsMoney();
        builder.Property(c => c.PaymentFrequency).HasMaxLength(16).IsRequired();
        builder.HasIndex(c => c.PfaRegistrationId);
        builder.RestrictToPfa(c => c.PfaRegistrationId);
        builder.HasOne<TaxRule>().WithMany().HasForeignKey(c => c.WithholdingRuleId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToDocument(c => c.ContractDocumentId);
    }
}

internal sealed class RentPaymentConfiguration : IEntityTypeConfiguration<RentPayment>
{
    public void Configure(EntityTypeBuilder<RentPayment> builder)
    {
        builder.ToTable("rent_payments");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.GrossAmount).AsMoney();
        builder.HasIndex(p => new { p.RentalContractId, p.PaymentDate });
        builder.HasOne<RentalContract>().WithMany().HasForeignKey(p => p.RentalContractId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(p => p.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AnnualTaxAnswersConfiguration : IEntityTypeConfiguration<AnnualTaxAnswers>
{
    public void Configure(EntityTypeBuilder<AnnualTaxAnswers> builder)
    {
        builder.ToTable("annual_tax_answers");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.AnafPrefilledNetIncome).AsMoney();
        builder.HasIndex(a => new { a.PfaRegistrationId, a.TaxYear }).IsUnique();
        builder.RestrictToPfa(a => a.PfaRegistrationId);
        builder.RestrictToUser(a => a.AnsweredByUserId);
    }
}

internal sealed class DepreciationLineConfiguration : IEntityTypeConfiguration<DepreciationLine>
{
    public void Configure(EntityTypeBuilder<DepreciationLine> builder)
    {
        builder.ToTable("depreciation_lines");
        builder.HasKey(l => l.Id);
        builder.Property(l => l.Amount).AsMoney();
        builder.Property(l => l.DeductibleAmount).AsMoney();
        builder.Property(l => l.Accumulated).AsMoney();
        builder.Property(l => l.Remaining).AsMoney();
        builder.Ignore(l => l.Period);
        builder.HasIndex(l => new { l.AssetId, l.Year, l.Month }).IsUnique();
        builder.HasIndex(l => new { l.PfaRegistrationId, l.Year, l.Month });
        builder.HasOne<PfaAsset>().WithMany().HasForeignKey(l => l.AssetId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToPfa(l => l.PfaRegistrationId);
    }
}

internal sealed class InventoryCountConfiguration : IEntityTypeConfiguration<InventoryCount>
{
    public void Configure(EntityTypeBuilder<InventoryCount> builder)
    {
        builder.ToTable("inventory_counts");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Reason).AsText();
        builder.Property(c => c.Status).AsText();
        builder.HasIndex(c => new { c.PfaRegistrationId, c.Date, c.Reason }).IsUnique();
        builder.HasMany(c => c.Items).WithOne().HasForeignKey(i => i.InventoryCountId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToPfa(c => c.PfaRegistrationId);
        builder.RestrictToDocument(c => c.SnapshotDocumentId);
        builder.RestrictToUser(c => c.FinalizedByUserId);
    }
}

internal sealed class InventoryItemConfiguration : IEntityTypeConfiguration<InventoryItem>
{
    public void Configure(EntityTypeBuilder<InventoryItem> builder)
    {
        builder.ToTable("inventory_items");
        builder.HasKey(i => i.Id);
        builder.Property(i => i.Category).AsText();
        builder.Property(i => i.Description).HasMaxLength(500).IsRequired();
        builder.Property(i => i.SystemValue).AsMoney();
        builder.Property(i => i.ConfirmedValue).AsMoney();
        builder.Property(i => i.SourceType).HasMaxLength(48);
        builder.Property(i => i.Status).AsText();
        builder.Property(i => i.Note).HasMaxLength(1000);
        builder.Ignore(i => i.Difference);
    }
}

internal sealed class AccountingYearConfiguration : IEntityTypeConfiguration<AccountingYear>
{
    public void Configure(EntityTypeBuilder<AccountingYear> builder)
    {
        builder.ToTable("accounting_years");
        builder.HasKey(y => y.Id);
        builder.Property(y => y.Status).AsText();
        builder.Property(y => y.RefJson).AsJson();
        builder.HasIndex(y => new { y.PfaRegistrationId, y.Year }).IsUnique();
        builder.RestrictToPfa(y => y.PfaRegistrationId);
        builder.RestrictToDocument(y => y.PackageDocumentId);
        builder.RestrictToUser(y => y.ClosedByUserId);
    }
}

internal sealed class ReconciliationExplanationConfiguration : IEntityTypeConfiguration<ReconciliationExplanation>
{
    public void Configure(EntityTypeBuilder<ReconciliationExplanation> builder)
    {
        builder.ToTable("reconciliation_explanations");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(e => e.Control).HasMaxLength(AccountingMapping.EnumLength).IsRequired();
        builder.Property(e => e.Note).HasMaxLength(1000).IsRequired();
        builder.HasIndex(e => new { e.PfaRegistrationId, e.Period, e.Control });
        builder.RestrictToPfa(e => e.PfaRegistrationId);
        builder.RestrictToUser(e => e.CreatedByUserId);
    }
}

internal sealed class LedgerMatchProposalConfiguration : IEntityTypeConfiguration<LedgerMatchProposal>
{
    public void Configure(EntityTypeBuilder<LedgerMatchProposal> builder)
    {
        builder.ToTable("ledger_match_proposals");
        builder.HasKey(p => p.Id);
        builder.HasIndex(p => new { p.PfaRegistrationId, p.BankTransactionId });
        builder.RestrictToPfa(p => p.PfaRegistrationId);
        builder.HasOne<BankTransaction>().WithMany().HasForeignKey(p => p.BankTransactionId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<LedgerEntry>().WithMany().HasForeignKey(p => p.LedgerEntryId).OnDelete(DeleteBehavior.Restrict);
        builder.RestrictToUser(p => p.ResolvedByUserId);
    }
}

internal sealed class FiscalReceiptConfiguration : IEntityTypeConfiguration<FiscalReceipt>
{
    public void Configure(EntityTypeBuilder<FiscalReceipt> builder)
    {
        builder.ToTable("fiscal_receipts");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.RegisterSerial).HasMaxLength(32).IsRequired();
        builder.Property(r => r.Number).HasMaxLength(32).IsRequired();
        builder.Property(r => r.Total).AsMoney();
        builder.Property(r => r.ExternalId).HasMaxLength(64);
        // Idempotența importului (spec flux contabil §3): serie + număr + dată.
        builder.HasIndex(r => new { r.PfaRegistrationId, r.RegisterSerial, r.Number, r.Date }).IsUnique();
        builder.HasIndex(r => new { r.PfaRegistrationId, r.Date });
        builder.RestrictToPfa(r => r.PfaRegistrationId);
        builder.HasOne<ZReport>().WithMany().HasForeignKey(r => r.ZReportId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AccountingPeriodSnapshotConfiguration : IEntityTypeConfiguration<AccountingPeriodSnapshot>
{
    public void Configure(EntityTypeBuilder<AccountingPeriodSnapshot> builder)
    {
        builder.ToTable("accounting_period_snapshots");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Period).HasMaxLength(AccountingMapping.PeriodLength).IsRequired();
        builder.Property(s => s.RjipJson).AsJson();
        builder.Property(s => s.RefJson).AsJson();
        builder.HasIndex(s => new { s.PfaRegistrationId, s.Period });
        builder.RestrictToPfa(s => s.PfaRegistrationId);
        builder.RestrictToDocument(s => s.RjipPdfDocumentId);
        builder.RestrictToUser(s => s.CreatedByUserId);
    }
}

