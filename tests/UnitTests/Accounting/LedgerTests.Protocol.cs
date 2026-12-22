using Application.Accounting.Contracts;
using Application.Accounting.Figures;
using Application.Accounting.FiscalRegister;
using Application.Accounting.Ledger;
using Application.Accounting.Registers;
using Application.Documents.AiVerification;
using Application.Documents.GetByUser;
using Application.Expenses;
using Application.Expenses.Update;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Protocolul: bonul de la restaurant, nota justificativă și plafonul de 2% pe an.</summary>
public sealed partial class LedgerTests
{
    private const string Restaurant = "CASA EXEMPLU SRL";

    private void WithProtocol()
    {
        _db.ExpenseCategoryRules.Add(Category("PROTOCOL", vehicle: false, DeductibilityType.AnnualLimit, null));
        _db.SaveChanges();
    }

    private DeductibleExpense Read(string type, decimal total, string supplier, params (string Key, string Value)[] fields)
    {
        DeductibleExpense sheet = UnreadSheet(total, ExpenseDay, supplier, type == "bon fiscal" ? "0009" : "01");
        (sheet.ItemName, sheet.CatalogCategory) = ("poza.jpg", "Nedefinit");
        foreach (ExtractedField old in _db.ExtractedFields.Where(f => f.DocumentId == sheet.DocumentId && f.FieldKey == "expense_category").ToList())
        {
            old.AiNormalizedValue = "PERSONAL";
        }

        foreach ((string key, string value) in fields.Append(("document_type", type)))
        {
            _db.ExtractedFields.Add(new ExtractedField { Id = Guid.NewGuid(), DocumentId = sheet.DocumentId, FieldKey = key, AiNormalizedValue = value });
        }

        _db.SaveChanges();
        return sheet;
    }

    private DeductibleExpense Receipt(decimal total = 253m) => Read("bon fiscal", total, Restaurant, ("personal_amount", "253"));

    private DeductibleExpense Note(decimal total = 253m, string supplier = "Casa Exemplu", string receipt = "nr. 9/10.08.2026") =>
        Read("Notă justificativă", total, supplier, ("annex_receipt_number", receipt));

    private Task<Result> Attach(DeductibleExpense note, Guid? receipt, Guid? actor = null) =>
        new LinkExpenseNoteCommandHandler(_db, new FixedUser(actor ?? _accountant)).Handle(new LinkExpenseNoteCommand(_pfa, note.Id, receipt), CancellationToken.None);

    private Task<ExpenseSuggestion> Suggest(DeductibleExpense sheet) =>
        new ExpenseAccountingService(_db, new FixedUser(_accountant)).SuggestAsync(sheet, CancellationToken.None);

    private async Task<Result> Pay(DeductibleExpense sheet, string category = "PROTOCOL", string type = "bon fiscal", bool approve = true)
    {
        Result<DeductibleExpenseResponse> saved = await new UpdateDeductibleExpenseCommandHandler(_db, new FixedUser(_accountant), new ExpenseAccountingService(_db, new FixedUser(_accountant)))
            .Handle(new UpdateDeductibleExpenseCommand(_pfa, sheet.Id, category, "Protocol", "x", 253m, 2026, 8, ExpenseDay, Restaurant, null, type, true, "Cash", ExpenseDay,
                null, category, 0m, "0009", null, approve), CancellationToken.None);
        return saved;
    }

    private void AddIncome(decimal amount)
    {
        LedgerEntry income = LedgerSupport.New(_pfa, ExpenseDay, LedgerSource.Manual, null, "Factura 1", "Client", "Încasare", LedgerTransactionType.Income, PaymentMethod.Bank, amount, "RON", LedgerEntryStatus.Verified, new HashSet<string>());
        (income.TaxableIncomeAmount, income.ReconciliationStatus) = (amount, ReconciliationStatus.Matched);
        _db.LedgerEntries.Add(income);
        _db.SaveChanges();
    }

    private async Task<RefView> Ref() => (await new GetRefQueryHandler(_db).Handle(new GetRefQuery(_pfa, 2026), CancellationToken.None)).Value;

