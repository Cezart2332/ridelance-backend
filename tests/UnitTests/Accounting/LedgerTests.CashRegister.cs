using Application.Abstractions.Ai;
using Application.Accounting.CashRegister;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Accounting.Registers;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>„Casă de marcat”: rapoartele Z declarate de PFA și închiderea lunii cu raportul MF.</summary>
public sealed partial class LedgerTests
{
    [Fact]
    public async Task A_declared_z_is_one_cash_income_in_the_register()
    {
        ClientCashRegister view = (await Declare("0125", 285.50m)).Value;

        ClientZReport report = view.Reports.ShouldHaveSingleItem();
        (report.Number, report.Cash, report.State, report.CanEdit, report.File).ShouldBe(("0125", 285.50m, ClientZReportState.Registered, true, null));
        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.Source, entry.TransactionType, entry.PaymentMethod, entry.Amount, entry.TaxableIncomeAmount, entry.Status, entry.DocumentLabel)
            .ShouldBe((LedgerSource.CashZ, LedgerTransactionType.Income, PaymentMethod.Cash, 285.50m, 285.50m, LedgerEntryStatus.AutoImported, "Raport Z nr. 0125"));
        RjipView rjip = (await new GetRjipQueryHandler(_db, Options.Create(_options)).Handle(new GetRjipQuery(_pfa, Day, Day), default)).Value;
        rjip.MonthTotals.Sum(t => t.CashIn).ShouldBe(285.50m);
    }

    [Fact]
    public async Task The_same_z_is_never_income_twice()
    {
        await Declare("0125", 420m);

        (await Declare("125", 100m)).Error.ShouldBe(ClientCashErrors.Duplicate);

        // Nici când îl încarcă apoi contabilul, cu numărul fără zerouri.
        _receipts.Z = new ZReportReading(Day, "125", 420m);
        (await UploadZ()).Error.Code.ShouldBe("Accounting.ZReportDuplicate");
        (await _db.LedgerEntries.SumAsync(e => e.Amount)).ShouldBe(420m);
    }

    [Fact]
    public async Task Editing_a_declared_z_moves_its_income()
    {
        Guid id = (await Declare("125", 420m)).Value.Reports.Single().Id;

        (await Save(id, new DateOnly(2026, 9, 30), "124", 400m)).IsSuccess.ShouldBeTrue();

        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.Date, entry.AccountingPeriod, entry.Amount, entry.DocumentLabel).ShouldBe((new DateOnly(2026, 9, 30), "2026-09", 400m, "Raport Z nr. 124"));
        (await _db.AuditLogs.CountAsync(a => a.Action == "CLIENT_UPDATE")).ShouldBe(1);

        (await Save(id, new DateOnly(2026, 9, 30), "124", 0m)).Value.Reports.Single().State.ShouldBe(ClientZReportState.Zero);
        (await _db.LedgerEntries.SumAsync(e => e.Amount)).ShouldBe(0m);
        (await Save(id, new DateOnly(2026, 9, 30), "124", 50m)).Value.Reports.Single().State.ShouldBe(ClientZReportState.Registered);
        (await _db.LedgerEntries.SumAsync(e => e.Amount)).ShouldBe(50m);
    }

    [Fact]
    public async Task A_deleted_z_leaves_the_register_and_can_be_declared_again()
    {
        Guid id = (await Declare("125", 420m)).Value.Reports.Single().Id;

        (await Delete(id)).Value.Reports.ShouldBeEmpty();

        // Înregistrarea rămâne ca urmă, cu zero, și nu mai apare la PFA.
        (await _db.LedgerEntries.SingleAsync()).Amount.ShouldBe(0m);
        (await new GetClientTransactionsQueryHandler(_db, new FixedUser(_user)).Handle(new GetClientTransactionsQuery(Day, Day), default)).Value.Rows.ShouldBeEmpty();
        (await _db.ZReports.IgnoreQueryFilters().SingleAsync()).VoidedAtUtc.ShouldNotBeNull();

        (await Declare("125", 410m)).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.SumAsync(e => e.Amount)).ShouldBe(410m);
        (await _db.LedgerEntries.Select(e => e.ExternalId).Distinct().CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task The_accountants_z_and_closed_months_stay_untouched()
    {
        _receipts.Z = new ZReportReading(Day, "125", 420m);
        await UploadZ();
        Guid accountants = (await _db.ZReports.SingleAsync()).Id;
        (await Delete(accountants)).Error.ShouldBe(ClientCashErrors.NotOwn);

        Guid own = (await Declare("126", 100m)).Value.Reports.Single(r => r.Number == "126").Id;
        _db.PfaAccountingPeriods.Add(new PfaAccountingPeriod { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Period = "2026-10", Status = AccountingPeriodStatus.Closed });
        await _db.SaveChangesAsync();

        (await Save(own, Day, "126", 90m)).Error.Code.ShouldBe("Accounting.PeriodClosed");
        (await Delete(own)).Error.Code.ShouldBe("Accounting.PeriodClosed");
        (await Declare("127", 90m)).Error.Code.ShouldBe("Accounting.PeriodClosed");
        (await CashRegister()).Reports.ShouldAllBe(r => !r.CanEdit);
    }

    [Theory]
    [InlineData("", 10)]
    [InlineData("125", -1)]
    [InlineData("125", 10.005)]
    public async Task Invalid_z_values_are_rejected(string number, double cash) =>
        (await Declare(number, (decimal)cash)).Error.ShouldBe(ClientCashErrors.InvalidReport);

    [Fact]
    public async Task A_future_z_is_rejected() =>
        (await Save(null, ClientCashSupport.Today().AddDays(1), "125", 10m)).Error.ShouldBe(ClientCashErrors.FutureDate);

    [Fact]
    public async Task The_month_is_confirmed_only_while_mf_equals_the_z_reports()
    {
        await Declare("125", 300m);
        await Declare("126", 120m);

        (await Close(419m)).Value.Months.Single().State.ShouldBe(ClientCashMonthState.ToVerify);
        ClientCashMonth month = (await Close(420m, new LedgerUpload("mf.pdf", "application/pdf", "%PDF mf"u8.ToArray()))).Value.Months.Single();
        (month.State, month.Files.Single().Name).ShouldBe((ClientCashMonthState.Confirmed, "mf.pdf"));
        (await _db.LedgerEntries.SumAsync(e => e.Amount)).ShouldBe(420m);

        // Un raport schimbat după confirmare cere reverificare, chiar dacă suma ar ieși la fel.
        (await Declare("127", 0m)).Value.Months.Single().State.ShouldBe(ClientCashMonthState.ToVerify);
    }

    [Fact]
    public async Task The_current_month_is_not_closed_and_a_future_one_is_refused()
    {
        string current = LedgerSupport.PeriodOf(ClientCashSupport.Today());
        (await Close(0m, current)).Value.Months.Single().State.ShouldBe(ClientCashMonthState.ToVerify);
        (await Close(0m, LedgerSupport.PeriodOf(ClientCashSupport.Today().AddMonths(1)))).Error.ShouldBe(ClientCashErrors.InvalidMonth);
    }

    [Fact]
    public async Task Activation_leaves_verification_to_the_accountant()
    {
        CashRegisterState state = await _db.CashRegisterStates.SingleAsync();
        (state.Status, state.ActivationDate) = (CashRegisterStatus.NotRequiredCurrentConfiguration, null);
        await _db.SaveChangesAsync();
        (await Declare("125", 10m)).Error.ShouldBe(ClientCashErrors.NotActive);
        (await Activate()).Value.Active.ShouldBeTrue();

        (state.Status, state.CashEnabled).ShouldBe((CashRegisterStatus.Pending, true));
        (await Declare("125", 10m)).IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Another_user_sees_nothing_of_this_pfa()
    {
        await Declare("125", 420m);
        (await new GetClientCashRegisterQueryHandler(_db, new FixedUser(Guid.NewGuid())).Handle(new GetClientCashRegisterQuery(), default))
            .Error.ShouldBe(ClientLedger.NoPfa);
    }

    private async Task<ClientCashRegister> CashRegister() =>
        (await new GetClientCashRegisterQueryHandler(_db, new FixedUser(_user)).Handle(new GetClientCashRegisterQuery(), default)).Value;

    private Task<Result<ClientCashRegister>> Activate() =>
        new ActivateClientCashRegisterCommandHandler(_db, new FixedUser(_user)).Handle(new ActivateClientCashRegisterCommand(), default);

    private Task<Result<ClientCashRegister>> Declare(string number, decimal cash) => Save(null, Day, number, cash);

    private Task<Result<ClientCashRegister>> Save(Guid? id, DateOnly date, string number, decimal cash) =>
        new SaveClientZReportCommandHandler(_db, Files(), new FixedUser(_user), Options.Create(_options))
            .Handle(new SaveClientZReportCommand(id, date, number, cash, null), default);

    private Task<Result<ClientCashRegister>> Delete(Guid id) =>
        new DeleteClientZReportCommandHandler(_db, new FixedUser(_user)).Handle(new DeleteClientZReportCommand(id), default);

    private Task<Result<ClientCashRegister>> Close(decimal cash, params LedgerUpload[] files) => Close(cash, "2026-10", files);

    private Task<Result<ClientCashRegister>> Close(decimal cash, string period, params LedgerUpload[] files) =>
        new CloseClientCashMonthCommandHandler(_db, Files(), new FixedUser(_user), Options.Create(_options))
            .Handle(new CloseClientCashMonthCommand(period, cash, files), default);
}
