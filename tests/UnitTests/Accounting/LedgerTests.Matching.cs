using Application.Abstractions.Ai;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Accounting.Periods;
using Application.Accounting.Registers;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using SharedKernel;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Potrivirea bon ↔ plată ca la tieout și validările după citire, ca la pfasimplu.</summary>
public sealed partial class LedgerTests
{
    private Task<Result<ExpenseDocumentUploadResult>> UploadFile(byte[] content) =>
        new UploadExpenseDocumentCommandHandler(_db, Files(), _receipts, new FixedUser(_accountant), Options.Create(_options))
            .Handle(new UploadExpenseDocumentCommand(_pfa, new LedgerUpload("bon.jpg", "image/jpeg", content)), CancellationToken.None);

    /// <summary>Două plăți la fel de potrivite (aceeași zi, același comerciant): nu se ghicește, plata întreabă „Bon de ales”.</summary>
    [Fact]
    public async Task EqualPayments_BecomeAQuestion_AndTheAdminChooses()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"]);
        LedgerEntryDto manual = (await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Manual, null)).Value;
        Transaction(-250m, "OMV PETROM SA", "Plata card", Day);
        Transaction(-250m, "OMV PETROM SA", "Plata card 2", Day);

        await Import();

        (await _db.LedgerEntries.CountAsync(e => e.Amount != 0)).ShouldBe(3);
        RegisterExceptionsDto exceptions = (await new GetRegisterExceptionsQueryHandler(_db).Handle(new GetRegisterExceptionsQuery(_pfa, Day.Year), CancellationToken.None)).Value;
        RegisterExceptionGroupDto choose = exceptions.Groups.Single(g => g.Kind == RegisterExceptionKind.DocumentToChoose);
        choose.Items.Count.ShouldBe(2);
        RegisterExceptionItemDto first = choose.Items[0];
        first.Documents.ShouldNotBeNull().ShouldHaveSingleItem().LedgerEntryId.ShouldBe(manual.Id);
        first.Documents![0].Why.ShouldContain("Aceeași sumă (250,00 lei), aceeași zi");

        LedgerEntryDto linked = (await new LinkPaymentToDocumentCommandHandler(_db, new FixedUser(_accountant))
            .Handle(new LinkPaymentToDocumentCommand(first.LedgerEntryId, manual.Id), CancellationToken.None)).Value;

        (linked.PaymentMethod, linked.SourceDocumentId is not null).ShouldBe((PaymentMethod.Bank, true));
        (await _db.LedgerEntries.CountAsync(e => e.Amount != 0)).ShouldBe(2);
        (await _db.AuditLogs.SingleAsync(a => a.Action == "LINK_DOCUMENT_PAYMENT")).Reason.ShouldStartWith("Bonul ales de admin.");
    }

    /// <summary>Plata din ziua bonului bate plata de peste două zile: perechea cea mai bună pentru ambele.</summary>
    [Fact]
    public async Task TheClosestPaymentWins()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"], PaymentOnReceipt: "CARD");
        await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Cash, null);
        Transaction(-250m, "OMV PETROM SA", "Plata card", Day.AddDays(2));
        Transaction(-250m, "OMV PETROM SA", "Plata card", Day);

        await Import();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync(e => e.SourceDocumentId != null && e.Amount != 0);
        (payment.Date, payment.PaymentMethod).ShouldBe((Day, PaymentMethod.Bank));
        (await _db.AuditLogs.SingleAsync(a => a.Action == "LINK_DOCUMENT_PAYMENT")).Reason
            .ShouldBe("Aceeași sumă (250,00 lei), aceeași zi, OMV PETROM SA în extras, pe bon scrie CARD.");
    }

    /// <summary>Pe bon scrie NUMERAR: plata din bancă cu aceeași sumă e altceva, nu se leagă.</summary>
    [Fact]
    public async Task AReceiptPaidInCash_IsNeverLinkedToTheBank()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"], PaymentOnReceipt: "NUMERAR");
        await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Cash, null);
        Transaction(-250m, "OMV PETROM SA", "Plata card", Day);

        await Import();

        (await _db.LedgerEntries.CountAsync(e => e.Amount != 0)).ShouldBe(2);
        (await _db.LedgerEntries.CountAsync(e => e.PaymentMethod == PaymentMethod.Cash && e.Amount != 0)).ShouldBe(1);
    }

    /// <summary>Același fișier încărcat din nou: aceeași citire, fără a doua cerere la AI; după confirmare, refuzat.</summary>
    [Fact]
    public async Task TheSameFileTwice_IsTheSameDocument()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"]);
        byte[] photo = [7, 7, 7];
        ExpenseDocumentUploadResult first = (await UploadFile(photo)).Value;
        ExpenseDocumentUploadResult again = (await UploadFile(photo)).Value;

        again.ExpenseDocumentId.ShouldBe(first.ExpenseDocumentId);
        _receipts.ExpenseReads.ShouldBe(1);
        await Confirm(first.ExpenseDocumentId, ExpensePaymentChoice.Cash, null);

        Result<ExpenseDocumentUploadResult> third = await UploadFile(photo);
        third.Error.Code.ShouldBe("Accounting.ExpenseDocumentDuplicate");
        (await _db.ExpenseDocuments.CountAsync()).ShouldBe(1);
    }

    /// <summary>Altă poză a aceluiași bon (același CUI, număr, dată și total), deja în registru: refuzată.</summary>
    [Fact]
    public async Task TheSameReceiptPhotographedAgain_IsRefused()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", "1590082", Day, 250m, ["Motorina"], Number: "0042");
        await Confirm((await UploadFile([1])).Value.ExpenseDocumentId, ExpensePaymentChoice.Cash, null);

        Result<ExpenseDocumentUploadResult> again = await UploadFile([2]);

        again.Error.Code.ShouldBe("Accounting.ExpenseDocumentDuplicate");
        again.Error.Description.ShouldContain(Day.ToString("dd.MM.yyyy", System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>Validările după citire: CUI greșit, total diferit de suma liniilor, dată în viitor, câmpuri lipsă.</summary>
    [Fact]
    public void ReceiptChecks_ExplainWhatIsWrong()
    {
        var today = new DateOnly(2026, 12, 14);
        HashSet<string> closed = ["2026-11"];
        ReceiptChecks.Issues(new ExpenseReceiptReading("OMV", "1590082", new DateOnly(2026, 12, 10), 30m, [], [new ReceiptLine("A", 10m), new ReceiptLine("B", 20m)]), today, closed)
            .ShouldBeEmpty();
        ReceiptChecks.Issues(new ExpenseReceiptReading("OMV", "1590083", new DateOnly(2026, 12, 20), 31m, [], [new ReceiptLine("A", 10m), new ReceiptLine("B", 20m)]), today, closed)
            .ShouldBe(["Data 20.12.2026 e în viitor.", "CUI-ul comerciantului (1590083) nu e valid.", "Totalul (31,00 lei) nu e suma liniilor (30,00 lei)."]);
        ReceiptChecks.Issues(new ExpenseReceiptReading(null, null, new DateOnly(2026, 11, 3), null, []), today, closed)
            .ShouldBe(["Totalul nu s-a citit.", "Luna 11.2026 e închisă.", "Comerciantul nu s-a citit."]);
    }

    /// <summary>BCR: plata cu cardul n-are contrapartidă; comerciantul (tăiat) e în detalii.</summary>
    [Theory]
    [InlineData("Tranzactie comerciant - Tranz Nr card XXXXXX1401, Suma platita 163.49 RON. Comision 0 RON. Locatie 12345678 RO LUKO", "LUKOIL")]
    [InlineData("Tranzactie comerciant. Locatie BUCURESTI 4421 RO MCD", "MCDONALDS")]
    [InlineData("Tranzactie comerciant. Locatie 991 RO FARMACIA TEI", "FARMACIA TEI")]
    [InlineData("Tranzactie comerciant - Tranz: Nr card 510161XXXXXX0887, Ref 905070980623, Suma platita 440 RON. Comision: 0 RON. Locatie: 30150131 RO ZEUS SERVICE SRL BUCURESTI. Data_Ora: 09-12-2026 10:23:07", "ZEUS SERVICE SRL")]
    [InlineData("Tranzactie comerciant - Tranz: Nr card 510161XXXXXX0887, Ref 904987244279, Suma platita 1034.97 RON. Comision: 0 RON. Locatie: 206FF102 RO MJD PRESTIGE T.MAG BUCURESTI. Data_Ora: 03-12-2026 15:34:13", "MJD PRESTIGE T.MAG")]
    [InlineData("Tranzactie comerciant. Locatie MIMIB893", null)]
    [InlineData("Plata card OMV", "OMV PETROM")]
    public void CardMerchant_FromBcrDetails(string details, string? merchant) =>
        CardMerchants.FromDetails(details).ShouldBe(merchant);

    /// <summary>Alte bănci, alt format: se acceptă doar un singur comerciant cunoscut, numit întreg, ca cuvânt.</summary>
    [Theory]
    [InlineData("Plata la POS non-BT cu card VISA epos 12/10/2026 LIDL DISCOUNT SRL BUCURESTI", "LIDL")]
    [InlineData("Cumparare POS 10-10-2026 Nr. card: 4XXX Terminal: KAUFLAND 1234 BUCURESTI", "KAUFLAND")]
    [InlineData("Card payment: Mega Image 0412", "MEGA IMAGE")]
    [InlineData("OMV PETROM MARKETING SRL 4471", "OMV PETROM")]
    [InlineData("Plata comerciant McDonald's 123 Brasov", "MCDONALDS")]
    [InlineData("Plata RCS & RDS abonament", "DIGI")]
    [InlineData("Plata Lidl si Kaufland", null)]
    [InlineData("Transfer cont molid", null)]
    [InlineData("PROFITUL SRL factura", null)]
    [InlineData("Comision administrare cont", null)]
    public void CardMerchant_FromAnyBank(string details, string? merchant) =>
        CardMerchants.FromDetails(details).ShouldBe(merchant);

    [Fact]
    public async Task ACardPaymentAtAnotherBank_GetsItsMerchantAndCategory()
    {
        Transaction(-210m, null, "Plata la POS non-BT cu card VISA epos 12/10/2026 OMV PETROM 4471 BRASOV", Day);

        await Import();

        LedgerEntry fuel = await _db.LedgerEntries.SingleAsync();
        (fuel.Counterparty, fuel.Category, fuel.PaymentMethod).ShouldBe(("OMV PETROM", "FUEL", PaymentMethod.Bank));
    }

    [Fact]
    public async Task ACardPaymentWithoutCounterparty_GetsItsMerchantAndCategory()
    {
        Transaction(-163.49m, null, "Tranzactie comerciant - Tranz Nr card XXXXXX1401, Suma platita 163.49 RON. Comision 0 RON. Locatie 12345678 RO OMV", Day);

        await Import();

        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.Counterparty, entry.Category).ShouldBe(("OMV PETROM", "FUEL"));
    }

    /// <summary>Invariantul: o lună cu un bon care nu mai justifică nicio plată sau cu o tranzacție lipsă nu se poate închide.</summary>
    [Fact]
    public async Task Consistency_BlocksTheMonthWhenADocumentLostItsPayment()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"]);
        LedgerEntryDto cash = (await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Cash, null)).Value;
        Transaction(-80m, "ORANGE ROMANIA", "Abonament", Day);
        await Import();
        string period = LedgerSupport.PeriodOf(Day);

        ReconciliationControlDto ok = (await MonthOf(period)).Controls.Single(c => c.Control == ReconciliationControl.Consistency);
        ok.Passed.ShouldBeTrue();

        LedgerEntry entry = await _db.LedgerEntries.SingleAsync(e => e.Id == cash.Id);
        LedgerSupport.Void(entry, "test");
        await _db.SaveChangesAsync();
        Transaction(-90m, "ORANGE ROMANIA", "Abonament 2", Day);

        ReconciliationControlDto broken = (await MonthOf(period)).Controls.Single(c => c.Control == ReconciliationControl.Consistency);
        broken.Passed.ShouldBeFalse();
        broken.Detail.ShouldContain("O tranzacție din extras nu e încă în registru.");
        broken.Detail.ShouldContain("nu justifică nicio plată");
    }
}
