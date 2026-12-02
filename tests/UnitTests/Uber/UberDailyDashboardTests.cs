using Application.Abstractions.Authentication;
using Application.FiscalEstimates;
using Application.PfaDashboard;
using Application.Uber;
using Domain.PfaRegistrations;
using Domain.Users;
using Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Uber;

/// <summary>
/// Rapoartele Uber ale unei săptămâni, în forma celor reale (date inventate): cifrele de sus se iau pe
/// zilele raportului, nu împărțite pe toată luna, iar cursa își are încasarea din plățile pe comandă.
/// </summary>
public sealed class UberDailyDashboardTests
{
    private const string Driver = "11111111-1111-1111-1111-111111111111";
    private const string TripA = "aaaaaaaa-0000-0000-0000-000000000001";
    private const string TripB = "aaaaaaaa-0000-0000-0000-000000000002";

    private static readonly UberCsvUpload TripActivity = new(
        "20261201-20261201-trip_activity-Test_Sofer.csv",
        string.Join("\n",
            "Identificatorul universal unic (UUID) al cursei,Identificatorul universal unic (UUID) al șoferului,Prenumele șoferului,Numele de familie al șoferului,Identificatorul universal unic (UUID) al vehiculului,Numărul de înmatriculare,Tipul serviciului,Ora la care a fost comandată cursa,Ora sosirii la destinație,Adresa de preluare,Adresa destinației,Distanța cursei,Starea cursei,Tipul produsului,Tip de plată",
            $"{TripB},{Driver},Test,Sofer,22222222-2222-2222-2222-222222222222,B00TST,personal_transport,2026-12-01 13:54:10,2026-12-01 14:15:04,\"Strada Test 1, București\",\"Strada Test 2, București\",6.73,completed,Comfort,braintree",
            $"{TripA},{Driver},Test,Sofer,22222222-2222-2222-2222-222222222222,B00TST,personal_transport,2026-12-01 13:15:40,2026-12-01 13:36:17,\"București\",\"Strada Test 3, București\",7.19,completed,Comfort,apple_pay"));

    private static readonly UberCsvUpload DriverActivity = new(
        "20261130-20261201-driver_activity-Test_Sofer.csv",
        string.Join("\n",
            "Identificatorul universal unic (UUID) al șoferului,Prenumele șoferului,Numele de familie al șoferului,Curse finalizate,Durata conectării (zile : ore : minute),Durata cursei (zile : ore : minute)",
            $"{Driver},Test,Sofer,2,00:01:27,00:00:36"));

    private static readonly UberCsvUpload PaymentsDriver = new(
        "20261122-20261201-payments_driver-Test_Sofer.csv",
        string.Join("\n",
            "Identificatorul universal unic (UUID) al șoferului,Prenumele șoferului,Numele de familie al șoferului,Câștiguri primite,Câștiguri primite : Câștigurile tale,Câștiguri primite : Sold cursă : Plăți : Numerar încasat,Câștiguri primite : Câștigurile tale : Tarif,Câștiguri primite : Câștigurile tale : Impozite,Câștiguri primite:Câștigurile tale:Tarif:Tarif,Câștiguri primite:Câștigurile tale:Taxă de servicii,Câștiguri primite:Câștigurile tale:Recompensa",
            $"{Driver},Test,Sofer,61.84,61.84,,67.09,,67.09,-20.25,15.00"));

