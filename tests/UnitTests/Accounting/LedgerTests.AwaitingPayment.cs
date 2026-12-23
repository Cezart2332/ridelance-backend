using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Expenses;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Bonul plătit cu cardul se salvează fără tranzacție; reconcilierea îl leagă când plata apare în extras.</summary>
public sealed partial class LedgerTests
{
    private void Printed(DeductibleExpense sheet, string key, string value)
    {
        _db.ExtractedFields.Add(new ExtractedField { Id = Guid.NewGuid(), DocumentId = sheet.DocumentId, FieldKey = key, AiNormalizedValue = value });
        _db.SaveChanges();
    }

    private async Task<LedgerEntry?> PaymentOf(DeductibleExpense sheet) =>
        await _db.LedgerEntries.SingleOrDefaultAsync(e => e.SourceDocumentId == sheet.DocumentId);

    [Fact]
    public async Task CardReceipt_IsSavedWithoutAPayment_AndLinksWhenTheTransactionArrives()
    {
        DeductibleExpense expense = UploadedExpense();
        DeductibleExpenseResponse saved = (await ReviewExpense(expense, "Bank", approve: true)).Value;
        (saved.AwaitingPayment, saved.LedgerEntryId).ShouldBe((true, (Guid?)null));
        (await _db.LedgerEntries.CountAsync()).ShouldBe(0);
        (await UploadedList()).Single().AwaitingPayment.ShouldBeTrue();
        ExpenseSuggestion waiting = await Suggest(expense);
        (waiting.PaymentMethod, waiting.PersonalAmount, waiting.LedgerEntryId).ShouldBe(("Bank", 20m, (Guid?)null));

        await Import();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(0);

        Transaction(-320m, "OMV PETROM SA", "Plată card", ExpenseDay.AddDays(2));
        await Import();
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        (payment.SourceDocumentId, payment.Category, payment.PersonalAmount, payment.DeductibleAmount, payment.DocumentDate, payment.ReconciliationStatus)
            .ShouldBe((expense.DocumentId, "FUEL", 20m, 150m, (DateOnly?)ExpenseDay, ReconciliationStatus.Matched));
        DeductibleExpenseResponse listed = (await UploadedList()).Single();
        (listed.AwaitingPayment, listed.LedgerEntryId, listed.PaymentMethod).ShouldBe((false, payment.Id, "Bank"));
        (await _db.ExpenseDocuments.SingleAsync()).LedgerEntryId.ShouldBe(payment.Id);

        await Import();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task CardReceipt_WhosePaymentIsAlreadyInTheStatement_LinksOnSave()
    {
        DeductibleExpense expense = UploadedExpense(number: "BF7");
        (await _db.Documents.SingleAsync(d => d.Id == expense.DocumentId)).Status = DocumentStatus.Rejected;
        Transaction(-320m, "OMV PETROM SA", "Plată card", ExpenseDay.AddDays(1));
        await Import();
        (await PaymentOf(expense)).ShouldBeNull();

        (await _db.Documents.SingleAsync(d => d.Id == expense.DocumentId)).Status = DocumentStatus.Pending;
        await _db.SaveChangesAsync();
        DeductibleExpenseResponse saved = (await ReviewExpense(expense, "Bank")).Value;
        (saved.AwaitingPayment, saved.PaymentDate).ShouldBe((false, (DateOnly?)ExpenseDay.AddDays(1)));
        (await _db.LedgerEntries.SingleAsync()).SourceDocumentId.ShouldBe(expense.DocumentId);

        // Contabilul aprobă ce s-a legat singur; formularul deschis dinainte trimite tot „card”, fără tranzacție.
        (await ReviewExpense(expense, "Bank")).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    /// <summary>Bonul încărcat și neconfirmat intră și el la reconciliere; prima confirmare nu cere motiv.</summary>
    [Fact]
    public async Task UnconfirmedReceipt_IsReconciledToo_AndStaysADraft()
    {
        DeductibleExpense draft = UnreadSheet(150.08m, ExpenseDay, "OMV PETROM", "132890");
        Printed(draft, "personal_amount", "10,08");
        Transaction(-150.08m, "OMV PETROM SA", "Plată card", ExpenseDay.AddDays(1));
        await Import();

        LedgerEntry payment = (await PaymentOf(draft)).ShouldNotBeNull();
        (payment.Category, payment.PersonalAmount, payment.DeductibleAmount).ShouldBe(("FUEL", 10.08m, 70m));
        (draft.Status, draft.AmountRon, draft.ExpenseDate, draft.CatalogCategory, draft.DeductibleLabel).ShouldBe((ExpenseStatus.Draft, 150.08m, ExpenseDay, "FUEL", "50%"));
        (await Suggest(draft)).AutoLinked.ShouldBeTrue();
        (await ReviewExpense(draft, "Bank", amount: 150.08m, personal: 0m)).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.SingleAsync()).PersonalAmount.ShouldBe(0m);

        // De aici e o corecție.
        (await Suggest(draft)).AutoLinked.ShouldBeFalse();
        (await ReviewExpense(draft, "Bank", amount: 150.08m, personal: 5m)).Error.ShouldBe(Application.Accounting.AccountingErrors.ReasonRequired);
    }

    /// <summary>Extrasul întârzie după weekend: bonul pe care scrie CARD așteaptă 5 zile, celelalte 3.</summary>
    [Theory]
    [InlineData("CARD", 5, true)]
    [InlineData("Card bancar", 4, true)]
    [InlineData("CARD", 6, false)]
    [InlineData(null, 3, true)]
    [InlineData(null, 4, false)]
    [InlineData("NUMERAR", 0, false)]
    public async Task HowLongAReceiptWaits_DependsOnWhatItSays(string? printed, int days, bool linked)
    {
        DeductibleExpense draft = UnreadSheet(99.5m, ExpenseDay, "OMV PETROM", "1");
        if (printed is not null)
        {
            Printed(draft, "payment_on_receipt", printed);
        }

        Transaction(-99.5m, "OMV PETROM SA", "Plată card", ExpenseDay.AddDays(days));
        await Import();
        (await PaymentOf(draft) is not null).ShouldBe(linked);
    }

    /// <summary>Nu ghicește: alt comerciant, valută, copie a aceluiași bon.</summary>
    [Fact]
    public async Task UnsureReceipts_KeepWaiting()
    {
        DeductibleExpense other = UnreadSheet(41.5m, ExpenseDay, "RESTAURANT ALFA SRL", "1");
        DeductibleExpense euro = UnreadSheet(62.5m, ExpenseDay, "OMV PETROM", "2");
        (await _db.ExtractedFields.SingleAsync(f => f.DocumentId == euro.DocumentId && f.FieldKey == "currency")).AiNormalizedValue = "EUR";
        DeductibleExpense first = UnreadSheet(83.5m, ExpenseDay, "OMV PETROM", "3");
        DeductibleExpense copy = UnreadSheet(83.5m, ExpenseDay, "OMV PETROM", "3");
        copy.Document.UploadedAtUtc = first.Document.UploadedAtUtc.AddMinutes(5);
        Transaction(-41.5m, "MAGAZIN BETA", "Plată card", ExpenseDay);
        Transaction(-62.5m, "OMV PETROM SA", "Plată card", ExpenseDay);
        Transaction(-83.5m, "OMV PETROM SA", "Plată card", ExpenseDay);
        await Import();

        (await PaymentOf(other)).ShouldBeNull();
        (await PaymentOf(euro)).ShouldBeNull();
        (await PaymentOf(first)).ShouldNotBeNull();
        (await PaymentOf(copy)).ShouldBeNull();
    }

    /// <summary>Alt CUI pe bon: aprobat de contabil intră în calcul, confirmat doar de client rămâne de verificat.</summary>
    [Theory]
    [InlineData(true, ReconciliationStatus.Matched)]
    [InlineData(false, ReconciliationStatus.NeedsReview)]
    public async Task ApprovalGivenBeforeThePayment_IsKept(bool approve, ReconciliationStatus expected)
    {
        DeductibleExpense expense = UploadedExpense(buyer: OtherCui);
        (await ReviewExpense(expense, "Bank", approve: approve)).IsSuccess.ShouldBeTrue();
        Transaction(-320m, "OMV PETROM SA", "Plată card", ExpenseDay);
        await Import();
        (await _db.LedgerEntries.SingleAsync()).ReconciliationStatus.ShouldBe(expected);
    }

    /// <summary>Bonul de la restaurant în așteptare, nota venită între timp: plata intră direct la Protocol.</summary>
    [Fact]
    public async Task WaitingReceipt_WithItsNote_BecomesProtocol()
    {
        WithProtocol();
        DeductibleExpense receipt = Receipt();
        DeductibleExpense note = Note();
        Transaction(-253m, "CASA EXEMPLU", "Plată card", ExpenseDay.AddDays(1));
        await Import();
        LedgerEntry payment = (await PaymentOf(receipt)).ShouldNotBeNull();
        (payment.Category, payment.PersonalAmount, note.AnnexOfDocumentId).ShouldBe(("PROTOCOL", 0m, receipt.DocumentId));
    }

    /// <summary>La PFAlone nimic nu intră singur în registre: nu promitem o așteptare care nu se termină.</summary>
    [Fact]
    public async Task PfaAlone_IsToldToRecordTheCardPayment()
    {
        DeductibleExpense expense = UploadedExpense();
        _db.UserSubscriptions.Add(new Domain.Payments.UserSubscription
        {
            Id = Guid.NewGuid(), UserId = _user, Plan = Domain.Payments.SubscriptionPlan.PfaAlone, Status = Domain.Payments.SubscriptionStatus.Active,
        });
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense, "Bank")).Error.Code.ShouldBe("Expense.OwnBooks");
    }

    [Fact]
    public async Task WaitingReceipt_CanStillBeChangedToCash()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense, "Bank")).IsSuccess.ShouldBeTrue();
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.SingleAsync()).PaymentMethod.ShouldBe(PaymentMethod.Cash);
        (await UploadedList()).Single().AwaitingPayment.ShouldBeFalse();
    }
}
