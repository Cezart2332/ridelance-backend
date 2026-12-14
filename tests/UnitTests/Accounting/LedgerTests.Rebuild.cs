using Application.Abstractions.Ai;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Refacerea registrelor la deploy: lunile deschise se reconstruiesc cu regulile curente.</summary>
public sealed partial class LedgerTests
{
    private async Task<LedgerRebuildResult> Rebuild()
    {
        ILedgerSource[] sources =
        [
            new BankLedgerSource(_db),
            new PlatformLedgerSource(_db),
            new OblioLedgerSource(_db),
            new EFacturaLedgerSource(_db),
            new DocumentPaymentSource(_db),
        ];
        return (await new RebuildLedgerCommandHandler(_db, sources, Options.Create(_options))
            .Handle(new RebuildLedgerCommand(_pfa), CancellationToken.None)).Value;
    }

    /// <summary>
    /// Starea veche a lui Gabor: plata A.R.R. din bancă trecută „impozit ANAF”, chitanța trecută „card
    /// neconectat” (aport + numerar în RJIP), comisionul BCR neclasificat. După refacere: o plată din bancă,
    /// cheltuială justificată de chitanță, și comisionul bancar. A doua refacere nu mai schimbă nimic.
    /// </summary>
    [Fact]
    public async Task Rebuild_FixesTheOldClassificationAndLinksTheReceipt()
    {
        _db.ExpenseCategoryRules.Add(Category("TAXES_FEES", vehicle: false, DeductibilityType.Percent100, @"AGENTIA TERITORIALA"));
        _db.ExpenseCategoryRules.Add(Category("BANK_FEES", vehicle: false, DeductibilityType.Percent100, null));
        await _db.SaveChangesAsync();
        Transaction(-416m, "A.R.R.Agentia Teritoriala Bucuresti", "Tranzactie efectuata prin George Banking BCR", Day, "RO12TREZ7005069XXX000123");
        Transaction(-0.51m, null, "Comision Procesare prin sistem de compensare a platilor interbancare de mica valoare", Day);
        await Import();

        // Cum le lăsase versiunea veche.
        LedgerEntry arr = await _db.LedgerEntries.SingleAsync(e => e.Amount == -416m);
        (arr.TransactionType, arr.Category, arr.DeductibleAmount, arr.Status) = (LedgerTransactionType.Tax, null, null, LedgerEntryStatus.AutoImported);
        LedgerEntry fee = await _db.LedgerEntries.SingleAsync(e => e.Amount == -0.51m);
        (fee.TransactionType, fee.Category, fee.ProposedClassification, fee.DeductibleAmount, fee.Status) = (LedgerTransactionType.Expense, null, null, null, LedgerEntryStatus.NeedsReview);
        await _db.SaveChangesAsync();
        _receipts.Expense = new ExpenseReceiptReading("A.R.R. Agentia Teritoriala Bucuresti", null, Day, 416m, ["Taxa atestat"]);
        LedgerEntryDto manual = (await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Manual, null)).Value;
        manual.PaymentMethod.ShouldBe(PaymentMethod.Manual);

        LedgerRebuildResult rebuilt = await Rebuild();
        LedgerRebuildResult again = await Rebuild();

        (rebuilt.Skipped, again.Skipped).ShouldBe((false, true));
        rebuilt.Reclassified.ShouldBe(2);
        List<LedgerEntry> live = await _db.LedgerEntries.Where(e => e.Amount != 0).OrderBy(e => e.Amount).ToListAsync();
        live.Count.ShouldBe(2);
        (live[0].Source, live[0].PaymentMethod, live[0].TransactionType, live[0].Category, live[0].SourceDocumentId is not null)
            .ShouldBe((LedgerSource.Bank, PaymentMethod.Bank, LedgerTransactionType.Expense, "TAXES_FEES", true));
        (live[1].TransactionType, live[1].Category, live[1].ProposedClassification).ShouldBe((LedgerTransactionType.Expense, BankClassifications.BankFeeCategory, (BankClassification?)null));
        (await _db.LedgerEntries.SingleAsync(e => e.Id == manual.Id)).Amount.ShouldBe(0m);
    }

    /// <summary>Ce a verificat un om rămâne cum l-a lăsat.</summary>
    [Fact]
    public async Task Rebuild_KeepsVerifiedEntries()
    {
        Transaction(-416m, "A.R.R.Agentia Teritoriala Bucuresti", null, Day, "RO12TREZ7005069XXX000123");
        await Import();
        LedgerEntry arr = await _db.LedgerEntries.SingleAsync();
        (arr.TransactionType, arr.Status) = (LedgerTransactionType.Tax, LedgerEntryStatus.Verified);
        await _db.SaveChangesAsync();

        (await Rebuild()).Reclassified.ShouldBe(0);

        (await _db.LedgerEntries.SingleAsync()).TransactionType.ShouldBe(LedgerTransactionType.Tax);
    }
}
