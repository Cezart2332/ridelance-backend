using System.Text.Json;
using Application.Abstractions.Authentication;
using Application.FiscalEstimates;
using Application.FiscalProfiles;
using Domain.Accounting;
using Domain.FiscalEstimates;
using Domain.FiscalProfiles;
using Domain.PfaRegistrations;
using Domain.Users;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.FiscalEstimates;

/// <summary>Coloanele fiscale din „Clienți PFA”: date contabile, nu API-ul platformelor.</summary>
public sealed class FiscalOverviewTests : IDisposable
{
    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());
    private readonly User _staff = new() { Id = Guid.NewGuid(), Role = UserRole.Admin };

    public FiscalOverviewTests() => _db.Users.Add(_staff);

    [Fact]
    public async Task Figures_come_from_documents_and_registers_not_from_the_api()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Completed, """{"pensioner":"no","student":"no","employedFullTime":"no"}""");
        // Ce a citit API-ul Bolt și estimarea clientului: nu intră în fișa contabilă.
        _db.PfaMonthlyIncomes.Add(new PfaMonthlyIncome { Id = Guid.NewGuid(), PfaRegistrationId = pfa, Year = 2026, Month = 9, VenitBolt = 99_999 });
        AddRun(pfa, new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), income: 10_000, cas: 0);
        // Septembrie: raport Bolt 10.000 brut (din care 2.000 numerar, 100 rambursări) și factura de comision de 2.500.
        AddDocument(pfa, "2026-09", PlatformDocumentType.PlatformReport, amount: 10_000, commission: 2_500, cash: 2_000, refunds: 100);
        AddDocument(pfa, "2026-09", PlatformDocumentType.CommissionInvoice, commission: 2_500);
        // Payout-ul decontat e același venit; Z-ul de 2.300 adaugă doar ce trece de numerarul din raport.
        AddEntry(pfa, new DateOnly(2026, 10, 2), LedgerSource.Bolt, 5_400, platformDocument: Guid.NewGuid());
        AddEntry(pfa, new DateOnly(2026, 9, 20), LedgerSource.CashZ, 2_300);
        AddEntry(pfa, new DateOnly(2026, 9, 21), LedgerSource.Bank, 700);
        AddEntry(pfa, new DateOnly(2026, 9, 22), LedgerSource.Bank, -1_000, deductible: 600);
        await _db.SaveChangesAsync();

        FiscalOverviewRow row = (await List()).Single();

        row.GrossIncome.ShouldBe(9_900 + 300 + 700);
        row.Expenses.ShouldBe(2_500 + 600);
        row.NetIncome.ShouldBe(7_800);
        (row.Cas, row.Cass, row.IncomeTax, row.TotalTaxes).ShouldBe((0m, 2_430m, 702m, 3_132m));
        row.Stale.ShouldBeFalse();
    }

    [Fact]
    public async Task Api_income_alone_leaves_the_row_empty()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Completed, """{"pensioner":"yes","employment":"none"}""");
        _db.PfaMonthlyIncomes.Add(new PfaMonthlyIncome { Id = Guid.NewGuid(), PfaRegistrationId = pfa, Year = 2026, Month = 9, VenitBolt = 3_514.72m });
        AddRun(pfa, new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), income: 10_000, cas: 0);
        await _db.SaveChangesAsync();

        FiscalOverviewRow row = (await List()).Single();

        row.ProfileLabel.ShouldBe("Pensionar");
        row.GrossIncome.ShouldBeNull();
        row.NetIncome.ShouldBeNull();
        row.Cass.ShouldBeNull();
        row.TotalTaxes.ShouldBeNull();
    }

    [Fact]
    public async Task An_unconfirmed_document_does_not_count_and_a_prior_month_replaces_the_month()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Completed, "{}");
        AddDocument(pfa, "2026-09", PlatformDocumentType.PlatformReport, amount: 8_000, status: PlatformDocumentStatus.NeedsReview);
        AddDocument(pfa, "2026-03", PlatformDocumentType.PlatformReport, amount: 5_000);
        _db.PfaPriorPeriodMonths.Add(new PfaPriorPeriodMonth { Id = Guid.NewGuid(), PfaRegistrationId = pfa, Year = 2026, Month = 3, Income = 4_000, Expenses = 1_500 });
        await _db.SaveChangesAsync();

        FiscalOverviewRow row = (await List()).Single();

        row.GrossIncome.ShouldBe(4_000m);
        row.Expenses.ShouldBe(1_500m);
        row.NetIncome.ShouldBe(2_500m);
    }

    [Fact]
    public async Task A_platform_payout_is_not_added_to_its_report_but_counts_without_one()
    {
        var withReport = Guid.NewGuid();
        AddProfile(withReport, PfaTaxProfileStatus.Draft, "{}");
        AddDocument(withReport, "2026-09", PlatformDocumentType.PlatformReport, amount: 5_000);
        AddEntry(withReport, new DateOnly(2026, 10, 3), LedgerSource.Bolt, 3_700);
        var without = Guid.NewGuid();
        AddProfile(without, PfaTaxProfileStatus.Draft, "{}");
        AddEntry(without, new DateOnly(2026, 10, 3), LedgerSource.Bolt, 3_700);
        await _db.SaveChangesAsync();

        IReadOnlyList<FiscalOverviewRow> rows = await List();

        rows.Single(r => r.PfaId == withReport).GrossIncome.ShouldBe(5_000m);
        rows.Single(r => r.PfaId == without).GrossIncome.ShouldBe(3_700m);
    }

    [Fact]
    public async Task Without_a_confirmed_profile_there_is_income_but_no_taxes()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Draft, "{}");
        AddDocument(pfa, "2026-09", PlatformDocumentType.PlatformReport, amount: 1_000);
        await _db.SaveChangesAsync();

        FiscalOverviewRow row = (await List()).Single();

        row.GrossIncome.ShouldBe(1_000m);
        row.TotalTaxes.ShouldBeNull();
    }

    [Fact]
    public async Task The_staff_card_shows_accounting_figures_without_projection()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Completed, "{}");
        AddRun(pfa, new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), income: 10_000, cas: 0);
        AddDocument(pfa, "2026-09", PlatformDocumentType.PlatformReport, amount: 3_514.72m);
        AddDocument(pfa, "2026-09", PlatformDocumentType.CommissionInvoice, commission: 878.68m);
        await _db.SaveChangesAsync();

        EstimatedTaxesResponse card = await EstimatedTaxesMapping.BuildAsync(_db, pfa, 2026, staff: true, CancellationToken.None, new TaxYearParametersProvider());

        card.Accounting.ShouldBe(new AccountingFiguresResponse(3_514.72m, 878.68m, 2_636.04m));
        card.Projection.ShouldBeNull();
        card.Runs.ShouldBeNull();
        card.Components!.Select(c => c.Component).ShouldBe([TaxComponents.Cas, TaxComponents.Cass, TaxComponents.IncomeTax]);
        card.Components!.Select(c => c.Amount).ShouldBe([0m, 2_430m, 237m]);
        card.Reserve!.Total.ShouldBe(2_667m);
        card.Reserve.Weekly.ShouldBeNull();
        card.Thresholds!.IncomeYtd.ShouldBe(3_514.72m);
    }

    [Fact]
    public async Task The_staff_card_without_documents_says_so()
    {
        var pfa = Guid.NewGuid();
        AddProfile(pfa, PfaTaxProfileStatus.Completed, "{}");
        AddRun(pfa, new DateTime(2026, 10, 1, 8, 0, 0, DateTimeKind.Utc), income: 10_000, cas: 0);
        await _db.SaveChangesAsync();

        EstimatedTaxesResponse card = await EstimatedTaxesMapping.BuildAsync(_db, pfa, 2026, staff: true, CancellationToken.None, new TaxYearParametersProvider());

        card.Status.ShouldBe(TaxStatuses.InsufficientData);
        card.Reserve!.Total.ShouldBeNull();
        card.Components!.ShouldAllBe(c => c.Amount == null && c.ReasonCode == TaxReasons.NoAccountingData);
    }

    [Fact]
    public async Task Profile_without_a_run_has_no_figures()
    {
        AddProfile(Guid.NewGuid(), PfaTaxProfileStatus.Draft, "{}");
        await _db.SaveChangesAsync();

        FiscalOverviewRow row = (await List()).Single();

        row.ProfileStatus.ShouldBe("DRAFT");
        row.ProfileLabel.ShouldBeNull();
        row.GrossIncome.ShouldBeNull();
        row.TotalTaxes.ShouldBeNull();
    }

    [Fact]
    public async Task Thresholds_come_from_the_year_parameters()
    {
        FiscalOverviewDto overview = (await new ListFiscalOverviewQueryHandler(_db, new TaxYearParametersProvider(), new FixedUser(_staff.Id))
            .Handle(new ListFiscalOverviewQuery(2026), CancellationToken.None)).Value;

        overview.Thresholds.ShouldBe(new FiscalThresholds(48_600, 97_200, 24_300, 291_600, 395_000));
    }

    [Theory]
    [InlineData("""{"pensioner":"yes","student":"no","employedFullTime":"yes"}""", "Pensionar · Angajat")]
    [InlineData("""{"employment":"full","salaryAboveCassMin":"yes","pensioner":"no"}""", "Angajat")]
    [InlineData("""{"employment":"part","salaryAboveCassMin":"no","pensioner":"no"}""", "Standard")]
    [InlineData("""{"student":"yes","pensioner":"no"}""", "Student")]
    [InlineData("""{"pensioner":"no","student":"no","employedFullTime":"no"}""", "Standard")]
    [InlineData("nu e json", "Standard")]
    public void Profile_label_names_the_situation_that_changes_the_taxes(string answers, string label) =>
        FiscalProfileLabels.Of(answers).ShouldBe(label);

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Accountant_sees_only_assigned_clients()
    {
        _staff.Role = UserRole.Contabil;
        var assigned = Guid.NewGuid();
        var other = Guid.NewGuid();
        var runOnly = Guid.NewGuid();
        AddProfile(assigned, PfaTaxProfileStatus.Completed, "{}");
        AddProfile(other, PfaTaxProfileStatus.Completed, "{}");
        _db.PfaRegistrations.Local.Single(p => p.Id == other).AssignedContabilId = Guid.NewGuid();
        AddPfa(runOnly, Guid.NewGuid());
        AddRun(runOnly, DateTime.UtcNow, 1000, 0);
        await _db.SaveChangesAsync();

        (await List()).Select(row => row.PfaId).ShouldBe([assigned]);
    }

    [Fact]
    public async Task Admin_sees_all_open_accounts_but_excludes_closed_accounts()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var closed = Guid.NewGuid();
        AddProfile(first, PfaTaxProfileStatus.Draft, "{}");
        AddProfile(second, PfaTaxProfileStatus.Completed, "{}");
        AddProfile(closed, PfaTaxProfileStatus.Completed, "{}");
        _db.PfaRegistrations.Local.Single(p => p.Id == second).AssignedContabilId = Guid.NewGuid();
        _db.PfaRegistrations.Local.Single(p => p.Id == closed).User.DeletedAtUtc = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        (await List()).Select(row => row.PfaId).ShouldBe([first, second], ignoreOrder: true);
    }

    private async Task<IReadOnlyList<FiscalOverviewRow>> List() =>
        (await new ListFiscalOverviewQueryHandler(_db, new TaxYearParametersProvider(), new FixedUser(_staff.Id)).Handle(new ListFiscalOverviewQuery(2026), CancellationToken.None)).Value.Rows;

    private void AddProfile(Guid pfa, PfaTaxProfileStatus status, string answers)
    {
        AddPfa(pfa, _staff.Id);
        _db.PfaTaxProfiles.Add(new PfaTaxProfile { Id = Guid.NewGuid(), PfaRegistrationId = pfa, TaxYear = 2026, Status = status, AnswersJson = answers });
    }

    private void AddPfa(Guid id, Guid accountant)
    {
        var owner = new User { Id = Guid.NewGuid(), Email = $"{id}@example.test" };
        _db.Users.Add(owner);
        _db.PfaRegistrations.Add(new PfaRegistration { Id = id, UserId = owner.Id, User = owner, AssignedContabilId = accountant });
    }

    private sealed class FixedUser(Guid id) : IUserContext
    {
        public Guid UserId => id;
    }

    private void AddDocument(
        Guid pfa, string period, PlatformDocumentType type, decimal? amount = null, decimal? commission = null, decimal? cash = null,
        decimal refunds = 0, PlatformDocumentStatus status = PlatformDocumentStatus.Confirmed)
    {
        var document = new PlatformDocument
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfa,
            Period = period,
            Platform = Platform.Bolt,
            DocumentType = type,
            FileHash = Guid.NewGuid().ToString("N"),
            Status = status,
        };
        _db.PlatformDocuments.Add(document);
        _db.DocumentExtractions.Add(new DocumentExtraction
        {
            Id = Guid.NewGuid(),
            PlatformDocumentId = document.Id,
            Version = 1,
            IsCurrent = true,
            Currency = "RON",
            Amount = amount,
            CommissionAmount = commission,
            CashAmount = cash ?? (amount is null ? null : 0),
            OtherAmountsJson = refunds == 0 ? "[]" : JsonSerializer.Serialize(new[] { new { label = "Rambursări clienți", amount = refunds } }),
        });
    }

    private void AddEntry(Guid pfa, DateOnly date, LedgerSource source, decimal amount, decimal? deductible = null, Guid? platformDocument = null) =>
        _db.LedgerEntries.Add(new LedgerEntry
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfa,
            Date = date,
            AccountingPeriod = date.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture),
            Source = source,
            Amount = amount,
            DeductibleAmount = deductible,
            PlatformDocumentId = platformDocument,
            SettlementGroupId = platformDocument is null ? null : Guid.NewGuid(),
            BankTransactionId = platformDocument is null ? null : Guid.NewGuid(),
            TransactionType = amount > 0 ? LedgerTransactionType.Income : LedgerTransactionType.Expense,
            PaymentMethod = source == LedgerSource.CashZ ? PaymentMethod.Cash : PaymentMethod.Bank,
            Description = "x",
            DocumentLabel = "x",
        });

    private void AddRun(Guid pfa, DateTime createdAt, decimal income, decimal cas, bool stale = false)
    {
        var snapshot = new FinancialSnapshot(
            Guid.NewGuid(), new DateOnly(2026, 9, 30), 2026, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1),
            [.. Enumerable.Range(1, 12).Select(month => new MonthFigures(month, income, 2_000))], 0);
        var run = new FiscalEstimateRun
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfa,
            TaxYear = 2026,
            AsOf = snapshot.AsOf,
            SnapshotJson = JsonSerializer.Serialize(snapshot, FiscalProfileService.Json),
            Status = TaxStatuses.Estimated,
            Stale = stale,
            CreatedAtUtc = createdAt,
        };
        run.Calculations.Add(new FiscalCalculation { Id = Guid.NewGuid(), RunId = run.Id, Component = TaxComponents.Cas, Status = TaxStatuses.Estimated, Amount = cas });
        run.Calculations.Add(new FiscalCalculation { Id = Guid.NewGuid(), RunId = run.Id, Component = TaxComponents.Cass, Status = TaxStatuses.Estimated, Amount = 7_200 });
        run.Calculations.Add(new FiscalCalculation { Id = Guid.NewGuid(), RunId = run.Id, Component = TaxComponents.IncomeTax, Status = TaxStatuses.Estimated, Amount = 6_480 });
        _db.FiscalEstimateRuns.Add(run);
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
