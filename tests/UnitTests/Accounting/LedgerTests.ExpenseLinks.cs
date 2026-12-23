using System.Text.Json;
using Application.Accounting;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Expenses;
using Application.Expenses.Update;
using Domain.Accounting;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Tabul „Cheltuieli”: plăți neasociate, asociate și documentele care se pot lega de ele.</summary>
public sealed partial class LedgerTests
{
    private async Task<IReadOnlyList<LedgerEntryDto>> View(LedgerView view) =>
        (await new ListLedgerQueryHandler(_db).Handle(new ListLedgerQuery(_pfa, null, null, null, null, null, 1, 100, view), CancellationToken.None)).Value.Items;

    private async Task<IReadOnlyList<OpenExpenseDocumentDto>> OpenDocuments() =>
        (await new ListOpenExpenseDocumentsQueryHandler(_db).Handle(new ListOpenExpenseDocumentsQuery(_pfa), CancellationToken.None)).Value;

    private async Task<Guid> ManualCash(decimal amount) =>
        (await new CreateManualLedgerEntryCommandHandler(_db, new FixedUser(_accountant)).Handle(
            new CreateManualLedgerEntryCommand(_pfa, new ManualLedgerEntryRequest(
                ExpenseDay, "", "OMV PETROM", "Motorină", LedgerTransactionType.Expense, PaymentMethod.Cash, amount, "FUEL", "Bon pierdut")),
            CancellationToken.None)).Value.Id;

    /// <summary>Numele pe care le trimite și le citește tabul „Cheltuieli” (<c>?view=UNLINKED</c>, <c>kind: "E_FACTURA"</c>).</summary>
    [Theory]
    [InlineData(LedgerView.Unlinked, "UNLINKED")]
    [InlineData(LedgerView.Linked, "LINKED")]
    [InlineData(LedgerView.Other, "OTHER")]
    [InlineData(OpenDocumentKind.Document, "DOCUMENT")]
    [InlineData(OpenDocumentKind.EFactura, "E_FACTURA")]
    public void Expense_enums_use_the_names_the_frontend_knows(Enum value, string name)
    {
        JsonSerializer.Serialize(value, value.GetType(), AccountingJson.Options).ShouldBe($"\"{name}\"");
        JsonSerializer.Deserialize($"\"{name}\"", value.GetType(), AccountingJson.Options).ShouldBe(value);
    }

    [Fact]
    public async Task Every_movement_is_in_exactly_one_view()
    {
        Transaction(-320m, "OMV PETROM", "Plată card", ExpenseDay);
        Transaction(-12m, "BANCA TRANSILVANIA", "Comision administrare cont", ExpenseDay);
        Transaction(900m, "Necunoscut", "Încasare", ExpenseDay);
        await Import();
        Guid cash = await ManualCash(50m);

        IReadOnlyList<LedgerEntryDto> unlinked = await View(LedgerView.Unlinked);
        IReadOnlyList<LedgerEntryDto> linked = await View(LedgerView.Linked);
        IReadOnlyList<LedgerEntryDto> other = await View(LedgerView.Other);

        unlinked.Select(e => e.Amount).ShouldBe([-320m, -50m], ignoreOrder: true);
        unlinked.ShouldContain(e => e.Id == cash);
        other.ShouldContain(e => e.Amount == 900m);
        Guid[] all = [.. unlinked.Concat(linked).Concat(other).Select(e => e.Id)];
        all.Distinct().Count().ShouldBe(all.Length);
        all.Length.ShouldBe(await _db.LedgerEntries.CountAsync());
    }

    [Fact]
    public async Task A_linked_receipt_moves_the_payment_to_linked()
    {
        // Alt nume în extras decât pe bon: nu se leagă singur, alege omul.
        DeductibleExpense expense = UploadedExpense();
        Transaction(-320m, "STATIA 12 BUCURESTI", "Plată card", ExpenseDay);
        await Import();
        Guid payment = (await View(LedgerView.Unlinked)).ShouldHaveSingleItem().Id;

        (await ReviewExpense(expense, "Bank", payment)).IsSuccess.ShouldBeTrue();

        (await View(LedgerView.Unlinked)).ShouldBeEmpty();
        (await View(LedgerView.Linked)).ShouldHaveSingleItem().Id.ShouldBe(payment);
    }

    [Fact]
    public async Task A_receipt_justifies_the_existing_cash_payment_without_a_second_one()
    {
        DeductibleExpense expense = UploadedExpense();
        Guid cash = await ManualCash(320m);

        (await ReviewExpense(expense, "Cash", cash)).IsSuccess.ShouldBeTrue();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        payment.Id.ShouldBe(cash);
        payment.SourceDocumentId.ShouldBe(expense.DocumentId);
        payment.PaymentMethod.ShouldBe(PaymentMethod.Cash);
        payment.DeductibleAmount.ShouldBe(150m);
        (await View(LedgerView.Linked)).ShouldHaveSingleItem().Id.ShouldBe(cash);
    }

    [Fact]
    public async Task A_cash_payment_with_another_amount_is_refused()
    {
        DeductibleExpense expense = UploadedExpense();
        Guid cash = await ManualCash(100m);

        Result<DeductibleExpenseResponse> result = await ReviewExpense(expense, "Cash", cash);

        result.Error.Code.ShouldBe("Expense.CashMismatch");
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Open_documents_are_the_receipts_and_invoices_still_waiting_for_a_payment()
    {
        EFacturaMessage invoice = Invoice("OR-1", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 8, 5));
        // Bonul încărcat de client are fișa lui: nu apare de două ori.
        UploadedExpense();
        var receipt = new ExpenseDocument
        {
            Id = Guid.NewGuid(), PfaRegistrationId = _pfa, DocumentId = Guid.NewGuid(), Merchant = "MOL", Date = ExpenseDay, Total = 80m,
            UploadedByUserId = _accountant, UploadedAtUtc = DateTime.UtcNow,
        };
        _db.ExpenseDocuments.Add(receipt);
        await _db.SaveChangesAsync();

        IReadOnlyList<OpenExpenseDocumentDto> open = await OpenDocuments();
        open.Select(d => (d.Kind, d.Id, d.Amount)).ShouldBe(
            [(OpenDocumentKind.Document, receipt.Id, 80m), (OpenDocumentKind.EFactura, invoice.Id, 715m)]);

        invoice.PaidAmount = 715m;
        invoice.PaymentStatus = InvoicePaymentStatus.Paid;
        receipt.LedgerEntryId = Guid.NewGuid();
        await _db.SaveChangesAsync();
        (await OpenDocuments()).ShouldBeEmpty();
    }
}