    /// <summary>Cazul semnalat: bonul și nota lui, încărcate pe rând.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NoteAndReceipt_AreLinkedByThemselves_InAnyOrder(bool receiptFirst)
    {
        WithProtocol();
        DeductibleExpense first = receiptFirst ? Receipt() : Note();
        DeductibleExpense second = receiptFirst ? Note() : Receipt();
        (DeductibleExpense receipt, DeductibleExpense note) = receiptFirst ? (first, second) : (second, first);

        (await UploadedList()).ShouldAllBe(e => e.Duplicate == null);
        (await ExpenseNotes.LinkAsync(_db, _pfa, CancellationToken.None)).ShouldBe(1);
        await _db.SaveChangesAsync();

        (note.AnnexOfDocumentId, note.AmountRon, note.Status).ShouldBe((receipt.DocumentId, null, ExpenseStatus.Draft));
        ExpenseSuggestion suggestion = await Suggest(receipt);
        (suggestion.Category, suggestion.PersonalAmount, suggestion.NoteDocumentId, suggestion.IsNote).ShouldBe(("PROTOCOL", 0m, note.DocumentId, false));
        suggestion.Categories.Single(c => c.Category == "PROTOCOL").AnnualLimit.ShouldBeTrue();
        List<DeductibleExpenseResponse> listed = await UploadedList();
        listed.Single(e => e.Id == receipt.Id).NoteDocumentId.ShouldBe(note.DocumentId);
        (listed.Single(e => e.Id == note.Id).IsNote, listed.Single(e => e.Id == note.Id).AnnexOfDocumentId).ShouldBe((true, receipt.DocumentId));
        (await ExpenseNotes.LinkAsync(_db, _pfa, CancellationToken.None)).ShouldBe(0);
    }

    /// <summary>Sumă, loc sau două bonuri la fel: AI-ul nu ghicește, propune.</summary>
    [Fact]
    public async Task NoteWithoutASureReceipt_StaysAProposal()
    {
        WithProtocol();
        DeductibleExpense receipt = Receipt();
        DeductibleExpense note = Note(supplier: "Alt Restaurant", receipt: "77");
        (await ExpenseNotes.LinkAsync(_db, _pfa, CancellationToken.None)).ShouldBe(0);
        (await UploadedList()).Single(e => e.Id == note.Id).Receipts!.ShouldHaveSingleItem().DocumentId.ShouldBe(receipt.DocumentId);
        (await Attach(note, receipt.DocumentId)).IsSuccess.ShouldBeTrue();
        note.AnnexOfDocumentId.ShouldBe(receipt.DocumentId);
        (await Attach(note, null)).IsSuccess.ShouldBeTrue();
        note.AnnexOfDocumentId.ShouldBeNull();
        (await Attach(note, note.DocumentId)).Error.Code.ShouldBe("Expense.ReceiptNotFound");
        (await Attach(note, receipt.DocumentId, Guid.NewGuid())).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task Note_CannotBecomeAPayment_UnlessItWasMisread()
    {
        WithProtocol();
        DeductibleExpense note = Note();
        (await Pay(note, type: "Notă justificativă")).Error.Code.ShouldBe("Expense.IsNote");
        _db.ChangeTracker.Clear();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(0);
        (await Pay(note, type: "Bon fiscal")).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.SingleAsync()).Amount.ShouldBe(-253m);
    }

    /// <summary>Bonul trecut deja „personal”: legarea o hotărăște omul, iar plata trece la protocol, cu urmă în audit.</summary>
    [Fact]
    public async Task LinkingANoteToAPaidReceipt_MovesThePaymentToProtocol()
    {
        WithProtocol();
        DeductibleExpense receipt = Receipt();
        (await Pay(receipt, "PERSONAL")).IsSuccess.ShouldBeTrue();
        DeductibleExpense note = Note();
        (await ExpenseNotes.LinkAsync(_db, _pfa, CancellationToken.None)).ShouldBe(0);
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        (await UploadedList()).Single(e => e.Id == note.Id).Receipts!.ShouldHaveSingleItem().LedgerEntryId.ShouldBe(payment.Id);

        (await Attach(note, receipt.DocumentId)).IsSuccess.ShouldBeTrue();
        (payment.Category, payment.DeductibilityType, payment.DeductibleAmount, payment.Amount).ShouldBe(("PROTOCOL", DeductibilityType.AnnualLimit, 253m, -253m));
        (await _db.Documents.SingleAsync(d => d.Id == note.DocumentId)).Status.ShouldBe(DocumentStatus.Verified);
        (await _db.AuditLogs.CountAsync(a => a.Entity == "LedgerEntry" && a.Action == "UPDATE")).ShouldBeGreaterThan(0);
        List<DocumentSummary> files = (await new GetDocumentsByUserQueryHandler(_db).Handle(new GetDocumentsByUserQuery(_user), CancellationToken.None)).Value;
        files.Single(f => f.Id == note.DocumentId).Expense!.LedgerEntryId.ShouldBe(payment.Id);
    }