    private static readonly UberCsvUpload PaymentsOrder = new(
        "20261130-20261202-payments_order-Test_Sofer.csv",
        string.Join("\n",
            "Identificatorul universal unic (UUID) al tranzacției,Identificatorul universal unic (UUID) al șoferului,Prenumele șoferului,Numele de familie al șoferului,Identificatorul universal unic (UUID) al cursei,Descriere,Denumirea organizației,Numele preferat al organizației,Procesat la,Câștiguri primite,Câștiguri primite : Câștigurile tale,Câștiguri primite : Sold cursă : Plăți : Numerar încasat,Câștiguri primite : Câștigurile tale : Tarif,Câștiguri primite : Câștigurile tale : Impozite,Câștiguri primite:Câștigurile tale:Tarif:Tarif,Câștiguri primite:Câștigurile tale:Recompensa,Câștiguri primite:Câștigurile tale:Tarif:Durată de așteptare la preluare",
            Order(1, TripA, "trip completed order", "2026-12-01 13:36:32.135", 23.45m),
            Order(2, TripA, "trip fare adjust order", "2026-12-01 13:36:44.811", 5.00m),
            Order(3, TripB, "trip completed order", "2026-12-01 14:15:18.439", 23.39m),
            Order(4, TripB, "trip fare adjust order", "2026-12-01 15:02:48.837", 10.00m),
            Order(5, "bbbbbbbb-0000-0000-0000-000000000001", "trip completed order", "2026-12-02 10:50:52.511", 26.94m),
            Order(6, "bbbbbbbb-0000-0000-0000-000000000001", "trip fare adjust order", "2026-12-02 10:53:29.505", 5.00m),
            Order(7, "bbbbbbbb-0000-0000-0000-000000000002", "trip completed order", "2026-12-02 11:24:51.997", 15.62m),
            Order(8, "bbbbbbbb-0000-0000-0000-000000000002", "trip fare adjust order", "2026-12-02 11:35:24.582", 5.00m),
            Order(9, "bbbbbbbb-0000-0000-0000-000000000003", "trip completed order", "2026-12-02 12:29:34.922", 27.50m),
            Order(10, "bbbbbbbb-0000-0000-0000-000000000003", "trip fare adjust order", "2026-12-02 12:29:41.326", 5.00m),
            Order(11, "bbbbbbbb-0000-0000-0000-000000000004", "trip completed order", "2026-12-02 13:02:14.193", 15.03m),
            Order(12, "bbbbbbbb-0000-0000-0000-000000000005", "trip completed order", "2026-12-02 13:16:44.103", 13.50m),
            Order(13, "bbbbbbbb-0000-0000-0000-000000000006", "trip completed order", "2026-12-02 13:50:16.508", 40.87m),
            Order(14, "bbbbbbbb-0000-0000-0000-000000000006", "trip fare adjust order", "2026-12-02 14:00:22.875", 5.00m),
            Order(15, "bbbbbbbb-0000-0000-0000-000000000007", "trip completed order", "2026-12-02 14:34:14.546", 25.02m)));

    private static readonly UberCsvUpload VehiclePerformance = new(
        "20261130-20261202-vehicle_performance-Test_Sofer.csv",
        string.Join("\n",
            "Identificatorul universal unic (UUID) al vehiculului,Denumirea mașinii,Numărul de înmatriculare al mașinii,Câștiguri totale,Câștiguri/oră,Numerar încasat,Curse/oră,Ore online,Ore în curse,Ore de lucru,Total Trips,Acceptance Rate,Rata de anulare,Cursă acceptată (excluzând Radarul curselor sau similar),Curse respinse,Curse anulate,Curse nefinalizate,Totalul curselor alocate",
            "22222222-2222-2222-2222-222222222222,2024 Test Model,B00TST,246.32,38.92,0.00,1.42,6.33,2.68,3.47,9,0.00,0.00,0,0,0,0,0"));

    private static readonly DateOnly Monday = new(2026, 11, 30);

    /// <summary>Cazul din dashboard: curse, activitate și câștiguri până pe 1 decembrie.</summary>
    [Fact]
    public async Task The_week_gets_the_report_days_not_a_share_of_the_month()
    {
        await using ApplicationDbContext db = Database();
        PfaRegistration pfa = await AddPfa(db);
        await Import(db, pfa, TripActivity, DriverActivity, PaymentsDriver);

        PfaDashboardSummaryResponse week = await Summary(db, pfa, Monday, Monday.AddDays(6));

        week.Kpis.NetEarnings.Value.ShouldBe(61.84m);
        week.Kpis.PlatformFees.Value.ShouldBe(20.25m);
        week.Kpis.OnlineHours.Value.ShouldBe(1.4m);
        week.Kpis.RideKm.Value.ShouldBe(13.9m);
        PfaPlatformSplitResponse uber = week.PlatformSplit.Single(p => p.Platform == "uber");
        (uber.Net, uber.Fees, uber.Rides).ShouldBe((61.84m, 20.25m, 2));
        week.UberIsMonthlyAggregate.ShouldBeFalse();

        // Totul a fost marți, 1 decembrie: luni și miercuri n-au nimic.
        week.Series.NetEarnings.Select(p => p.Uber).ShouldBe([0m, 61.84m, 0m, 0m, 0m, 0m, 0m]);
    }

