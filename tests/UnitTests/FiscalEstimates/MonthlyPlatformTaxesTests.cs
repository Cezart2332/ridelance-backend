using Application.Accounting.Declarations;
using Application.Accounting.NonResident;
using Application.Accounting.Tax;
using Application.FiscalEstimates;
using Domain.Accounting;
using Domain.Documents;
using Domain.PfaRegistrations;
using Domain.Taxes;
using Domain.Users;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.FiscalEstimates;

/// <summary>Taxele lunare: suma reală pe lunile încheiate, estimarea pe luna curentă și unde nu există încă nimic real.</summary>
public sealed class MonthlyPlatformTaxesTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 5);

    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());
    private readonly Guid _pfa = Guid.NewGuid();

    public MonthlyPlatformTaxesTests()
    {
        var user = new User { Id = Guid.NewGuid(), Email = "client@example.test" };
        _db.PfaRegistrations.Add(new PfaRegistration { Id = _pfa, UserId = user.Id, User = user, FullName = "Ion Popescu", Cui = "12345674" });
        _db.SaveChanges();
    }

    [Fact]
    public async Task A_past_month_shows_exactly_the_declared_amount_and_the_current_one_stays_estimated()
    {
        Declare(DeclarationType.D301, 11, 187m, DeclarationStatus.Submitted);
        Declare(DeclarationType.D100, 11, 18m, DeclarationStatus.Generated);

        MonthlyTaxesResponse taxes = await Load(Month(11, 1_000, 600), Month(12, 500, 200));

        taxes.Months.ShouldBe([
            new MonthlyTaxesRow(
                11,
                new MonthlyTaxAmount(187m, MonthlyTaxSource.Declaration, ClientDeclarationState.Submitted),
                new MonthlyTaxAmount(18m, MonthlyTaxSource.Declaration, ClientDeclarationState.InPreparation)),
            new MonthlyTaxesRow(12, new MonthlyTaxAmount(105m, MonthlyTaxSource.Estimate), new MonthlyTaxAmount(4m, MonthlyTaxSource.Estimate)),
        ]);
        taxes.Vat.ShouldBe(new MonthlyTaxTotal(292m, 105m));
        taxes.NonResidentTax.ShouldBe(new MonthlyTaxTotal(22m, 4m));
    }

    [Fact]
    public async Task A_past_month_without_a_declaration_or_reports_stays_marked_as_an_estimate()
    {
        MonthlyTaxesResponse taxes = await Load(Month(11, 1_000, 600));

        taxes.Months[0].Vat.ShouldBe(new MonthlyTaxAmount(210m, MonthlyTaxSource.Estimate));
        taxes.Months[0].NonResidentTax.ShouldBe(new MonthlyTaxAmount(12m, MonthlyTaxSource.Estimate));
        // Decembrie nu are încă nimic: fără sumă, nu 0 inventat.
        taxes.Months[1].Vat.ShouldBe(MonthlyTaxAmount.Nothing);
        MonthlyPlatformTaxes.AllReal(taxes, 11, 11).ShouldBeFalse();
    }

    [Fact]
    public async Task The_current_month_is_an_estimate_even_with_an_amount_entered_for_it()
    {
        Owe(TaxObligationType.TvaIntracomunitar, 12, 999m, TaxObligationStatus.DePlata);

        (await Load(Month(12, 500, 0))).Months.ShouldHaveSingleItem().Vat.ShouldBe(new MonthlyTaxAmount(105m, MonthlyTaxSource.Estimate));
    }

    [Fact]
    public async Task The_latest_version_wins_a_draft_does_not_and_the_accountants_entry_fills_the_gap()
    {
        Declaration d301 = Declare(DeclarationType.D301, 10, 200m, DeclarationStatus.Accepted);
        Version(d301, 2, 215m, DeclarationStatus.Rejected);
        Declare(DeclarationType.D301, 9, 77m, DeclarationStatus.Draft);
        Owe(TaxObligationType.TvaIntracomunitar, 10, 1m, TaxObligationStatus.Platita);
        Owe(TaxObligationType.TaxaNerezident, 10, 13.5m, TaxObligationStatus.Platita);

        MonthlyTaxesResponse taxes = await Load(Month(9, 100, 0), Month(10, 1_000, 600));

        taxes.Months[0].Vat.ShouldBe(new MonthlyTaxAmount(21m, MonthlyTaxSource.Estimate));
        taxes.Months[1].Vat.ShouldBe(new MonthlyTaxAmount(215m, MonthlyTaxSource.Declaration, ClientDeclarationState.WithAccountant));
        taxes.Months[1].NonResidentTax.ShouldBe(new MonthlyTaxAmount(13.5m, MonthlyTaxSource.Declaration, ClientDeclarationState.Submitted));
    }

    [Fact]
    public async Task Another_pfa_or_year_does_not_leak_in()
    {
        Declare(DeclarationType.D301, 11, 500m, DeclarationStatus.Submitted, pfa: Guid.NewGuid());
        Declare(DeclarationType.D301, 11, 600m, DeclarationStatus.Submitted, year: 2025);

        (await Load(Month(11, 1_000, 0))).Months[0].Vat.Source.ShouldBe(MonthlyTaxSource.Estimate);
    }

    /// <summary>Documentele lunii confirmate, declarația negenerată: același calcul ca al contabilului, nu estimarea din curse.</summary>
    [Fact]
    public async Task Confirmed_reports_give_the_real_amount_before_the_declaration_exists()
    {
        Rules();
        Documents(11, commission: 1_000m);
        await _db.SaveChangesAsync();
        await NonResidentSync.SyncAsync(_db, _pfa, CancellationToken.None);

        MonthlyTaxesResponse taxes = await Load(Month(11, 1_234, 1_234));

        taxes.Months[0].Vat.ShouldBe(new MonthlyTaxAmount(210m, MonthlyTaxSource.Report));
        taxes.Months[0].NonResidentTax.ShouldBe(new MonthlyTaxAmount(20m, MonthlyTaxSource.Report));
        MonthlyPlatformTaxes.AllReal(taxes, 11, 11).ShouldBeTrue();
    }

    [Fact]
    public async Task Without_the_nonresident_decision_only_the_vat_is_real()
    {
        Rules();
        Documents(11, commission: 1_000m);

        MonthlyTaxesResponse taxes = await Load(Month(11, 1_234, 1_234));

        taxes.Months[0].Vat.Source.ShouldBe(MonthlyTaxSource.Report);
        taxes.Months[0].NonResidentTax.ShouldBe(new MonthlyTaxAmount(24.68m, MonthlyTaxSource.Estimate));
    }

    [Fact]
    public async Task An_unconfirmed_invoice_keeps_the_month_estimated()
    {
        Rules();
        Documents(11, commission: 1_000m, invoice: PlatformDocumentStatus.PendingConfirmation);

        (await Load(Month(11, 1_234, 1_234))).Months[0].Vat.ShouldBe(new MonthlyTaxAmount(259.14m, MonthlyTaxSource.Estimate));
    }

    [Fact]
    public async Task The_correction_is_the_difference_between_real_and_estimated()
    {
        Declare(DeclarationType.D301, 11, 187m, DeclarationStatus.Submitted);
        FinancialSnapshot snapshot = Snapshot(Month(11, 1_000, 600), Month(12, 500, 200));

        MonthlyPlatformTaxes.Correction(snapshot, await Load(Month(11, 1_000, 600), Month(12, 500, 200))).ShouldBe((-23m, 0m));
    }

    [Theory]
    [InlineData(2026, 11, true)]
    [InlineData(2026, 12, false)]
    [InlineData(2025, 12, true)]
    [InlineData(2027, 1, false)]
    public void Only_finished_months_are_past(int year, int month, bool past) =>
        MonthlyPlatformTaxes.IsPast(year, month, Today).ShouldBe(past);

    public void Dispose() => _db.Dispose();

    private static MonthFigures Month(int month, decimal commission, decimal bolt) => new(month, commission * 4, commission, commission, bolt);

    private static FinancialSnapshot Snapshot(params MonthFigures[] months) =>
        new(Guid.NewGuid(), Today, 2026, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1), months, 0);

    private async Task<MonthlyTaxesResponse> Load(params MonthFigures[] months)
    {
        await _db.SaveChangesAsync();
        return await MonthlyPlatformTaxes.LoadAsync(_db, _pfa, Snapshot(months), Today, CancellationToken.None);
    }

    private Declaration Declare(DeclarationType type, int month, decimal amount, DeclarationStatus status, Guid? pfa = null, int year = 2026)
    {
        var declaration = new Declaration { Id = Guid.NewGuid(), PfaRegistrationId = pfa ?? _pfa, Period = $"{year}-{month:D2}", Type = type };
        _db.Declarations.Add(declaration);
        Version(declaration, 1, amount, status);
        return declaration;
    }

    private void Version(Declaration declaration, int number, decimal amount, DeclarationStatus status) =>
        _db.DeclarationVersions.Add(new DeclarationVersion { Id = Guid.NewGuid(), DeclarationId = declaration.Id, VersionNo = number, Amount = amount, Status = status });

    private void Owe(TaxObligationType type, int month, decimal amount, TaxObligationStatus status) =>
        _db.TaxObligations.Add(new TaxObligation { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Type = type, PeriodYear = 2026, PeriodMonth = month, AmountDue = amount, Status = status });

    private void Rules()
    {
        _db.SupplierTaxProfiles.Add(new SupplierTaxProfile
        {
            Id = Guid.NewGuid(),
            SupplierName = "Bolt Operations OÜ",
            Country = "EE",
            VatId = "EE102090374",
            D100Rate = 2,
            D100RateConfirmed = true,
            ValidFrom = new DateOnly(2025, 1, 1),
            ResidenceCertValidFrom = new DateOnly(2026, 1, 1),
            ResidenceCertValidTo = new DateOnly(2026, 12, 31),
        });
        _db.VatRates.Add(new VatRate { Id = Guid.NewGuid(), Rate = 21, ValidFrom = new DateOnly(2025, 8, 1) });
        _db.TaxRules.AddRange(TaxRuleSeed.Rules);
        Setting(PfaAccountingSettingKeys.Art317, "true");
        Setting(PfaAccountingSettingKeys.Platforms, "[\"BOLT\"]");
    }

    private void Setting(string key, string value) => _db.PfaAccountingSettings.Add(new PfaAccountingSetting
    {
        Id = Guid.NewGuid(),
        PfaRegistrationId = _pfa,
        Key = key,
        ValueJson = value,
        ValidFrom = new DateOnly(2026, 1, 1),
    });

    private void Documents(int month, decimal commission, PlatformDocumentStatus invoice = PlatformDocumentStatus.Confirmed)
    {
        Add(month, PlatformDocumentType.CommissionInvoice, invoice, commission, commission);
        Add(month, PlatformDocumentType.PlatformReport, PlatformDocumentStatus.Confirmed, commission * 4, commission);
    }

    private void Add(int month, PlatformDocumentType type, PlatformDocumentStatus status, decimal amount, decimal commission)
    {
        var start = new DateOnly(2026, month, 1);
        DateOnly end = start.AddMonths(1).AddDays(-1);
        var file = new Document { Id = Guid.NewGuid(), OriginalFileName = $"{type}.pdf", ContentType = "application/pdf", Origin = DocumentOrigin.AccountingUpload };
        var document = new PlatformDocument
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = _pfa,
            Period = $"2026-{month:D2}",
            Platform = Platform.Bolt,
            DocumentType = type,
            SourceDocumentId = file.Id,
            FileHash = Guid.NewGuid().ToString("N"),
            Status = status,
        };
        _db.Documents.Add(file);
        _db.PlatformDocuments.Add(document);
        _db.DocumentExtractions.Add(new DocumentExtraction
        {
            Id = Guid.NewGuid(),
            PlatformDocumentId = document.Id,
            Version = 1,
            IsCurrent = true,
            SupplierName = "Bolt Operations OÜ",
            SupplierCountry = "EE",
            SupplierVatId = "EE102090374",
            InvoiceNumber = $"EE-{month}",
            InvoiceDate = end,
            PeriodFrom = start,
            PeriodTo = end,
            TaxPointDate = end,
            Currency = "RON",
            Amount = amount,
            CommissionAmount = commission,
        });
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