    /// <summary>10.000 lei venit, 3.000 lei alte cheltuieli: baza 7.000, plafonul 140 din cei 253.</summary>
    [Fact]
    public async Task Protocol_IsWholeInRjip_ButCappedAt2PercentInRef()
    {
        WithProtocol();
        AddIncome(10_000m);
        DeductibleExpense receipt = Receipt();
        DeductibleExpense note = Note();
        await ExpenseNotes.LinkAsync(_db, _pfa, CancellationToken.None);
        await _db.SaveChangesAsync();
        (await Pay(receipt)).IsSuccess.ShouldBeTrue();
        receipt.DeductibleLabel.ShouldBe("Max. 2% pe an");
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync(e => e.Amount < 0);
        LedgerEntry other = LedgerSupport.New(_pfa, ExpenseDay, LedgerSource.Manual, null, "Factura 2", "Contabil", "Contabilitate", LedgerTransactionType.Expense, PaymentMethod.Cash, -3_000m, "RON", LedgerEntryStatus.Verified, new HashSet<string>());
        (other.Category, other.DeductibleAmount, other.ReconciliationStatus) = ("ACCOUNTING", 3_000m, ReconciliationStatus.Matched);
        _db.LedgerEntries.Add(other);
        await _db.SaveChangesAsync();

        RefView view = await Ref();
        (view.Rows[0].Value, view.Rows[1].Value, view.Rows[2].Value).ShouldBe((10_000m, 3_140m, 6_860m));
        RefContribution line = view.Rows[1].Contributions!.Single(c => c.LedgerEntryId == payment.Id);
        line.Value.ShouldBe(140m);
        line.Label.ShouldContain("253,00 lei");
        (await new GetRjipQueryHandler(_db).Handle(new GetRjipQuery(_pfa, ExpenseDay, ExpenseDay), CancellationToken.None)).Value.Rows.ShouldContain(r => r.CashOut == 253m);

        LedgerEntryDto row = await LedgerSupport.DtoAsync(_db, payment.Id, CancellationToken.None);
        (row.RefDeductibleAmount, row.DeductibleAmount, row.NoteDocumentId).ShouldBe((140m, 253m, note.DocumentId));
        (await UploadedList()).Single(e => e.Id == receipt.Id).DeductibleAmount.ShouldBe(140m);
        (await AccountingFigures.LoadAsync(_db, _pfa, 2026, CancellationToken.None)).Expenses.ShouldBe(3_140m);
    }

    /// <summary>Taxele estimate folosesc același plafon ca REF.</summary>
    [Fact]
    public async Task EstimatedTaxes_DeductOnlyTheCappedProtocol()
    {
        WithProtocol();
        _db.PfaMonthlyIncomes.Add(new Domain.PfaRegistrations.PfaMonthlyIncome { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Year = 2026, Month = 8, VenitBolt = 5_000m });
        await _db.SaveChangesAsync();
        Domain.PfaRegistrations.PfaRegistration pfa = await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa);
        var profile = new Domain.FiscalProfiles.PfaTaxProfile { PfaRegistrationId = _pfa, TaxYear = 2026 };
        var provider = new Application.FiscalEstimates.FinancialSnapshotProvider(_db);
        Application.FiscalEstimates.FinancialSnapshot before = await provider.GetAsync(pfa, profile, new DateOnly(2026, 9, 1), CancellationToken.None);
        (await Pay(Receipt())).IsSuccess.ShouldBeTrue();
        Application.FiscalEstimates.FinancialSnapshot after = await provider.GetAsync(pfa, profile, new DateOnly(2026, 9, 1), CancellationToken.None);

        decimal limit = LedgerInvariants.Round((before.GrossIncomeYtd - before.DeductibleExpensesYtd) * 0.02m);
        limit.ShouldBeInRange(1m, 100m);
        after.DeductibleExpensesYtd.ShouldBe(before.DeductibleExpensesYtd + limit);
    }

    [Theory]
    [InlineData(10_000, 3_000, 253, 140)]
    [InlineData(100_000, 3_000, 253, 253)]
    [InlineData(1_000, 3_000, 253, 0)]
    [InlineData(10_000, 3_000, -253, -253)]
    public void ProtocolLimit_IsTwoPercentOfTheRemainingBase(decimal gross, decimal others, decimal protocol, decimal allowed) =>
        ProtocolLimit.Allowed(gross, others, protocol).ShouldBe(allowed);

    [Fact]
    public void ProtocolLimit_SplitsExactly()
    {
        ProtocolLimit.Split([100m, 100m, 100m], 100m).ShouldBe([33.33m, 33.33m, 33.34m]);
        ProtocolLimit.Split([100m, 50m], 200m).ShouldBe([100m, 50m]);
        ProtocolLimit.Split([], 0m).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Notă justificativă", true)]
    [InlineData("NOTA JUSTIFICATIVA", true)]
    [InlineData("Referat de protocol", true)]
    [InlineData("bon fiscal", false)]
    [InlineData("Notă de plată", false)]
    [InlineData(null, false)]
    public void Note_IsRecognisedByItsType(string? type, bool note) => ExpenseNotes.IsNote(type).ShouldBe(note);

    [Fact]
    public void AiCatalog_AsksForTheReceiptOfTheNote() =>
        DocumentAiCatalog.FieldSpec(DocumentCategory.Cheltuiala, ExpenseNotes.ReceiptNumberField).ShouldNotBeNull();
}
