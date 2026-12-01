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

/// <summary>Registrele PFAlone: titularul își adaugă și își șterge înregistrările.</summary>
public sealed partial class LedgerTests
{
    [Theory]
    [InlineData(LedgerTransactionType.Expense, "FUEL")]
    [InlineData(LedgerTransactionType.Income, null)]
    public async Task A_deleted_own_entry_leaves_the_registers_but_stays_as_a_trace(LedgerTransactionType type, string? category)
    {
        Guid id = await AddOwn(type, category);

        (await DeleteOwn(id)).IsSuccess.ShouldBeTrue();

        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.Amount, entry.TransactionType, entry.Category, entry.DeductibleAmount, entry.TaxableIncomeAmount, entry.FixedAssetReview, entry.Status)
            .ShouldBe((0m, LedgerTransactionType.Other, null, null, 0m, FixedAssetReview.None, LedgerEntryStatus.Verified));
        RjipView rjip = (await new GetRjipQueryHandler(_db, Options.Create(_options)).Handle(new GetRjipQuery(_pfa, Day, Day), default)).Value;
        rjip.Rows.ShouldBeEmpty();
        ClientTransactionsDto transactions = (await new GetClientTransactionsQueryHandler(_db, new FixedUser(_user)).Handle(new GetClientTransactionsQuery(Day, Day), default)).Value;
        transactions.Rows.ShouldBeEmpty();
        (await _db.AuditLogs.CountAsync(a => a.Action == "DELETE_OWN" && a.EntityId == id.ToString())).ShouldBe(1);

        // A doua apăsare pe același rând nu mai găsește nimic de șters.
        (await DeleteOwn(id)).Error.ShouldBe(LedgerErrors.EntryNotFound);
    }

    [Fact]
    public async Task A_locked_own_entry_is_not_deleted()
    {
        Guid id = await AddOwn(LedgerTransactionType.Income, null);
        (await _db.LedgerEntries.SingleAsync()).Status = LedgerEntryStatus.Locked;
        await _db.SaveChangesAsync();

        (await DeleteOwn(id)).Error.ShouldBe(LedgerErrors.Locked);
        (await _db.LedgerEntries.SingleAsync()).Amount.ShouldBe(300m);
    }

    [Fact]
    public async Task An_own_entry_of_a_closed_month_is_not_deleted()
    {
        Guid id = await AddOwn(LedgerTransactionType.Income, null);
        _db.PfaAccountingPeriods.Add(new PfaAccountingPeriod { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Period = "2026-10", Status = AccountingPeriodStatus.Closed });
        await _db.SaveChangesAsync();

        (await DeleteOwn(id)).Error.Code.ShouldBe("Accounting.PeriodClosed");
        (await _db.LedgerEntries.SingleAsync()).Amount.ShouldBe(300m);
    }

    [Fact]
    public async Task Entries_of_others_and_linked_entries_are_not_deleted()
    {
        Guid id = await AddOwn(LedgerTransactionType.Expense, "FUEL");
        _db.ExpenseDocuments.Add(new ExpenseDocument { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, DocumentId = Guid.NewGuid(), LedgerEntryId = id, UploadedByUserId = _user });
        await _db.SaveChangesAsync();
        (await DeleteOwn(id)).Error.ShouldBe(LedgerErrors.Linked);

        Guid accountants = await AddManual(_accountant, LedgerTransactionType.Income, null);
        (await DeleteOwn(accountants)).Error.ShouldBe(LedgerErrors.NotOwnEntry);

        await Declare("125", 420m);
        Guid z = (await _db.LedgerEntries.SingleAsync(e => e.Source == LedgerSource.CashZ)).Id;
        (await DeleteOwn(z)).Error.ShouldBe(LedgerErrors.NotOwnEntry);

        (await new DeleteOwnLedgerEntryCommandHandler(_db, new FixedUser(_user)).Handle(new DeleteOwnLedgerEntryCommand(Guid.NewGuid(), id), default))
            .Error.ShouldBe(LedgerErrors.EntryNotFound);
    }

    private Task<Guid> AddOwn(LedgerTransactionType type, string? category) => AddManual(_user, type, category);

    private async Task<Guid> AddManual(Guid userId, LedgerTransactionType type, string? category) =>
        (await new AddOwnLedgerEntryCommandHandler(new CreateManualLedgerEntryCommandHandler(_db, new FixedUser(userId)))
            .Handle(new AddOwnLedgerEntryCommand(_pfa, new ManualLedgerEntryRequest(Day, "Bon 12", null, "Înregistrare proprie", type, PaymentMethod.Cash, 300m, category, string.Empty)), default)).Value.Id;

    private Task<Result> DeleteOwn(Guid id) =>
        new DeleteOwnLedgerEntryCommandHandler(_db, new FixedUser(_user)).Handle(new DeleteOwnLedgerEntryCommand(_pfa, id), default);
}
