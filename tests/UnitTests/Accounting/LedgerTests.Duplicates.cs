using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Accounting.Registers;
using Application.Documents.GetByUser;
using Application.Expenses;
using Application.Expenses.GetByPfa;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Același bon încărcat de mai multe ori și aceeași plată trecută de două ori în registru.</summary>
public sealed partial class LedgerTests
{
    private async Task<List<DeductibleExpenseResponse>> UploadedList() =>
        (await new GetDeductibleExpensesByPfaQueryHandler(_db, new FixedUser(_accountant)).Handle(new GetDeductibleExpensesByPfaQuery(_pfa, null, null), CancellationToken.None)).Value;

    private Task<Result> RemoveDocument(Guid documentId) =>
        new RemoveDuplicateDocumentCommandHandler(_db, new FixedUser(_accountant)).Handle(new RemoveDuplicateDocumentCommand(_pfa, documentId), CancellationToken.None);

    private Task<Result> RemoveEntry(Guid id) =>
        new RemoveDuplicateEntryCommandHandler(_db, new FixedUser(_accountant)).Handle(new RemoveDuplicateEntryCommand(id), CancellationToken.None);

    /// <summary>Bonul abia citit: suma, data și furnizorul sunt doar în câmpurile citite, nu pe fișă.</summary>
    private DeductibleExpense UnreadSheet(decimal total, DateOnly date, string supplier, string number)
    {
        DeductibleExpense copy = UploadedExpense(total, number: number);
        (copy.AmountRon, copy.ExpenseDate, copy.SupplierName, copy.Status) = (null, null, null, ExpenseStatus.Draft);
        foreach ((string key, string value) in new[]
                 {
                     ("total_amount", total.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                     ("document_date", date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)), ("supplier_name", supplier),
                 })
        {
            _db.ExtractedFields.Add(new ExtractedField { Id = Guid.NewGuid(), DocumentId = copy.DocumentId, FieldKey = key, AiNormalizedValue = value });
        }

        _db.SaveChanges();
        return copy;
    }

    /// <summary>Cazul semnalat: bonul e asociat plății din bancă, iar a doua încărcare rămâne „de rezolvat”.</summary>
    [Fact]
    public async Task SecondUploadOfAPaidReceipt_IsAPossibleDuplicate_AndCanBeRemoved()
    {
        DeductibleExpense original = UploadedExpense(150.08m);
        Transaction(-150.08m, "OMV PETROM", "Plată card", ExpenseDay);
        await Import();
        LedgerEntry bank = await _db.LedgerEntries.SingleAsync();
        (await ReviewExpense(original, "Bank", bank.Id, amount: 150.08m, personal: 0m)).IsSuccess.ShouldBeTrue();
        // Altă poză a aceluiași bon: numărul citit diferă.
        DeductibleExpense copy = UnreadSheet(150.08m, ExpenseDay, "S.C. OMV PETROM S.R.L.", "132890");

        DeductibleExpenseResponse listed = (await UploadedList()).Single(e => e.Id == copy.Id);
        (listed.AmountRon, listed.Reading!.Amount, listed.Reading.Date).ShouldBe(((decimal?)null, 150.08m, ExpenseDay));
        (listed.Duplicate!.DocumentId, listed.Duplicate.LedgerEntryId, listed.Duplicate.Amount).ShouldBe((original.DocumentId, bank.Id, 150.08m));
        (await UploadedList()).Single(e => e.Id == original.Id).Duplicate.ShouldBeNull();
        (await new ExpenseAccountingService(_db, new FixedUser(_accountant)).SuggestAsync(copy, CancellationToken.None)).Duplicate!.LedgerEntryId.ShouldBe(bank.Id);

        (await RemoveDocument(original.DocumentId)).Error.Code.ShouldBe("Accounting.NotADuplicate");
        (await RemoveDocument(copy.DocumentId)).IsSuccess.ShouldBeTrue();
        (await UploadedList()).ShouldHaveSingleItem().Id.ShouldBe(original.Id);
        Document file = await _db.Documents.SingleAsync(d => d.Id == copy.DocumentId);
        (file.IsSuperseded, file.ReplacedByDocumentId).ShouldBe((true, (Guid?)original.DocumentId));
        (await new GetDocumentsByUserQueryHandler(_db).Handle(new GetDocumentsByUserQuery(_user), CancellationToken.None)).Value.ShouldHaveSingleItem().Id.ShouldBe(original.DocumentId);
        (bank.SourceDocumentId, bank.Amount).ShouldBe((original.DocumentId, -150.08m));
    }

    /// <summary>Neplătite încă: rămâne primul încărcat; al doilea și al treilea sunt duplicate.</summary>
    [Fact]
    public async Task SameFileUploadedThreeTimes_KeepsTheFirst()
    {
        List<DeductibleExpense> uploads = [UploadedExpense(75.5m), UploadedExpense(75.5m, number: "X"), UploadedExpense(75.5m, number: "Y")];
        for (int i = 0; i < uploads.Count; i++)
        {
            uploads[i].AmountRon = null;
            Document file = await _db.Documents.SingleAsync(d => d.Id == uploads[i].DocumentId);
            (file.FileSize, file.UploadedAtUtc) = (2_345_678, new DateTime(2026, 8, 11, 8, i, 0, DateTimeKind.Utc));
        }

        await _db.SaveChangesAsync();
        List<DeductibleExpenseResponse> listed = await UploadedList();
        uploads.Select(u => listed.Single(e => e.Id == u.Id).Duplicate?.DocumentId).ShouldBe([null, uploads[0].DocumentId, uploads[0].DocumentId]);
    }

