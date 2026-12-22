using System.Data;
using System.Data.Common;
using Application.Abstractions.Authentication;
using Application.Admin.DeveloperRewards;
using Domain.DeveloperRewards;
using Domain.Payments;
using Domain.Users;
using Infrastructure.Authorization;
using Infrastructure.Database;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Admin;

/// <summary>Developer Rewards: regulile din propunere, limitele de date, pragurile și plata o singură dată.</summary>
public sealed class DeveloperRewardsTests : IDisposable
{
    private static readonly DateOnly Start = new(2027, 1, 10);
    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new Events());
    private readonly Clock _clock = new(Utc(2028, 1, 20));

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task The_example_in_the_proposal_adds_up()
    {
        await Agree(Start);
        for (int i = 0; i < 50; i++)
        {
            Subscribe(Client(UserRole.Client, Utc(2027, 1, 15)), Utc(2027, 1, 16), 12);
        }

        for (int i = 0; i < 15; i++)
        {
            Subscribe(Client(UserRole.CarPoster, Utc(2027, 1, 15)), Utc(2027, 1, 16), 12);
        }

        DeveloperRewardsResponse report = await Report();

        report.Rules.Select(r => (r.Clients, r.EarnedBani)).ShouldBe([(50, 224_250), (15, 134_550), (65, 466_440)]);
        report.EarnedBani.ShouldBe(825_240);
        report.DueBani.ShouldBe(825_240);
        report.EstimatedBani.ShouldBe(0);
        RewardClientDto pfa = report.Clients.First(c => c.Type == RewardClientType.Pfa);
        (pfa.First.AmountBani, pfa.Retention.AmountBani).ShouldBe((4_485, 7_176));
        report.Clients.First(c => c.Type == RewardClientType.Srl).First.AmountBani.ShouldBe(8_970);
        // A treia lună plătită cade în T1, a douăsprezecea în T4.
        report.Due.Select(q => (q.Year, q.Quarter, q.AmountBani)).ShouldBe([(2027, 1, 358_800), (2027, 4, 466_440)]);
    }

    [Fact]
    public async Task Without_an_agreement_date_nobody_is_eligible()
    {
        Subscribe(Client(UserRole.Client, Utc(2027, 1, 15)), Utc(2027, 1, 16), 12);

        DeveloperRewardsResponse report = await Report();

        report.StartDate.ShouldBeNull();
        report.Clients.ShouldBeEmpty();
        (report.EarnedBani, report.EstimatedBani, report.RegisteredWithoutPayment).ShouldBe((0, 0, 0));
    }

    /// <summary>Zilele sunt ale României: iarna, miezul nopții e la 22:00 UTC.</summary>
    [Theory]
    [InlineData("2027-01-09T21:59:59Z", false)]
    [InlineData("2027-01-09T22:00:00Z", true)]
    [InlineData("2027-12-31T21:59:59Z", true)]
    [InlineData("2027-12-31T22:00:00Z", false)]
    public async Task Only_clients_registered_inside_the_interval_count(string registered, bool eligible)
    {
        await Agree(Start);
        var at = DateTime.Parse(registered, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        // Pragurile se ating în 2028.
        Subscribe(Client(UserRole.Client, at), Utc(2028, 1, 5), 12);
        _clock.UtcNow = Utc(2029, 1, 20);

        DeveloperRewardsResponse report = await Report();

        report.Clients.Count.ShouldBe(eligible ? 1 : 0);
        report.EarnedBani.ShouldBe(eligible ? 4_485 + 7_176 : 0);
    }

    [Fact]
    public async Task Staff_and_clients_without_payments_are_not_listed()
    {
        await Agree(Start);
        Subscribe(Client(UserRole.Contabil, Utc(2027, 2, 1)), Utc(2027, 2, 1), 3);
        Client(UserRole.Client, Utc(2027, 2, 1));

        DeveloperRewardsResponse report = await Report();

        report.Clients.ShouldBeEmpty();
        report.RegisteredWithoutPayment.ShouldBe(1);
    }

    [Fact]
    public async Task The_threshold_is_the_third_and_the_twelfth_paid_month()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        Subscribe(client, Utc(2027, 1, 16), 2);
        _clock.UtcNow = Utc(2027, 3, 1);

        DeveloperRewardsResponse report = await Report();
        report.EarnedBani.ShouldBe(0);
        RewardClientDto row = report.Clients.ShouldHaveSingleItem();
        row.PaidMonths.ShouldBe(2);
        (row.First.State, row.First.AmountBani, row.First.ReachedOn).ShouldBe((RewardState.Estimated, 4_485, new DateOnly(2027, 3, 16)));
        (row.Retention.State, row.Retention.AmountBani, row.Retention.ReachedOn).ShouldBe((RewardState.Estimated, 7_176, new DateOnly(2027, 12, 16)));
        report.EstimatedBani.ShouldBe(4_485 + 7_176);
        report.Estimates.Select(e => (e.Year, e.Quarter, e.AmountBani)).ShouldBe([(2027, 1, 4_485), (2027, 4, 7_176)]);

        Pay(client, Utc(2027, 3, 16), 29_900);
        _clock.UtcNow = Utc(2027, 3, 16);
        report = await Report();
        report.EarnedBani.ShouldBe(4_485);
        report.EstimatedBani.ShouldBe(7_176);
        report.Due.ShouldHaveSingleItem().CanPay.ShouldBeFalse();
    }

    [Fact]
    public async Task A_client_who_stops_before_the_threshold_brings_nothing_and_a_pause_only_delays_it()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        UserSubscription subscription = Subscribe(client, Utc(2027, 1, 16), 2);
        subscription.Status = SubscriptionStatus.Cancelled;
        subscription.CancelledAtUtc = Utc(2027, 3, 16);

        DeveloperRewardsResponse report = await Report();
        (report.EarnedBani, report.EstimatedBani).ShouldBe((0, 0));
        report.Clients.ShouldHaveSingleItem().First.State.ShouldBe(RewardState.Stopped);

        subscription.Status = SubscriptionStatus.Active;
        subscription.CancelledAtUtc = null;
        Pay(client, Utc(2027, 8, 3), 29_900, checkout: true);
        report = await Report();
        RewardBonusDto first = report.Clients.ShouldHaveSingleItem().First;
        (first.State, first.AmountBani, first.ReachedOn).ShouldBe((RewardState.Earned, 4_485, new DateOnly(2027, 8, 3)));
    }

    [Fact]
    public async Task Only_what_was_collected_counts()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        // Avansul din onboarding acoperă prima lună, a doua e redusă cu 50 de lei, a treia a eșuat o dată.
        _db.PaymentRecords.Add(Record(client, Utc(2027, 1, 15), 29_900, null, PaymentType.OneTime, Pricing.OnboardingAdvance.OnboardingAdvanceDescription));
        Subscribe(client, Utc(2027, 1, 16), 1, 0);
        Pay(client, Utc(2027, 2, 16), 24_900);
        PaymentRecord failed = Pay(client, Utc(2027, 3, 16), 29_900);
        failed.Status = PaymentStatus.Failed;
        failed.SubscriptionMonths = null;
        Pay(client, Utc(2027, 3, 21), 29_900);
        // Un serviciu și un anunț de mașină nu sunt abonamentul RIDElance.
        _db.PaymentRecords.Add(Record(client, Utc(2027, 2, 1), 34_900, null, PaymentType.OneTime, "Găzduire Sediu Social"));
        _db.PaymentRecords.Add(Record(client, Utc(2027, 2, 1), 3_990, null, PaymentType.Subscription, "Publicare mașină RIDElance — Dacia Logan"));

        RewardBonusDto first = (await Report()).Clients.ShouldHaveSingleItem().First;

        first.CollectedBani.ShouldBe(29_900 + 24_900 + 29_900);
        first.AmountBani.ShouldBe(4_235);
        first.ReachedOn.ShouldBe(new DateOnly(2027, 3, 21));
    }

    [Fact]
    public async Task A_refund_takes_the_month_back_until_the_bonus_is_paid()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        Subscribe(client, Utc(2027, 1, 16), 2);
        PaymentRecord third = Pay(client, Utc(2027, 3, 16), 29_900);
        await _db.SaveChangesAsync();

        Guid invoice = Invoice(client, third.Id, 29_900, null);
        Invoice(client, null, -9_900, invoice);
        (await Report()).Clients.ShouldHaveSingleItem().First.CollectedBani.ShouldBe(2 * 29_900 + 20_000);

        Invoice(client, null, -20_000, invoice);
        RewardClientDto row = (await Report()).Clients.ShouldHaveSingleItem();
        row.PaidMonths.ShouldBe(2);
        row.First.State.ShouldBe(RewardState.Estimated);
    }

    [Fact]
    public async Task An_annual_payment_is_spread_over_its_months()
    {
        await Agree(Start);
        User client = Client(UserRole.CarPoster, Utc(2027, 1, 15));
        UserSubscription subscription = Subscribe(client, Utc(2027, 1, 16), 0);
        subscription.BillingCycle = SubscriptionBillingCycle.Annual;
        Pay(client, Utc(2027, 1, 16), 322_920, 12, checkout: true);

        _clock.UtcNow = Utc(2027, 3, 15);
        (await Report()).EarnedBani.ShouldBe(0);

        _clock.UtcNow = Utc(2027, 3, 17);
        RewardClientDto row = (await Report()).Clients.ShouldHaveSingleItem();
        (row.First.State, row.First.CollectedBani, row.First.AmountBani).ShouldBe((RewardState.Earned, 80_730, 8_073));
        (row.Retention.State, row.Retention.AmountBani).ShouldBe((RewardState.Estimated, 6_458));

        // Oprit în aprilie: lunile rămase nu mai încep, deci nu ajunge la 12.
        subscription.Status = SubscriptionStatus.Cancelled;
        subscription.CancelledAtUtc = Utc(2027, 4, 20);
        _clock.UtcNow = Utc(2028, 3, 1);
        row = (await Report()).Clients.ShouldHaveSingleItem();
        row.PaidMonths.ShouldBe(4);
        row.Retention.State.ShouldBe(RewardState.Stopped);
        row.First.State.ShouldBe(RewardState.Earned);
    }

    [Fact]
    public async Task A_plan_change_stays_in_the_same_month()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        Subscribe(client, Utc(2027, 1, 16), 1, 13_900);
        Pay(client, Utc(2027, 1, 20), 29_900, checkout: true);
        Pay(client, Utc(2027, 2, 20), 29_900);
        _clock.UtcNow = Utc(2027, 2, 21);

        RewardClientDto row = (await Report()).Clients.ShouldHaveSingleItem();
        row.PaidMonths.ShouldBe(2);
        row.First.State.ShouldBe(RewardState.Estimated);
        row.First.CollectedBani.ShouldBe(13_900 + 3 * 29_900);
    }

    [Fact]
    public async Task A_paid_quarter_is_frozen_and_cannot_be_paid_again()
    {
        await Agree(Start);
        User client = Client(UserRole.Client, Utc(2027, 1, 15));
        Subscribe(client, Utc(2027, 1, 16), 3);
        _clock.UtcNow = Utc(2027, 4, 5);

        Result<DeveloperRewardsResponse> paid = await Pay(2027, 1, new DateOnly(2027, 4, 5), 4_485);
        paid.IsSuccess.ShouldBeTrue();
        (paid.Value.PaidBani, paid.Value.DueBani, paid.Value.EarnedBani).ShouldBe((4_485, 0, 4_485));
        paid.Value.Payouts.ShouldHaveSingleItem().Lines.ShouldHaveSingleItem().AmountBani.ShouldBe(4_485);
        (await Pay(2027, 1, new DateOnly(2027, 4, 5), 4_485)).Error.ShouldBe(DeveloperRewardsErrors.AlreadyPaid);

        // Rambursare, alt nume și altă dată a înțelegerii: suma plătită rămâne, bonusul nu revine de plată.
        PaymentRecord first = await _db.PaymentRecords.OrderBy(p => p.CreatedAtUtc).FirstAsync();
        Invoice(client, null, -29_900, Invoice(client, first.Id, 29_900, null));
        client.FirstName = "Alt";
        DeveloperRewardsResponse report = await Report();
        (report.PaidBani, report.DueBani).ShouldBe((4_485, 0));
        report.Payouts.ShouldHaveSingleItem().Lines.ShouldHaveSingleItem().ClientName.ShouldBe("Ion Popescu");
        report.Clients.ShouldHaveSingleItem().First.State.ShouldBe(RewardState.Paid);

        await Agree(new DateOnly(2027, 6, 1));
        report = await Report();
        report.Clients.ShouldBeEmpty();
        (report.PaidBani, report.EarnedBani).ShouldBe((4_485, 4_485));
    }

    [Fact]
    public async Task A_bonus_that_surfaces_in_a_paid_quarter_moves_to_the_next_one()
    {
        await Agree(new DateOnly(2027, 1, 20));
        Subscribe(Client(UserRole.Client, Utc(2027, 1, 12)), Utc(2027, 1, 12), 3);
        Subscribe(Client(UserRole.Client, Utc(2027, 1, 25)), Utc(2027, 1, 25), 3);
        (await Pay(2027, 1, new DateOnly(2027, 4, 5), 4_485)).IsSuccess.ShouldBeTrue();

        await Agree(Start);

        RewardDueQuarterDto due = (await Report()).Due.ShouldHaveSingleItem();
        (due.Year, due.Quarter, due.AmountBani).ShouldBe((2027, 2, 4_485));
    }

    [Fact]
    public async Task A_quarter_is_paid_only_when_closed_with_the_amount_shown_and_a_possible_date()
    {
        await Agree(Start);
        Subscribe(Client(UserRole.Client, Utc(2027, 1, 15)), Utc(2027, 1, 16), 3);

        // 31 martie, 23:59 la București: trimestrul încă merge.
        _clock.UtcNow = Utc(2027, 3, 31).AddHours(20).AddMinutes(59);
        (await Pay(2027, 1, new DateOnly(2027, 3, 31), 4_485)).Error.ShouldBe(DeveloperRewardsErrors.QuarterOpen);

        _clock.UtcNow = Utc(2027, 4, 5);
        (await Pay(2027, 1, new DateOnly(2027, 4, 6), 4_485)).Error.ShouldBe(DeveloperRewardsErrors.InvalidPaidOn);
        (await Pay(2027, 1, new DateOnly(2027, 3, 30), 4_485)).Error.ShouldBe(DeveloperRewardsErrors.InvalidPaidOn);
        (await Pay(2027, 1, new DateOnly(2027, 4, 5), 4_484)).Error.ShouldBe(DeveloperRewardsErrors.AmountChanged);
        (await Pay(2027, 2, new DateOnly(2027, 4, 5), 4_485)).Error.ShouldBe(DeveloperRewardsErrors.NothingDue);
        (await _db.DeveloperRewardPayouts.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public void The_database_refuses_the_second_payment_of_a_bonus_or_a_quarter()
    {
        UniqueIndex(typeof(DeveloperRewardPayoutItem)).ShouldBe(["UserId", "Kind"]);
        UniqueIndex(typeof(DeveloperRewardPayout)).ShouldBe(["Year", "Quarter"]);

        IEnumerable<string> UniqueIndex(Type type)
        {
            IEntityType entity = _db.Model.FindEntityType(type)!;
            return entity.GetIndexes().Single(i => i.IsUnique).Properties.Select(p => p.Name);
        }
    }

    [Fact]
    public async Task The_agreement_cannot_start_after_the_last_registration_day()
    {
        var handler = new SetDeveloperRewardsStartCommandHandler(_db, new Caller(), _clock);
        (await handler.Handle(new SetDeveloperRewardsStartCommand(new DateOnly(2028, 1, 1)), default)).Error.ShouldBe(DeveloperRewardsErrors.StartAfterEnd);
        (await handler.Handle(new SetDeveloperRewardsStartCommand(new DateOnly(2027, 12, 31)), default)).Value.StartDate.ShouldBe(new DateOnly(2027, 12, 31));
    }

    [Theory]
    [InlineData(UserRole.Admin, true)]
    [InlineData(UserRole.Contabil, false)]
    [InlineData(UserRole.Client, false)]
    [InlineData(UserRole.CarPoster, false)]
    public async Task Only_admins_have_the_permission(UserRole role, bool allowed)
    {
        User user = Client(role, Utc(2027, 1, 1));
        await _db.SaveChangesAsync();
        (await new PermissionProvider(_db).GetForUserIdAsync(user.Id)).Contains(Permissions.ManageDeveloperRewards).ShouldBe(allowed);
    }

    /// <summary>InMemory ar ascunde un LINQ pe care Npgsql nu-l traduce; comenzile se compun, dar nu pleacă nicăieri.</summary>
    [Fact]
    public async Task The_queries_translate_to_postgres()
    {
        var sql = new NoDatabase();
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql("Host=nowhere;Database=none").UseSnakeCaseNamingConvention().AddInterceptors(sql, new NoConnection()).Options,
            new Events());

        (await new GetDeveloperRewardsQueryHandler(db, _clock).Handle(new GetDeveloperRewardsQuery(), default)).Value.StartDate.ShouldBe(Start);

        sql.Commands.ShouldContain(c => c.Contains("subscription_months IS NOT NULL", StringComparison.Ordinal));
        sql.Commands.ShouldContain(c => c.Contains("storno_of_invoice_id", StringComparison.Ordinal));
        sql.Commands.ShouldContain(c => c.Contains("company_profiles", StringComparison.Ordinal));
    }

    [Fact]
    public void Enums_travel_as_upper_snake_case() =>
        System.Text.Json.JsonSerializer.Serialize(new { a = RewardKind.FirstMonths, b = RewardClientType.Srl, c = RewardState.Earned })
            .ShouldBe("""{"a":"FIRST_MONTHS","b":"SRL","c":"EARNED"}""");

    private static DateTime Utc(int year, int month, int day) => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    private async Task Agree(DateOnly day)
    {
        await _db.SaveChangesAsync();
        (await new SetDeveloperRewardsStartCommandHandler(_db, new Caller(), _clock).Handle(new SetDeveloperRewardsStartCommand(day), default)).IsSuccess.ShouldBeTrue();
    }

    private async Task<DeveloperRewardsResponse> Report()
    {
        await _db.SaveChangesAsync();
        return (await new GetDeveloperRewardsQueryHandler(_db, _clock).Handle(new GetDeveloperRewardsQuery(), default)).Value;
    }

    private async Task<Result<DeveloperRewardsResponse>> Pay(int year, int quarter, DateOnly on, long amount)
    {
        await _db.SaveChangesAsync();
        return await new PayDeveloperRewardsQuarterCommandHandler(_db, new Caller(), _clock)
            .Handle(new PayDeveloperRewardsQuarterCommand(year, quarter, on, amount), default);
    }

    private User Client(UserRole role, DateTime registeredUtc)
    {
        var user = new User { Id = Guid.NewGuid(), Email = $"{Guid.NewGuid():N}@example.test", FirstName = "Ion", LastName = "Popescu", Role = role, CreatedAtUtc = registeredUtc };
        _db.Users.Add(user);
        return user;
    }

    /// <summary>Abonament lunar activ, cu primele <paramref name="months"/> luni plătite.</summary>
    private UserSubscription Subscribe(User user, DateTime fromUtc, int months, long bani = 29_900)
    {
        var subscription = new UserSubscription
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            Plan = user.Role == UserRole.CarPoster ? SubscriptionPlan.Fleet : SubscriptionPlan.PfaFull,
            Status = SubscriptionStatus.Active,
            CreatedAtUtc = fromUtc,
        };
        _db.UserSubscriptions.Add(subscription);
        for (int i = 0; i < months; i++)
        {
            Pay(user, fromUtc.AddMonths(i), bani, checkout: i == 0);
        }

        return subscription;
    }

    private PaymentRecord Pay(User user, DateTime atUtc, long bani, int months = 1, bool checkout = false)
    {
        PaymentRecord record = Record(user, atUtc, bani, months, PaymentType.Subscription, "RIDElance PfaFull — abonament lunar");
        record.StripeSessionId = checkout ? $"cs_{record.Id:N}" : null;
        _db.PaymentRecords.Add(record);
        return record;
    }

    private static PaymentRecord Record(User user, DateTime atUtc, long bani, int? months, PaymentType type, string description) => new()
    {
        Id = Guid.NewGuid(),
        UserId = user.Id,
        PaymentType = type,
        Status = PaymentStatus.Succeeded,
        AmountBani = bani,
        SubscriptionMonths = months,
        Description = description,
        CreatedAtUtc = atUtc,
    };

    private Guid Invoice(User user, Guid? payment, long bani, Guid? stornoOf)
    {
        var invoice = new IssuedInvoice
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            PaymentRecordId = payment,
            AmountBani = bani,
            StornoOfInvoiceId = stornoOf,
            Kind = stornoOf is null ? InvoiceKind.Invoice : InvoiceKind.Storno,
            Provider = InvoiceProvider.Ridelance,
            Status = IssuedInvoiceStatus.Issued,
        };
        _db.IssuedInvoices.Add(invoice);
        return invoice.Id;
    }

    private sealed class NoDatabase : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(command.CommandText);
            using var rows = new DataTable();
            rows.Columns.Add("value_json", typeof(string));
            if (command.CommandText.Contains("app_settings", StringComparison.Ordinal))
            {
                rows.Rows.Add("\"2027-01-10\"");
            }

            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(rows.CreateDataReader()));
        }
    }

    private sealed class NoConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
            DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class Clock(DateTime now) : IDateTimeProvider
    {
        public DateTime UtcNow { get; set; } = now;
    }

    private sealed class Caller : IUserContext
    {
        public Guid UserId { get; } = Guid.NewGuid();
    }

    private sealed class Events : Infrastructure.DomainEvents.IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
