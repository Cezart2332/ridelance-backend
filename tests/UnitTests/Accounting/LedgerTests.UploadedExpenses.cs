using Application.Accounting;
using Application.Accounting.Contracts;
using Application.Accounting.FiscalRegister;
using Application.Accounting.Ledger;
using Application.Accounting.Months;
using Application.Accounting.Registers;
using Application.Documents.GetByUser;
using Application.Documents.UpdateStatus;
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

public sealed partial class LedgerTests
{
    private static readonly DateOnly ExpenseDay = new(2026, 8, 10);

    private DeductibleExpense UploadedExpense(decimal amount = 320m, string? buyer = null, string number = "BF100")
    {
        _db.PfaAccountingSettings.Single(s => s.PfaRegistrationId == _pfa).ValueJson = "\"50_PERCENT\"";
        _db.PfaRegistrations.Single(p => p.Id == _pfa).AssignedContabilId = _accountant;
        var document = new Document { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, UserId = _user,
            Category = DocumentCategory.Cheltuiala, OriginalFileName = "bon-combustibil.pdf", ContentType = "application/pdf" };
        var expense = new DeductibleExpense { Id = Guid.NewGuid(), UserId = _user, PfaRegistrationId = _pfa, DocumentId = document.Id,
            ItemName = "Combustibil auto", CatalogCategory = "Auto/Moto", DeductibleLabel = "50%", AmountRon = amount,
            Year = 2026, Month = 8, ExpenseDate = ExpenseDay, SupplierName = "OMV PETROM", Status = ExpenseStatus.Confirmed, CreatedByUserId = _user };
        _db.Documents.Add(document);
        _db.DeductibleExpenses.Add(expense);
        foreach ((string key, string? value) in new[] { ("supplier_cui", "12345674"), ("document_number", number), ("beneficiary_cui", buyer), ("expense_category", "FUEL"), ("currency", "RON") })
        {
            if (value != null)
            {
                _db.ExtractedFields.Add(new ExtractedField { Id = Guid.NewGuid(), DocumentId = document.Id, FieldKey = key, AiNormalizedValue = value });
            }
        }
        _db.SaveChanges();
        return expense;
    }

    private Task<Result<DeductibleExpenseResponse>> ReviewExpense(DeductibleExpense expense, string method = "Cash", Guid? bank = null,
        decimal amount = 320m, decimal personal = 20m, bool approve = false, Guid? actor = null, string? reason = null) =>
        new UpdateDeductibleExpenseCommandHandler(_db, new FixedUser(actor ?? _accountant), new ExpenseAccountingService(_db, new FixedUser(actor ?? _accountant)))
            .Handle(new UpdateDeductibleExpenseCommand(_pfa, expense.Id, "FUEL", "Combustibil", "100% trimis de client", amount, 2026, 8,
                ExpenseDay, "OMV PETROM", null, "Bon fiscal", true, method, ExpenseDay, bank, "FUEL", personal, null, reason, approve), CancellationToken.None);

    [Fact]
    public async Task UploadedFuel_UsesPfaRules_NotClientPercentage_AndSplitsPersonalItems()
    {
        DeductibleExpense expense = UploadedExpense();
        ExpenseSuggestion suggestion = await new ExpenseAccountingService(_db, new FixedUser(_user)).SuggestAsync(expense, CancellationToken.None);
        suggestion.Category.ShouldBe("FUEL");
        suggestion.Categories.Single(c => c.Category == "FUEL").Percent.ShouldBe(50m);
        (await ReviewExpense(expense, approve: true)).IsSuccess.ShouldBeTrue();
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        payment.Amount.ShouldBe(-320m);
        payment.PersonalAmount.ShouldBe(20m);
        payment.DeductibleAmount.ShouldBe(150m);
        expense.DeductibleLabel.ShouldBe("50%");
        (await _db.Documents.SingleAsync(d => d.Id == expense.DocumentId)).Status.ShouldBe(DocumentStatus.Verified);
        (await new GetRjipQueryHandler(_db).Handle(new GetRjipQuery(_pfa, ExpenseDay, ExpenseDay), CancellationToken.None)).Value.Rows.Single().CashOut.ShouldBe(320m);
        (await new GetRefQueryHandler(_db).Handle(new GetRefQuery(_pfa, 2026), CancellationToken.None)).Value.Rows[1].Value.ShouldBe(150m);
    }

