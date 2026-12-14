using System.Text.Json;
using Application.Abstractions.Ai;
using Application.Accounting;
using Application.Accounting.Contracts;
using Application.Accounting.FiscalRegister;
using Application.Accounting.Ledger;
using Application.Accounting.Periods;
using Application.Accounting.Registers;
using Domain.Accounting;
using Infrastructure.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.Extensions.Options;
using Shouldly;
using SharedKernel;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>
/// Plan registre ca la carte §3.4–3.5: documentul „necunoscut” își așteaptă plata, „Bancă” doar din extras,
/// categoriile învățate pe furnizor, controlul la fiecare import și tabelul cu temeiul legal.
/// </summary>
public sealed partial class LedgerTests
{
    private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);

    private async Task<RegisterExceptionsDto> Exceptions(int year) =>
        (await new GetRegisterExceptionsQueryHandler(_db).Handle(new GetRegisterExceptionsQuery(_pfa, year), CancellationToken.None)).Value;

    private Task<Result<LedgerEntryDto>> Answer(Guid expenseDocumentId, ExpensePaymentChoice payment, Guid? ledgerEntryId = null, DateOnly? date = null, decimal? total = null) =>
        new ConfirmExpenseDocumentCommandHandler(_db, new FixedUser(_accountant), Options.Create(_options))
            .Handle(new ConfirmExpenseDocumentCommand(_pfa, expenseDocumentId, payment, ledgerEntryId, null, null, date, total), CancellationToken.None);

    private Task<Result<LedgerEntryDto>> CreateManual(PaymentMethod method, decimal amount = -50m, string? counterparty = "Papetărie") =>
        new CreateManualLedgerEntryCommandHandler(_db, new FixedUser(_accountant)).Handle(
            new CreateManualLedgerEntryCommand(_pfa, new ManualLedgerEntryRequest(
                Day, "Chitanță 12", counterparty, "Consumabile", LedgerTransactionType.Expense, method, amount, null, "Plată de mână")),
            CancellationToken.None);

    /// <summary>Bonul încărcat fără răspuns își găsește singur plata la importul următor (§3.4, „Necunoscut”).</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUploadedReceipt_FindsItsPayment_WhicheverCameFirst(bool receiptFirst)
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"]);
        Guid document;
        if (receiptFirst)
        {
            document = (await UploadReceipt()).ExpenseDocumentId;
            Transaction(-250m, "OMV PETROM SA", "Plata card", Day.AddDays(1));
            await Import();
        }
        else
        {
            Transaction(-250m, "OMV PETROM SA", "Plata card", Day.AddDays(1));
            await Import();
            document = (await UploadReceipt()).ExpenseDocumentId;
            await Import();
        }

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync(e => e.Amount != 0);
        (payment.Source, payment.PaymentMethod, payment.Amount, payment.Category, payment.SourceDocumentId is not null, payment.DocumentDate)
            .ShouldBe((LedgerSource.Bank, PaymentMethod.Bank, -250m, "FUEL", true, (DateOnly?)Day));
        (await _db.ExpenseDocuments.SingleAsync(d => d.Id == document)).LedgerEntryId.ShouldBe(payment.Id);
        (await _db.AuditLogs.SingleAsync(a => a.Action == "LINK_DOCUMENT_PAYMENT")).Reason
            .ShouldBe("Aceeași sumă (250,00 lei), plata a doua zi după bon, OMV PETROM SA în extras.");
        (await Exceptions(Day.Year)).Groups.ShouldNotContain(g => g.Kind == RegisterExceptionKind.PaymentUnknown);
    }

    /// <summary>Reimportul nu schimbă nimic: aceleași înregistrări, aceleași sume.</summary>
    [Fact]
    public async Task ImportingAgain_ChangesNothing()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 250m, ["Motorina"]);
        await UploadReceipt();
        Transaction(-250m, "OMV PETROM SA", "Plata card", Day);
        Transaction(1850m, "BOLT OPERATIONS OU", "Payout saptamana 40");
        await Import();
        var before = await _db.LedgerEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => new { e.Id, e.Amount, e.DeductibleAmount, e.SourceDocumentId }).ToListAsync();

        IReadOnlyList<LedgerImportResult> again = await Import();

        again.Sum(r => r.Created + r.Updated).ShouldBe(0);
        var after = await _db.LedgerEntries.AsNoTracking().OrderBy(e => e.Id).Select(e => new { e.Id, e.Amount, e.DeductibleAmount, e.SourceDocumentId }).ToListAsync();
        after.ShouldBe(before);
        (await _db.AuditLogs.CountAsync(a => a.Action == "LINK_DOCUMENT_PAYMENT")).ShouldBe(1);
    }

    /// <summary>Ordinea în care sosesc bonurile și plățile nu schimbă perechile: fiecare bon cu plata din ziua lui.</summary>
    [Theory]
    [InlineData(new[] { 0, 1, 2 })]
    [InlineData(new[] { 2, 1, 0 })]
    [InlineData(new[] { 1, 2, 0 })]
    public async Task TheOrderOfArrival_DoesNotChangeThePairs(int[] order)
    {
        DateOnly[] days = [Day, Day.AddDays(4), Day.AddDays(8)];
        foreach (int index in order)
        {
            _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, days[index], 200m, ["Motorina"]);
            await UploadReceipt();
            Transaction(-200m, "OMV PETROM SA", $"Plata card {index}", days[index]);
        }

        await Import();

        List<LedgerEntry> payments = await _db.LedgerEntries.Where(e => e.Amount != 0).OrderBy(e => e.Date).ToListAsync();
        payments.Count.ShouldBe(3);
        payments.ShouldAllBe(p => p.SourceDocumentId != null && p.DocumentDate == null);
        List<ExpenseDocument> documents = await _db.ExpenseDocuments.ToListAsync();
        foreach (LedgerEntry payment in payments)
        {
            documents.Single(d => d.LedgerEntryId == payment.Id).Date.ShouldBe(payment.Date);
        }
    }

    /// <summary>
    /// Fără plată în extras după zilele de așteptare: „Cum a fost plătit?”, cu plata de aceeași sumă de la alt
    /// comerciant ca variantă. Răspunsul „din bancă” leagă documentul de ea.
    /// </summary>
    [Fact]
    public async Task AReceiptWithoutItsPayment_AsksHowItWasPaid_AndTheBankAnswerLinksIt()
    {
        _receipts.Expense = new ExpenseReceiptReading("Kaufland", null, Day, 87.5m, ["Apa"]);
        Guid document = (await UploadReceipt()).ExpenseDocumentId;
        Transaction(-87.5m, "SC ALT MAGAZIN SRL", "Plata card", Day);
        await Import();

        RegisterExceptionItemDto question = (await Exceptions(Day.Year)).Groups.Single(g => g.Kind == RegisterExceptionKind.PaymentUnknown).Items.ShouldHaveSingleItem();
        (question.ExpenseDocumentId, question.Amount, question.Date).ShouldBe(((Guid?)document, -87.5m, Day));
        question.Reason.ShouldBe("Bonul de la Kaufland n-are plata la același comerciant. E una dintre plățile de mai jos?");
        PaymentOptionDto option = question.Payments.ShouldNotBeNull().ShouldHaveSingleItem();
        option.Counterparty.ShouldBe("SC ALT MAGAZIN SRL");

        LedgerEntryDto linked = (await Answer(document, ExpensePaymentChoice.Bank, option.LedgerEntryId)).Value;

        (linked.Id, linked.PaymentMethod, linked.SourceDocumentId is not null).ShouldBe((option.LedgerEntryId, PaymentMethod.Bank, true));
        (await Exceptions(Day.Year)).Groups.ShouldNotContain(g => g.Kind == RegisterExceptionKind.PaymentUnknown);
        (await _db.LedgerEntries.CountAsync(e => e.Amount != 0)).ShouldBe(1);
    }

    /// <summary>Fără nicio plată candidată, răspunsul „numerar” trece bonul în registru ca plată în numerar.</summary>
    [Fact]
    public async Task AReceiptWithoutAnyPayment_IsPaidInCash_WhenTheAdminSaysSo()
    {
        _receipts.Expense = new ExpenseReceiptReading("Kaufland", null, Day, 87.5m, ["Apa"], Number: "77");
        Guid document = (await UploadReceipt()).ExpenseDocumentId;
        await Import();

        RegisterExceptionItemDto question = (await Exceptions(Day.Year)).Groups.Single(g => g.Kind == RegisterExceptionKind.PaymentUnknown).Items.ShouldHaveSingleItem();
        question.Reason.ShouldBe("Bonul nr. 77 de la Kaufland n-are plată în extras. Cum a fost plătit?");
        question.Payments.ShouldNotBeNull().ShouldBeEmpty();
        RegisterStatusDto status = (await new GetRegisterStatusQueryHandler(_db, new GetRefQueryHandler(_db)).Handle(new GetRegisterStatusQuery(_pfa, Day.Year), CancellationToken.None)).Value;
        status.RjipExceptions.ShouldBe(1);

        LedgerEntryDto cash = (await Answer(document, ExpensePaymentChoice.Cash)).Value;

        (cash.PaymentMethod, cash.Amount, cash.Date).ShouldBe((PaymentMethod.Cash, -87.5m, Day));
        (await Exceptions(Day.Year)).Groups.ShouldNotContain(g => g.Kind == RegisterExceptionKind.PaymentUnknown);
    }

    /// <summary>În zilele de așteptare nu se întreabă nimic: plata poate apărea încă în extras.</summary>
    [Fact]
    public async Task AFreshReceipt_WaitsForItsPayment_BeforeAsking()
    {
        _receipts.Expense = new ExpenseReceiptReading("Kaufland", null, Today, 40m, ["Apa"]);
        await UploadReceipt();

        IReadOnlyList<LedgerImportResult> imported = await Import();

        (await Exceptions(Today.Year)).Groups.ShouldNotContain(g => g.Kind == RegisterExceptionKind.PaymentUnknown);
        (await _db.LedgerEntries.CountAsync()).ShouldBe(0);
        // Controlul de la import îl arată totuși: luna nu se închide cu un document fără plată.
        imported.SelectMany(r => r.Notes).ShouldContain("Control: Un document încărcat n-are încă plată: răspunde la „Cum a fost plătit?”.");
    }

    /// <summary>Documentul necitit (G7) întreabă imediat; omul completează data și totalul la răspuns.</summary>
    [Fact]
    public async Task AnUnreadableDocument_AsksAtOnce_AndTakesTheTypedDateAndTotal()
    {
        _receipts.Expense = null;
        Guid document = (await UploadReceipt()).ExpenseDocumentId;

        RegisterExceptionItemDto question = (await Exceptions(Today.Year)).Groups.Single(g => g.Kind == RegisterExceptionKind.PaymentUnknown).Items.ShouldHaveSingleItem();
        question.Amount.ShouldBe(0m);
        question.Reason.ShouldStartWith("Documentul încărcat pe ");
        question.Reason.ShouldEndWith("nu s-a putut citi complet: completează data și totalul, apoi alege cum a fost plătit.");
        (await Answer(document, ExpensePaymentChoice.Cash)).IsFailure.ShouldBeTrue();

        DateOnly typed = Today.AddDays(-1);
        LedgerEntryDto cash = (await Answer(document, ExpensePaymentChoice.Cash, date: typed, total: 33.3m)).Value;

        (cash.Amount, cash.Date, cash.PaymentMethod).ShouldBe((-33.3m, typed, PaymentMethod.Cash));
        ExpenseDocument stored = await _db.ExpenseDocuments.SingleAsync(d => d.Id == document);
        (stored.Total, stored.Date).ShouldBe(((decimal?)33.3m, (DateOnly?)typed));
    }

    /// <summary>Ce s-a citit de pe document nu se rescrie din răspuns: data și totalul tastate contează doar când lipsesc.</summary>
    [Fact]
    public async Task ATypedTotal_DoesNotOverwriteWhatWasRead()
    {
        _receipts.Expense = new ExpenseReceiptReading("Kaufland", null, Day, 87.5m, ["Apa"]);
        Guid document = (await UploadReceipt()).ExpenseDocumentId;

        LedgerEntryDto cash = (await Answer(document, ExpensePaymentChoice.Cash, date: Day.AddDays(3), total: 999m)).Value;

        (cash.Amount, cash.Date).ShouldBe((-87.5m, Day));
    }

    /// <summary>„Bancă” doar cu o tranzacție din extras (G3): o înregistrare manuală e numerar sau card / cont neconectat.</summary>
    [Fact]
    public async Task AManualEntry_IsNeverBank()
    {
        Result<LedgerEntryDto> bank = await CreateManual(PaymentMethod.Bank);
        bank.Error.Code.ShouldBe("Accounting.BankNeedsTransaction");
        bank.Error.Description.ShouldBe(PaymentChannels.BankWithoutTransaction);

        LedgerEntryDto cash = (await CreateManual(PaymentMethod.Cash)).Value;
        Result<LedgerEntryDto> toBank = await Update(cash.Id, """{"paymentMethod":"BANK"}""", "Schimb canalul");

        toBank.IsFailure.ShouldBeTrue();
        toBank.Error.Description.ShouldContain(PaymentChannels.BankWithoutTransaction);
        (await _db.LedgerEntries.AsNoTracking().SingleAsync(e => e.Id == cash.Id)).PaymentMethod.ShouldBe(PaymentMethod.Cash);
        (await Update(cash.Id, """{"paymentMethod":"MANUAL"}""", "Plătit cu cardul personal")).IsSuccess.ShouldBeTrue();
    }

    /// <summary>O tranzacție din extras rămâne „Bancă”: nu devine numerar din ecranul de modificare.</summary>
    [Fact]
    public async Task ABankTransaction_StaysBank()
    {
        Transaction(-300m, "OMV PETROM SA", "Plata card OMV");
        await Import();
        LedgerEntry fuel = await _db.LedgerEntries.SingleAsync();

        Result<LedgerEntryDto> cash = await Update(fuel.Id, """{"paymentMethod":"CASH"}""", "Greșit");

        cash.IsFailure.ShouldBeTrue();
        cash.Error.Description.ShouldContain(PaymentChannels.TransactionNotBank);
    }

    [Fact]
    public void PaymentChannels_AllowStornoAndCorrectionCopies()
    {
        var entry = new LedgerEntry { PaymentMethod = PaymentMethod.Bank, Amount = -10m };
        PaymentChannels.Violation(entry).ShouldBe(PaymentChannels.BankWithoutTransaction);
        entry.StornoOfEntryId = Guid.NewGuid();
        PaymentChannels.Violation(entry).ShouldBeNull();
        entry.StornoOfEntryId = null;
        entry.CorrectsEntryId = Guid.NewGuid();
        PaymentChannels.Violation(entry).ShouldBeNull();
        PaymentChannels.Violation(new LedgerEntry { PaymentMethod = PaymentMethod.Bank, Amount = 0m }).ShouldBeNull();
        PaymentChannels.Violation(new LedgerEntry { PaymentMethod = PaymentMethod.Cash, Amount = -5m, BankTransactionId = Guid.NewGuid() })
            .ShouldBe(PaymentChannels.TransactionNotBank);
    }

    /// <summary>
    /// O plată de bon trecută „Bancă” fără tranzacție (date vechi, G3) își găsește plata la import; până atunci,
    /// controlul lunii o arată.
    /// </summary>
    [Fact]
    public async Task AnOldBankEntryWithoutTransaction_IsLinkedToItsPayment()
    {
        _receipts.Expense = new ExpenseReceiptReading("OMV Petrom", null, Day, 120m, ["Motorina"]);
        LedgerEntryDto manual = (await Confirm((await UploadReceipt()).ExpenseDocumentId, ExpensePaymentChoice.Manual, null)).Value;
        LedgerEntry legacy = await _db.LedgerEntries.SingleAsync(e => e.Id == manual.Id);
        legacy.PaymentMethod = PaymentMethod.Bank;
        await _db.SaveChangesAsync();
        LedgerImportContext context = (await RunLedgerImportCommandHandler.ContextAsync(_db, _pfa, _user, _options, CancellationToken.None))!;
        (await LedgerConsistency.ViolationsAsync(_db, context, Day.AddDays(-5), Day.AddDays(5), CancellationToken.None))
            .ShouldContain("O plată e trecută „bancă” fără tranzacție în extras.");

        Transaction(-120m, "OMV PETROM SA", "Plata card", Day);
        await Import();

        (await _db.LedgerEntries.SingleAsync(e => e.Id == manual.Id)).Amount.ShouldBe(0m);
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync(e => e.Amount != 0);
        (payment.BankTransactionId is not null, payment.SourceDocumentId).ShouldBe((true, manual.SourceDocumentId));
        (await LedgerConsistency.ViolationsAsync(_db, context, Day.AddDays(-5), Day.AddDays(5), CancellationToken.None)).ShouldBeEmpty();
    }

    /// <summary>D4: prima categorie aleasă pentru un furnizor se aplică celorlalte plăți ale lui și importurilor următoare.</summary>
    [Fact]
    public async Task TheFirstCategoryOfASupplier_IsLearned()
    {
        Transaction(-715m, "VMS AUTO SRL", "Factura 1001", Day);
        Transaction(-715m, "VMS AUTO SRL", "Factura 1002", Day.AddDays(6));
        await Import();
        List<LedgerEntry> vms = await _db.LedgerEntries.OrderBy(e => e.Date).ToListAsync();
        vms.ShouldAllBe(e => e.Category == null);

        (await Update(vms[0].Id, """{"category":"CAR_SERVICE"}""", "Reparație")).IsSuccess.ShouldBeTrue();

        (await _db.LedgerEntries.AsNoTracking().SingleAsync(e => e.Id == vms[1].Id)).Category.ShouldBe("CAR_SERVICE");
        SupplierCategoryRule rule = await _db.SupplierCategoryRules.SingleAsync();
        (rule.NameKey, rule.Category).ShouldBe((CounterpartyRules.NameKey("VMS AUTO SRL", null), "CAR_SERVICE"));

        Transaction(-300m, "VMS AUTO S.R.L.", "Factura 1003", Day.AddDays(9));
        await Import();

        (await _db.LedgerEntries.SingleAsync(e => e.Amount == -300m)).Category.ShouldBe("CAR_SERVICE");
    }

    /// <summary>Ultima alegere a omului câștigă; plata personală nu se învață.</summary>
    [Fact]
    public async Task TheLatestChoiceWins_AndPersonalIsNeverLearned()
    {
        Transaction(-715m, "VMS AUTO SRL", "Factura 1001", Day);
        Transaction(-50m, "MEGA IMAGE SRL", "Cumparaturi", Day);
        Transaction(-60m, "MEGA IMAGE SRL", "Cumparaturi", Day.AddDays(1));
        await Import();
        Guid vms = (await _db.LedgerEntries.SingleAsync(e => e.Amount == -715m)).Id;
        Guid mega = (await _db.LedgerEntries.SingleAsync(e => e.Amount == -50m)).Id;

        await Update(vms, """{"category":"CAR_SERVICE"}""", "Reparație");
        await Update(vms, """{"category":"PHONE"}""", "Era abonament");
        await Update(mega, """{"category":"PERSONAL"}""", "Mâncare");

        (await _db.SupplierCategoryRules.SingleAsync()).Category.ShouldBe("PHONE");
        (await _db.LedgerEntries.SingleAsync(e => e.Amount == -60m)).Category.ShouldBeNull();
        (await _db.AuditLogs.CountAsync(a => a.Entity == nameof(SupplierCategoryRule))).ShouldBe(2);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData("AB", null)]
    [InlineData("VMS AUTO SRL", "VMS AUTO")]
    public void SupplierKey_NeedsARealName(string? counterparty, string? expected)
    {
        string? key = SupplierCategories.KeyOf(counterparty);
        if (expected is null)
        {
            key.ShouldBeNull();
        }
        else
        {
            key.ShouldBe(CounterpartyRules.NameKey(expected, null));
        }
    }

    /// <summary>§3.5: fiecare categorie are articolul din Codul fiscal; plata personală devine „prelevare”.</summary>
    [Fact]
    public void EveryCategory_HasItsLegalBasis()
    {
        var builder = new MigrationBuilder("Npgsql.EntityFrameworkCore.PostgreSQL");
        new TestableCategoryLegalBasis().RunUp(builder);
        List<string> updates = [.. builder.Operations.OfType<SqlOperation>().Select(o => o.Sql)];

        string[] categories =
        [
            "FUEL", "EV_CHARGING", "CAR_SERVICE", "CAR_INSURANCE", "CAR_WASH", "CAR_RENTAL", "PHONE", "CASH_REGISTER", "ACCOUNTING",
            "SOFTWARE", "PLATFORM_COMMISSION", "NON_RECOVERABLE_VAT", "BANK_FEES", "TAXES_FEES", "DEPRECIATION", "OTHER_BUSINESS", "PERSONAL",
        ];
        foreach (string category in categories)
        {
            updates.ShouldContain(sql => sql.Contains($"WHERE category = '{category}' AND legal_basis IS NULL", StringComparison.Ordinal) &&
                                         sql.Contains("Cod fiscal art. 68", StringComparison.Ordinal));
        }

        updates.ShouldContain(sql => sql.Contains("'Plată personală a titularului (prelevare)'", StringComparison.Ordinal));
        updates.Single(sql => sql.Contains("'PERSONAL' AND", StringComparison.Ordinal)).ShouldContain("alin. (7) lit. a)");
        updates.Single(sql => sql.Contains("'BANK_FEES' AND", StringComparison.Ordinal)).ShouldContain("'Extrasul de cont'");
        builder.Operations.OfType<CreateTableOperation>().ShouldHaveSingleItem().Name.ShouldBe("supplier_category_rules");
    }

    [Fact]
    public void ACategoryRule_CarriesItsLegalBasis()
    {
        var rule = new ExpenseCategoryRule();
        Application.Accounting.Rules.TaxRuleDtos.Apply(rule, new ExpenseCategoryRuleDto(
            Guid.NewGuid(), " bank_fees ", "Comision", false, DeductibilityType.Percent100, null, new DateOnly(2025, 1, 1), null,
            "  Cod fiscal art. 68 alin. (4) lit. a)  ", " "));

        (rule.Category, rule.LegalBasis, rule.RequiredDocument).ShouldBe(("BANK_FEES", "Cod fiscal art. 68 alin. (4) lit. a)", (string?)null));
        var dto = (ExpenseCategoryRuleDto)Application.Accounting.Rules.TaxRuleDtos.Category(rule);
        dto.LegalBasis.ShouldBe("Cod fiscal art. 68 alin. (4) lit. a)");
        JsonSerializer.Serialize(dto, AccountingJson.Options).ShouldContain("\"legalBasis\"");
    }

    private sealed class TestableCategoryLegalBasis : CategoryLegalBasis
    {
        public void RunUp(MigrationBuilder builder) => Up(builder);
    }
}
