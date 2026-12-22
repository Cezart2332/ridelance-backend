using Application.Abstractions.Authentication;
using Application.FiscalEstimates;
using Application.PfaDashboard;
using Domain.Accounting;
using Domain.Bolt;
using Domain.FiscalProfiles;
using Domain.PfaRegistrations;
using Domain.Uber;
using Domain.Users;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.FiscalEstimates;

/// <summary>Cardurile de taxe ale clientului: netul e după comision, iar cele două carduri au aceeași regulă.</summary>
public sealed class ClientTaxCardTests : IDisposable
{
    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());
    private readonly User _user = new() { Id = Guid.NewGuid(), Email = "client@example.test" };
    private readonly PfaRegistration _pfa;

    public ClientTaxCardTests()
    {
        _pfa = new PfaRegistration { Id = Guid.NewGuid(), UserId = _user.Id, User = _user, OnboardingCompletedAtUtc = new DateTime(2026, 10, 31, 22, 0, 0, DateTimeKind.Utc) };
        _db.Users.Add(_user);
        _db.PfaRegistrations.Add(_pfa);
        _db.PfaTaxProfiles.Add(new PfaTaxProfile
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = _pfa.Id,
            TaxYear = 2026,
            Status = PfaTaxProfileStatus.Completed,
            PfaRegisteredOn = new DateOnly(2026, 11, 1),
            AnswersJson = """{"pensioner":"no","student":"no","employedFullTime":"no"}""",
        });
    }

    /// <summary>Noiembrie, 3.514,72 lei brut Bolt: clientul din sesizare, cu comisionul scăzut.</summary>
    [Fact]
    public async Task The_card_shows_the_taxes_so_far_and_for_the_whole_year()
    {
        Bolt(3_514.72m, 878.68m);

        EstimatedTaxesResponse card = await Card();

        card.ToDate.ShouldBe(new EstimatedTaxesColumnResponse(3_514.72m, 878.68m, 2_636.04m, 0, 2_430, 237.24m, 184.52m, 2_869.33m, 24_300, 17.57m));
        // 30 de zile de activitate, 30 rămase: anul întreg e dublul.
        card.FullYear.ShouldBe(new EstimatedTaxesColumnResponse(7_029.44m, 1_757.36m, 5_272.08m, 0, 2_430, 474.49m, 369.05m, 3_308.69m, 24_300, 35.15m));
        card.Reserve!.Total.ShouldBe(3_308.69m);
    }

    [Fact]
    public async Task The_profit_card_shows_the_same_taxes_to_date_and_net_is_after_commission()
    {
        Bolt(3_514.72m, 878.68m);
        EstimatedTaxesResponse card = await Card();

        PfaDashboardSummaryResponse summary = await Summary();

        summary.Kpis.NetEarnings.Value.ShouldBe(2_636.04m);
        summary.Kpis.PlatformFees.Value.ShouldBe(878.68m);
        PfaRealProfitResponse profit = summary.RealProfit!;
        profit.EstimatedTaxes.ShouldBe(2_869.33m);
        profit.EstimatedTaxes.ShouldBe(card.ToDate!.Total!.Value);
        // Minimul de CASS al anului e mai mare decât netul de până acum.
        profit.Value.ShouldBe(-233.29m);
    }

    /// <summary>O perioadă mai scurtă ia din taxele de până azi partea netului ei.</summary>
    [Fact]
    public async Task A_shorter_period_takes_its_part_of_the_taxes_to_date()
    {
        Bolt(30_000m, 7_500m);
        Bolt(10_000m, 2_500m, day: 20);
        EstimatedTaxesResponse card = await Card();

        decimal total = card.ToDate!.Total!.Value;
        (await Summary()).RealProfit!.EstimatedTaxes.ShouldBe(total);
        (await Summary(from: 15)).RealProfit!.EstimatedTaxes.ShouldBe(total / 4);
    }

    /// <summary>Declarația lunii ajunge în coloane, în rezervă și în „Situație financiară”; API-ul o trimite ca text.</summary>
    [Fact]
    public async Task A_declared_month_replaces_its_estimate_everywhere()
    {
        Bolt(3_514.72m, 878.68m);
        foreach ((DeclarationType type, decimal amount) in new[] { (DeclarationType.D301, 190m), (DeclarationType.D100, 18m) })
        {
            var declaration = new Declaration { Id = Guid.NewGuid(), PfaRegistrationId = _pfa.Id, Period = "2026-11", Type = type };
            _db.Declarations.Add(declaration);
            _db.DeclarationVersions.Add(new DeclarationVersion { Id = Guid.NewGuid(), DeclarationId = declaration.Id, VersionNo = 1, Amount = amount, Status = DeclarationStatus.Submitted });
        }

        EstimatedTaxesResponse card = await Card();

        // Estimarea era 184,52 + 17,57: diferența de 5,91 intră și în anul întreg, și în rezervă.
        (card.ToDate!.Vat, card.ToDate.NonResidentTax, card.ToDate.Total).ShouldBe((190m, 18m, 2_875.24m));
        (card.FullYear!.Vat, card.FullYear.NonResidentTax, card.FullYear.Total).ShouldBe((374.53m, 35.58m, 3_314.60m));
        (card.Reserve!.Total, card.Reserve.Weekly).ShouldBe((3_314.60m, 662.92m));
        PfaRealProfitResponse profit = (await Summary()).RealProfit!;
        (profit.AnnualTaxes, profit.MonthlyTaxes, profit.MonthlyTaxesReal).ShouldBe((2_667.24m, 208m, true));
        // Cu filtru pe o platformă nu mai e luna întreagă: partea ei, fără eticheta de sumă reală.
        (await Summary(platform: "bolt")).RealProfit!.MonthlyTaxesReal.ShouldBeFalse();

        string json = System.Text.Json.JsonSerializer.Serialize(card.Monthly, System.Text.Json.JsonSerializerOptions.Web);
        json.ShouldContain("\"vat\":{\"amount\":190,\"source\":\"DECLARATION\",\"state\":\"SUBMITTED\"}");
    }

    [Fact]
    public async Task Cash_stays_whole_and_the_commission_comes_out_of_the_account()
    {
        Bolt(1_000m, 250m, "cash");
        Bolt(2_000m, 500m);
        await _db.SaveChangesAsync();

        PfaPlatformSplitResponse bolt = (await Summary()).PlatformSplit.Single(p => p.Platform == "bolt");

        (bolt.Net, bolt.Fees, bolt.Cash, bolt.Card).ShouldBe((2_250m, 750m, 1_000m, 1_250m));
    }

    /// <summary>Uber raportează netul: brutul primește comisionul înapoi, netul rămâne cel din CSV.</summary>
    [Fact]
    public async Task Uber_income_is_already_net_of_its_commission()
    {
        _db.PfaMonthlyIncomes.Add(new PfaMonthlyIncome { Id = Guid.NewGuid(), PfaRegistrationId = _pfa.Id, Year = 2026, Month = 11, VenitUber = 3_000 });
        _db.UberCsvImports.Add(new UberCsvImport
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = _pfa.Id,
            UserId = _user.Id,
            Year = 2026,
            Month = 11,
            FileType = "earnings",
            NetEarnings = 3_000,
            Commission = 1_000,
        });

        EstimatedTaxesColumnResponse column = (await Card()).ToDate!;

        (column.Income, column.Expenses, column.Net, column.Vat).ShouldBe((4_000m, 1_000m, 3_000m, 210m));
    }

    [Fact]
    public async Task Above_the_minimum_the_cass_has_no_minimum_base()
    {
        Bolt(40_000m, 10_000m);

        EstimatedTaxesColumnResponse column = (await Card()).ToDate!;

        column.Net.ShouldBe(30_000m);
        column.Cass.ShouldBe(3_000m);
        column.CassMinimumBase.ShouldBeNull();
    }

    public void Dispose() => _db.Dispose();

    private void Bolt(decimal price, decimal commission, string payment = "card", int day = 10)
    {
        _db.BoltOrders.Add(new BoltOrder
        {
            Id = Guid.NewGuid(),
            UserId = _user.Id,
            OrderStatus = "finished",
            PaymentMethod = payment,
            OrderCreatedTime = new DateTime(2026, 11, day, 10, 0, 0, DateTimeKind.Utc),
            RidePrice = price,
            Commission = commission,
        });
        PfaMonthlyIncome? month = _db.PfaMonthlyIncomes.Local.FirstOrDefault();
        if (month is null)
        {
            month = new PfaMonthlyIncome { Id = Guid.NewGuid(), PfaRegistrationId = _pfa.Id, Year = 2026, Month = 11 };
            _db.PfaMonthlyIncomes.Add(month);
        }

        month.VenitBolt += price;
    }

    private async Task<EstimatedTaxesResponse> Card()
    {
        await _db.SaveChangesAsync();
        await new RecalculateEstimatedTaxesCommandHandler(_db, new FinancialSnapshotProvider(_db), new TaxYearParametersProvider(), new TaxEngine2026(), new Clock())
            .Handle(new RecalculateEstimatedTaxesCommand(_pfa.Id, 2026), CancellationToken.None);
        return await EstimatedTaxesMapping.BuildAsync(_db, _pfa.Id, 2026, staff: false, CancellationToken.None, new TaxYearParametersProvider(), new DateOnly(2026, 12, 1));
    }

    private async Task<PfaDashboardSummaryResponse> Summary(int from = 1, string? platform = null) =>
        (await new GetPfaDashboardSummaryQueryHandler(_db, new FixedUser(_user.Id), Options.Create(new FiscalPolicyOptions()), new TaxYearParametersProvider())
            .Handle(new GetPfaDashboardSummaryQuery(new DateOnly(2026, 11, from), new DateOnly(2026, 11, 30), platform, null), CancellationToken.None)).Value;

    private sealed class FixedUser(Guid id) : IUserContext
    {
        public Guid UserId => id;
    }

    private sealed class Clock : IDateTimeProvider
    {
        public DateTime UtcNow => new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