    /// <summary>Cumpărături diferite, nu copii.</summary>
    [Theory]
    [InlineData(150.08, 1, "OMV PETROM", "B2")]
    [InlineData(150.09, 0, "OMV PETROM", "B2")]
    [InlineData(20, 0, "OMV PETROM", "B2")]
    public async Task DifferentPurchases_AreNotDuplicates(decimal amount, int days, string supplier, string number)
    {
        UploadedExpense(amount == 150.09m ? 150.08m : amount);
        DeductibleExpense other = UnreadSheet(amount, ExpenseDay.AddDays(days), supplier, number);
        other.ExtractionJson = null;
        (await UploadedList()).ShouldAllBe(e => e.Duplicate == null);
    }

    /// <summary>A doua alimentare, de aceeași sumă, cu plata ei liberă în extras.</summary>
    [Fact]
    public async Task ReceiptWithItsOwnFreePayment_IsNotADuplicate()
    {
        DeductibleExpense first = UploadedExpense(150.08m);
        Transaction(-150.08m, "OMV PETROM", "Plată card", ExpenseDay);
        Transaction(-150.08m, "OMV PETROM", "Plată card 2", ExpenseDay.AddDays(1));
        await Import();
        LedgerEntry bank = await _db.LedgerEntries.SingleAsync(e => e.Date == ExpenseDay);
        (await ReviewExpense(first, "Bank", bank.Id, amount: 150.08m, personal: 0m)).IsSuccess.ShouldBeTrue();
        UnreadSheet(150.08m, ExpenseDay.AddDays(1), "OMV PETROM", "B2");
        (await UploadedList()).ShouldAllBe(e => e.Duplicate == null);
    }

    /// <summary>1.342 lei, aceeași zi, două documente (bonul și factura), furnizor citit diferit: o singură plată.</summary>
    [Fact]
    public async Task SamePaymentRecordedTwice_IsFlaggedInRjip_AndRemovedOnce()
    {
        DeductibleExpense receipt = UploadedExpense(1342m, number: "8000656037");
        DeductibleExpense invoice = UploadedExpense(1342m, number: "FF TAP 893420");
        invoice.SupplierName = "AUTO SOFT";
        await _db.SaveChangesAsync();
        (await ReviewExpense(receipt, amount: 1342m, personal: 0m)).IsSuccess.ShouldBeTrue();
        (await ReviewExpense(invoice, amount: 1342m, personal: 0m)).IsSuccess.ShouldBeTrue();
        List<LedgerEntry> entries = await _db.LedgerEntries.ToListAsync();
        entries.Count.ShouldBe(2);
        (await RefExpenses()).ShouldBe(1342m);

        RjipView rjip = await Rjip();
        rjip.Rows.Select(r => r.Duplicate!.LedgerEntryId).ShouldBe(rjip.Rows.Select(r => (Guid?)r.LedgerEntryId).Reverse());
        LedgerEntry second = entries.Single(e => e.SourceDocumentId == invoice.DocumentId);
        (await LedgerSupport.DtoAsync(_db, second.Id, CancellationToken.None)).Duplicate!.DocumentId.ShouldBe(receipt.DocumentId);

        (await RemoveEntry(second.Id)).IsSuccess.ShouldBeTrue();
        RjipRow left = (await Rjip()).Rows.ShouldHaveSingleItem();
        (left.CashOut, left.Duplicate).ShouldBe((1342m, (DuplicateOf?)null));
        (await RefExpenses()).ShouldBe(671m);
        (await UploadedList()).ShouldHaveSingleItem().Id.ShouldBe(receipt.Id);
        (await RemoveEntry(entries.Single(e => e.Id != second.Id).Id)).Error.Code.ShouldBe("Accounting.NotADuplicate");
    }

    /// <summary>Tranzacția din extras nu se scoate niciodată; cea adăugată peste ea, da.</summary>
    [Fact]
    public async Task BankTransactionIsNeverRemovable_ButTheCashCopyIs()
    {
        DeductibleExpense receipt = UploadedExpense(1342m);
        (await ReviewExpense(receipt, amount: 1342m, personal: 0m)).IsSuccess.ShouldBeTrue();
        LedgerEntry cash = await _db.LedgerEntries.SingleAsync();
        var bank = new LedgerEntry
        {
            Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Date = ExpenseDay, AccountingPeriod = "2026-08", DocumentLabel = "Extras", Description = "Plată card", Counterparty = "ALTCINEVA",
            Source = LedgerSource.Bank, BankTransactionId = Guid.NewGuid(), PaymentMethod = PaymentMethod.Bank, TransactionType = LedgerTransactionType.Expense, Amount = -1342m, Currency = "RON",
        };
        _db.LedgerEntries.Add(bank);
        await _db.SaveChangesAsync();
        (await RemoveEntry(bank.Id)).Error.Code.ShouldBe("Accounting.NotADuplicate");
        (await RemoveEntry(cash.Id)).IsSuccess.ShouldBeTrue();
        (cash.Amount, bank.Amount).ShouldBe((0m, -1342m));
    }

    private async Task<RjipView> Rjip() =>
        (await new GetRjipQueryHandler(_db).Handle(new GetRjipQuery(_pfa, ExpenseDay, ExpenseDay), CancellationToken.None)).Value;
}