    /// <summary>Cu plățile pe comandă și raportul de vehicule, intră și ziua de 2 decembrie.</summary>
    [Fact]
    public async Task Order_payments_give_each_day_and_each_ride_its_amount()
    {
        await using ApplicationDbContext db = Database();
        PfaRegistration pfa = await AddPfa(db);
        await Import(db, pfa, TripActivity, DriverActivity, PaymentsDriver, PaymentsOrder, VehiclePerformance);

        PfaDashboardSummaryResponse week = await Summary(db, pfa, Monday, Monday.AddDays(6));

        week.Kpis.NetEarnings.Value.ShouldBe(246.32m);
        week.Kpis.OnlineHours.Value.ShouldBe(6.3m);
        PfaPlatformSplitResponse uber = week.PlatformSplit.Single(p => p.Platform == "uber");
        uber.Rides.ShouldBe(9);
        // 1 dec: comisionul raportat; 2 dec: estimat la aceeași cotă (20,25 / 61,84).
        uber.Fees.ShouldBe(Math.Round(20.25m + 184.48m * 20.25m / 61.84m, 2));

        PfaRidesPageResponse rides = (await new GetPfaDashboardRidesQueryHandler(db, new CurrentUser(pfa.UserId)).Handle(
            new GetPfaDashboardRidesQuery(Monday, Monday.AddDays(6), "uber", null, 1, 50, "-date", null), default)).Value;
        rides.Items.Select(r => r.Net).ShouldBe([33.39m, 28.45m]);
        rides.Items.Select(r => r.DurationMin).ShouldBe([21d, 21d]);
    }

    [Fact]
    public void The_report_days_come_from_the_file_name()
    {
        UberCsvParser.FileRange("20261122-20261201-payments_driver-Test_Sofer (1).csv").ShouldBe((new DateOnly(2026, 11, 22), new DateOnly(2026, 12, 1)));
        UberCsvParser.FileRange("castiguri.csv").ShouldBeNull();
    }

    private static string Order(int n, string trip, string description, string processedAt, decimal amount) =>
        $"cccccccc-0000-0000-0000-{n:D12},{Driver},Test,Sofer,{trip},{description},Test Sofer,Test Sofer,{processedAt} +0200 EET,{amount:0.00},{amount:0.00},0,0,0,0,0,0";

    private static async Task Import(ApplicationDbContext db, PfaRegistration pfa, params UberCsvUpload[] files) =>
        (await UberCsvImporter.ImportAsync(db, pfa, files, null, null, pfa.UserId, default)).IsSuccess.ShouldBeTrue();

    private static async Task<PfaDashboardSummaryResponse> Summary(ApplicationDbContext db, PfaRegistration pfa, DateOnly from, DateOnly to) =>
        (await new GetPfaDashboardSummaryQueryHandler(db, new CurrentUser(pfa.UserId), Options.Create(new FiscalPolicyOptions()), new TaxYearParametersProvider())
            .Handle(new GetPfaDashboardSummaryQuery(from, to, null, null), default)).Value;

    private static async Task<PfaRegistration> AddPfa(ApplicationDbContext db)
    {
        var user = new User { Id = Guid.NewGuid(), Email = "sofer@example.test", FirstName = "Test", LastName = "Sofer" };
        var pfa = new PfaRegistration { Id = Guid.NewGuid(), UserId = user.Id, User = user, FullName = "Test Sofer" };
        db.Users.Add(user);
        db.PfaRegistrations.Add(pfa);
        await db.SaveChangesAsync();
        return pfa;
    }

    private static ApplicationDbContext Database() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new Events());

    private sealed record CurrentUser(Guid UserId) : IUserContext;

    private sealed class Events : Infrastructure.DomainEvents.IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