    [Fact]
    public async Task UploadedFuel_100PercentSettingIsAppliedAtPaymentDate()
    {
        DeductibleExpense expense = UploadedExpense();
        VehicleDeductibility(new DateOnly(2026, 8, 1), "100_PERCENT");
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense)).Value.DeductibleAmount.ShouldBe(300m);
    }

    [Fact]
    public async Task UploadedReceipt_ReusesOneExistingBankPayment()
    {
        DeductibleExpense expense = UploadedExpense();
        Transaction(-320m, "OMV PETROM", "Plată card", ExpenseDay);
        await Import();
        LedgerEntry bank = await _db.LedgerEntries.SingleAsync();
        ExpenseSuggestion suggestion = await new ExpenseAccountingService(_db, new FixedUser(_accountant)).SuggestAsync(expense, CancellationToken.None);
        suggestion.Payments.ShouldHaveSingleItem().Id.ShouldBe(bank.Id);
        (await ReviewExpense(expense, "Bank", bank.Id)).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
        bank.SourceDocumentId.ShouldBe(expense.DocumentId);
        (await ReviewExpense(expense, "Bank", bank.Id, reason: "Verificare repetată")).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task UploadedInvoice_Unpaid_DoesNotInventAPaymentOrTaxDeduction()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense, "Unpaid")).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(0);
        (await new GetRefQueryHandler(_db).Handle(new GetRefQuery(_pfa, 2026), CancellationToken.None)).Value.Rows[1].Value.ShouldBe(0m);
        var profile = new Domain.FiscalProfiles.PfaTaxProfile { TaxYear = 2026 };
        Application.FiscalEstimates.FinancialSnapshot snapshot = await new Application.FiscalEstimates.FinancialSnapshotProvider(_db)
            .GetAsync(await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa), profile, new DateOnly(2026, 8, 31), CancellationToken.None);
        snapshot.DeductibleExpensesYtd.ShouldBe(0m);
    }

    [Fact]
    public async Task ProfitEstimate_UsesActualDeductiblePortion_NotReceiptTotal()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        var profile = new Domain.FiscalProfiles.PfaTaxProfile { TaxYear = 2026 };
        Application.FiscalEstimates.FinancialSnapshot snapshot = await new Application.FiscalEstimates.FinancialSnapshotProvider(_db)
            .GetAsync(await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa), profile, new DateOnly(2026, 8, 31), CancellationToken.None);
        snapshot.DeductibleExpensesYtd.ShouldBe(150m);
    }

    [Fact]
    public async Task AnafInvoiceAlreadyMatchedToBank_ThenUpload_UsesSamePayment()
    {
        DeductibleExpense expense = UploadedExpense();
        Transaction(-320m, "OMV PETROM", "Factura BF100", ExpenseDay);
        var invoice = new EFacturaMessage { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Kind = EFacturaMessageKind.Received,
            InvoiceNumber = "BF100", SupplierCif = "RO12345674", SupplierName = "OMV PETROM", TotalAmount = 320m, IssueDate = ExpenseDay, Currency = "RON" };
        _db.EFacturaMessages.Add(invoice);
        await _db.SaveChangesAsync();
        await Import();
        LedgerEntry bank = await _db.LedgerEntries.SingleAsync();
        bank.EFacturaMessageId.ShouldBe(invoice.Id);
        (await ReviewExpense(expense, "Bank", bank.Id)).IsSuccess.ShouldBeTrue();
        bank.SourceDocumentId.ShouldBe(expense.DocumentId);
        invoice.PaidAmount.ShouldBe(320m);
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task CashExpense_CanBeCorrectedInPlaceWithReason_ClosedPeriodsBlockCorrections()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        (await ReviewExpense(expense, amount: 340m, reason: "Corectat totalul citit greșit")).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        entry.Amount.ShouldBe(-340m);
        entry.DeductibleAmount.ShouldBe(160m);
        _db.PfaAccountingPeriods.Add(new PfaAccountingPeriod { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Period = "2026-08", Status = AccountingPeriodStatus.Closed });
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense, amount: 360m, reason: "Corecție")).IsFailure.ShouldBeTrue();
        entry.Amount.ShouldBe(-340m);
        expense.AmountRon.ShouldBe(340m);
    }

    [Fact]
    public async Task BuyerCuiMismatch_RemainsInReview_AndIsExcludedFromREF()
    {
        DeductibleExpense expense = UploadedExpense(buyer: OtherCui);
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        (await _db.LedgerEntries.SingleAsync()).ReconciliationStatus.ShouldBe(ReconciliationStatus.NeedsReview);
        (await RefExpenses()).ShouldBe(0m);

        // Motivul se vede: în tabul Cheltuieli, la „De rezolvat” și în tabul Documente.
        const string why = "Pe document e CUI-ul de client 42353105, al PFA-ului e 12345674.";
        LedgerEntryDto row = (await new ListLedgerQueryHandler(_db).Handle(new ListLedgerQuery(_pfa, null, null, null, null, null, View: LedgerView.Linked), CancellationToken.None)).Value.Items.Single();
        (row.Exception, row.RefDeductibleAmount, row.ReviewReason).ShouldBe((RegisterExceptionKind.DocumentToReview, 0m, why));
        RegisterExceptionGroupDto group = (await Exceptions(2026)).Groups.Single();
        group.Kind.ShouldBe(RegisterExceptionKind.DocumentToReview);
        (group.Items.Single().Reason, group.Items.Single().DocumentId).ShouldBe((why, expense.DocumentId));
        DocumentExpense linked = (await UserDocument(expense)).Expense.ShouldNotBeNull();
        (linked.LedgerEntryId, linked.Settled, linked.ReviewReason).ShouldBe((row.Id, false, why));
    }

    private const string OtherCui = "42353105";

    private async Task<decimal> RefExpenses() =>
        (await new GetRefQueryHandler(_db).Handle(new GetRefQuery(_pfa, 2026), CancellationToken.None)).Value.Rows[1].Value;

    private async Task<DocumentSummary> UserDocument(DeductibleExpense expense) =>
        (await new GetDocumentsByUserQueryHandler(_db).Handle(new GetDocumentsByUserQuery(_user), CancellationToken.None)).Value.Single(d => d.Id == expense.DocumentId);

    private Task<Result> SetStatus(DeductibleExpense expense, DocumentStatus status) =>
        new UpdateDocumentStatusCommandHandler(_db, null!, null!, null!, null!, null!)
            .Handle(new UpdateDocumentStatusCommand(expense.DocumentId, _accountant, status), CancellationToken.None);

    /// <summary>R33 „până la revizuire”: aprobarea din fișa cheltuielii, cu alt CUI pe bon, o aduce în REF.</summary>
    [Fact]
    public async Task BuyerCuiMismatch_ApprovedByAccountant_CountsInREF_AndStaysCountedAfterCorrections()
    {
        DeductibleExpense expense = UploadedExpense(buyer: OtherCui);
        (await ReviewExpense(expense, approve: true)).IsSuccess.ShouldBeTrue();
        (await RefExpenses()).ShouldBe(150m);
        (await ReviewExpense(expense, personal: 0m, reason: "Fără articole personale")).IsSuccess.ShouldBeTrue();
        (await RefExpenses()).ShouldBe(160m);
    }

    /// <summary>Aceeași aprobare din tabul Documente; respingerea scoate cheltuiala din calcul.</summary>
    [Fact]
    public async Task ApprovingFromDocuments_CountsTheExpense_RejectingHoldsIt()
    {
        DeductibleExpense expense = UploadedExpense(buyer: OtherCui);
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();

        (await SetStatus(expense, DocumentStatus.Verified)).IsSuccess.ShouldBeTrue();
        (await RefExpenses()).ShouldBe(150m);
        (await UserDocument(expense)).Expense!.Settled.ShouldBeTrue();

        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.ReconciliationStatus, entry.Status) = (ReconciliationStatus.NeedsReview, LedgerEntryStatus.NeedsReview);
        (await _db.Documents.SingleAsync(d => d.Id == expense.DocumentId)).Status = DocumentStatus.Rejected;
        await _db.SaveChangesAsync();
        (await RefExpenses()).ShouldBe(0m);
        (await UserDocument(expense)).Expense!.ReviewReason.ShouldBe("Document respins.");
    }

    /// <summary>CUI citit greșit, CUI-ul furnizorului luat drept client sau PFA fără CUI: nu sunt „alt cumpărător”.</summary>
    [Theory]
    [InlineData("42353106", "12345674")]
    [InlineData("42353105", null)]
    [InlineData("42353105", "")]
    public async Task UnprovenOtherBuyer_CountsNormally(string buyer, string? pfaCui)
    {
        DeductibleExpense expense = UploadedExpense(buyer: buyer);
        (await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa)).Cui = pfaCui;
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        (await RefExpenses()).ShouldBe(150m);
        // Neaprobat, dar asociat și luat în calcul: nu mai e de verificat.
        DocumentSummary document = await UserDocument(expense);
        (document.Status, document.Expense!.Settled, document.Expense.ReviewReason).ShouldBe(("Pending", true, (string?)null));
        (await DocumentReviews.SettledDocumentIds(_db).ToListAsync()).ShouldBe([expense.DocumentId]);
    }

    /// <summary>
    /// Plata A.R.R. cu document, trecută „cheltuială” din registru: rămâne justificată, cu categoria și 100% din
    /// regulile furnizorului. O a doua asociere spune ce document are deja.
    /// </summary>
    [Fact]
    public async Task ClassifyingADocumentedPayment_KeepsTheDocument_AndBringsTheCategory()
    {
        (LedgerEntry payment, DeductibleExpense receipt) = await ArrPayment();
        await new ClassifyBankEntryCommandHandler(_db, new FixedUser(_accountant))
            .Handle(new ClassifyBankEntryCommand(payment.Id, BankClassification.Expense, false), CancellationToken.None);

        (payment.ReconciliationStatus, payment.Category, payment.DeductiblePercent, payment.DeductibleAmount)
            .ShouldBe((ReconciliationStatus.Matched, "TAXES_FEES", 100m, 416m));
        (await Exceptions(2026)).Total.ShouldBe(0);

        DeductibleExpense copy = UploadedExpense(416m, number: "ALT");
        Error refused = (await ReviewExpense(copy, "Bank", payment.Id, amount: 416m, personal: 0m, approve: true)).Error;
        (refused.Code, refused.Description).ShouldBe(("Expense.PaymentTaken", "Plata are deja un document: bon-combustibil.pdf."));
        (await ReviewExpense(receipt, "Bank", payment.Id, amount: 416m, personal: 0m, approve: true)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Plățile rămase „fără document” deși îl au, fără categorie, se corectează la refacere.</summary>
    [Fact]
    public async Task Rebuild_FixesDocumentedPaymentsMarkedWithoutDocument()
    {
        (LedgerEntry payment, _) = await ArrPayment();
        await _db.SaveChangesAsync();
        await Rebuild();
        (payment.ReconciliationStatus, payment.Category, payment.DeductibleAmount).ShouldBe((ReconciliationStatus.Matched, "TAXES_FEES", 416m));
        (await RefExpenses()).ShouldBe(416m);
    }

    private const string ArrDetails = "Tranzactie efectuata prin George Banking -Platitor: ION POPESCU PFA; BCR BUCURESTI SECTOR 5" +
        "-Beneficiar: A.R.R.Agentia Teritoriala Bucuresti;-Detalii: Plata Ion Popescu Persoana Fizica Autorizata";

    private void DeliveredPatterns()
    {
        ExpenseCategoryRule service = _db.ExpenseCategoryRules.Local.SingleOrDefault(r => r.Category == "CAR_SERVICE") ?? _db.ExpenseCategoryRules.Single(r => r.Category == "CAR_SERVICE");
        service.CounterpartyPattern = Infrastructure.Migrations.WholeWordCategoryPatterns.Patterns.Single(p => p.Category == "CAR_SERVICE").After;
        _db.SaveChanges();
    }

    /// <summary>„Persoana Fizica Autorizata” din detaliile plății nu e „auto”: taxa A.R.R. nu e service.</summary>
    [Theory]
    [InlineData("A.R.R.Agentia Teritoriala Bucuresti", ArrDetails, "TAXES_FEES")]
    [InlineData(null, ArrDetails, "TAXES_FEES")]
    [InlineData("Registrul Auto Roman", "Agentia Teritoriala", "TAXES_FEES")]
    [InlineData("ALFA CONSULT SRL", "Plata Ion Popescu Persoana Fizica Autorizata", null)]
    [InlineData("AUTO SOFT", null, "CAR_SERVICE")]
    [InlineData("MEGA AUTOSERVICE SRL", null, "CAR_SERVICE")]
    [InlineData("OMV AUTO", null, "FUEL")]
    public async Task CategoryPatterns_MatchTheSupplier_NotPartsOfWords(string? supplier, string? details, string? expected)
    {
        _db.ExpenseCategoryRules.Add(Category("TAXES_FEES", vehicle: false, DeductibilityType.Percent100, "AGENTIA TERITORIALA"));
        DeliveredPatterns();
        DeductibilityService.Classify(await _db.ExpenseCategoryRules.ToListAsync(), ExpenseDay, supplier, details)?.Category.ShouldBe(expected);
        (DeductibilityService.Classify(await _db.ExpenseCategoryRules.ToListAsync(), ExpenseDay, supplier, details) is null).ShouldBe(expected is null);
    }

    /// <summary>Taxa A.R.R. aprobată ca „Service auto” (50%): refacerea o trece la taxe, 100%, cu fișa și regula învățată.</summary>
    [Fact]
    public async Task Rebuild_MovesPublicFeesOutOfCarService_EvenWhenApproved()
    {
        (LedgerEntry payment, DeductibleExpense receipt) = await ArrPayment();
        receipt.SupplierName = payment.Counterparty;
        (await ReviewExpense(receipt, "Bank", payment.Id, amount: 416m, personal: 0m, approve: true)).IsSuccess.ShouldBeTrue();
        payment.Category = receipt.CatalogCategory = "CAR_SERVICE";
        payment.Status = LedgerEntryStatus.Verified;
        payment.Counterparty = "A.R.R.Agentia Teritoriala Bucuresti";
        LedgerRules rules = await LedgerSupport.RulesAsync(_db, _pfa, CancellationToken.None);
        DeductibilityService.Resolve(payment, rules);
        payment.DeductibleAmount.ShouldBe(208m);
        await SupplierCategories.LearnAsync(_db, payment, rules, _accountant, CancellationToken.None);
        LedgerEntry service = LedgerSupport.New(_pfa, ExpenseDay, LedgerSource.Manual, "service", "Bon", "ALFA SERVICE SRL", "Revizie", LedgerTransactionType.Expense,
            PaymentMethod.Cash, -100m, "RON", LedgerEntryStatus.Verified, new HashSet<string>());
        service.Category = "CAR_SERVICE";
        _db.LedgerEntries.Add(service);
        await _db.SaveChangesAsync();

        await Rebuild();
        (payment.Category, payment.DeductiblePercent, payment.DeductibleAmount, payment.Status).ShouldBe(("TAXES_FEES", 100m, 416m, LedgerEntryStatus.Verified));
        (receipt.CatalogCategory, receipt.DeductibleLabel).ShouldBe(("TAXES_FEES", "100%"));
        (await _db.SupplierCategoryRules.SingleAsync()).Category.ShouldBe("TAXES_FEES");
        service.Category.ShouldBe("CAR_SERVICE");
    }

    /// <summary>Formularul propune „Taxe și tarife” la A.R.R., orice categorie ar fi citit AI-ul.</summary>
    [Fact]
    public async Task Suggestion_ForAPublicInstitution_IsTaxesAndFees()
    {
        _db.ExpenseCategoryRules.Add(Category("TAXES_FEES", vehicle: false, DeductibilityType.Percent100, "AGENTIA TERITORIALA"));
        DeductibleExpense receipt = UploadedExpense(416m);
        (receipt.SupplierName, receipt.CatalogCategory) = ("A.R.R. Agentia Teritoriala Bucuresti", "Nedefinit");
        await _db.SaveChangesAsync();
        (await new ExpenseAccountingService(_db, new FixedUser(_accountant)).SuggestAsync(receipt, CancellationToken.None)).Category.ShouldBe("TAXES_FEES");
    }

    /// <summary>Starea din producție: document atașat, „fără document” și fără categorie.</summary>
    private async Task<(LedgerEntry Payment, DeductibleExpense Receipt)> ArrPayment()
    {
        _db.ExpenseCategoryRules.Add(Category("TAXES_FEES", vehicle: false, DeductibilityType.Percent100, "AGENTIA TERITORIALA"));
        DeductibleExpense receipt = UploadedExpense(416m);
        Transaction(-416m, "A.R.R.Agentia Teritoriala Bucuresti", "Tranzactie efectuata prin George Banking", ExpenseDay);
        await Import();
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        payment.SourceDocumentId = receipt.DocumentId;
        payment.Category = null;
        payment.ReconciliationStatus = ReconciliationStatus.Unmatched;
        DeductibilityService.Resolve(payment, await LedgerSupport.RulesAsync(_db, _pfa, CancellationToken.None));
        await _db.SaveChangesAsync();
        return (payment, receipt);
    }

    /// <summary>Refuzul spune motivul; plata încă neclasificată devine cheltuială odată cu documentul.</summary>
    [Fact]
    public async Task LinkingABankPayment_ExplainsRefusals_AndAcceptsUnclassifiedPayments()
    {
        // Alt nume în extras decât pe bon: nu se leagă singur, alege omul.
        DeductibleExpense expense = UploadedExpense();
        Transaction(-320m, "STATIA 12 BUCURESTI", "Plată card", ExpenseDay);
        await Import();
        LedgerEntry bank = await _db.LedgerEntries.SingleAsync();
        (await ReviewExpense(expense, "Bank", bank.Id, amount: 300m)).Error.Description.ShouldBe("Totalul documentului (300,00 lei) nu e suma plății (320,00 lei).");

        BankClassifications.Propose(bank, BankClassification.TaxPayment);
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense, "Bank", bank.Id)).Error.Code.ShouldBe("Expense.NotExpense");
        (await ReviewExpense(expense, "Bank", bank.Id, approve: true)).IsSuccess.ShouldBeTrue();
        (bank.TransactionType, bank.ProposedClassification, bank.DeductibleAmount).ShouldBe((LedgerTransactionType.Expense, (BankClassification?)null, 150m));
    }

    [Fact]
    public void SupplierCuiReadAsBuyer_IsNotAnotherBuyer() =>
        ReceiptSplit.Confidence(OtherCui, "12345674", "FUEL", merchantCui: "RO42353105").ShouldBe(ReconciliationStatus.Matched);

    /// <summary>Cheltuielile rămase cu 0 de la versiunile vechi se corectează la refacere; alt CUI, dovedit, rămâne de verificat.</summary>
    [Theory]
    [InlineData("42353106", DocumentStatus.Pending, true)]
    [InlineData(OtherCui, DocumentStatus.Verified, true)]
    [InlineData(OtherCui, DocumentStatus.Pending, false)]
    [InlineData(null, DocumentStatus.Rejected, false)]
    public async Task Rebuild_ReleasesExpensesHeldWithoutReason(string? buyer, DocumentStatus status, bool counted)
    {
        DeductibleExpense expense = UploadedExpense(buyer: buyer);
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        LedgerEntry entry = await _db.LedgerEntries.SingleAsync();
        (entry.ReconciliationStatus, entry.Status) = (ReconciliationStatus.NeedsReview, LedgerEntryStatus.NeedsReview);
        (await _db.Documents.SingleAsync(d => d.Id == expense.DocumentId)).Status = status;
        await _db.SaveChangesAsync();
        await Rebuild();
        (await RefExpenses()).ShouldBe(counted ? 150m : 0m);
    }

    [Fact]
    public async Task UploadedInvoice_ThenAnafOriginal_AttachesToTheSameCashPayment()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense)).IsSuccess.ShouldBeTrue();
        var invoice = new EFacturaMessage { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, Kind = EFacturaMessageKind.Received,
            InvoiceNumber = "BF100", SupplierCif = "RO12345674", TotalAmount = 320m, IssueDate = ExpenseDay, Currency = "RON" };
        _db.EFacturaMessages.Add(invoice);
        await _db.SaveChangesAsync();
        await Import();
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBe(invoice.Id);
        invoice.PaidAmount.ShouldBe(320m);
        await Import();
        invoice.PaidAmount.ShouldBe(320m);
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ASecondUploadOfTheSameNumberSupplierDateAndTotal_CannotCreateAnotherPayment()
    {
        DeductibleExpense first = UploadedExpense();
        (await ReviewExpense(first)).IsSuccess.ShouldBeTrue();
        DeductibleExpense copy = UploadedExpense();
        (await ReviewExpense(copy)).Error.Code.ShouldBe("Expense.Duplicate");
        (await _db.LedgerEntries.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task PfaCannotApproveItsOwnDocument_AndAnotherAccountantCannotReviewIt()
    {
        DeductibleExpense expense = UploadedExpense();
        (await ReviewExpense(expense, approve: true, actor: _user)).Error.ShouldBe(ExpenseErrors.AccessDenied);
        (await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa)).AssignedContabilId = Guid.NewGuid();
        await _db.SaveChangesAsync();
        (await ReviewExpense(expense)).Error.ShouldBe(ExpenseErrors.AccessDenied);
    }

    [Theory]
    [InlineData("2026-09", "2026-10-01T00:00:00Z", true)]
    [InlineData("2026-10", "2026-10-05T12:00:00Z", false)]
    [InlineData("2026-11", "2026-10-05T12:00:00Z", false)]
    [InlineData("2026-09", "2026-09-30T21:00:00Z", true)]
    public void MonthlyDeclarations_AreAvailableOnlyForCompletedRomanianCalendarMonths(string period, string utc, bool allowed) =>
        MonthlyDeclarationPeriod.IsCompleted(period, DateTime.Parse(utc, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime()).ShouldBe(allowed);
}
