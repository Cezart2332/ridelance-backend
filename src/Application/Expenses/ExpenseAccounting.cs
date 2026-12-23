using System.Globalization;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting;
using Application.Accounting.Documents;
using Application.Accounting.Ledger;
using Application.Expenses.Ocr;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Domain.PfaRegistrations;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Expenses;

public sealed record ExpenseCategoryChoice(string Category, string Label, decimal? Percent, bool AnnualLimit = false);
public sealed record ExpenseBankChoice(Guid Id, DateOnly Date, decimal Amount, string Description);
public sealed record ExpenseSuggestion(string? SupplierName, DateOnly? Date, decimal? Total, decimal? Vat,
    string? DocumentType, string? Category, string? Number, decimal PersonalAmount, string? Currency,
    bool Ready, IReadOnlyList<ExpenseCategoryChoice> Categories, IReadOnlyList<ExpenseBankChoice> Payments,
    Guid? LedgerEntryId, string? PaymentMethod, DateOnly? PaymentDate, DuplicateOf? Duplicate = null,
    bool IsNote = false, IReadOnlyList<NoteReceipt>? Receipts = null, Guid? AnnexOfDocumentId = null, Guid? NoteDocumentId = null, bool AutoLinked = false);
public sealed record GetExpenseSuggestionQuery(Guid PfaId, Guid ExpenseId, decimal? Total = null) : IQuery<ExpenseSuggestion>;

internal sealed class GetExpenseSuggestionQueryHandler(IApplicationDbContext db, IUserContext user,
    ExpenseAccountingService accounting) : IQueryHandler<GetExpenseSuggestionQuery, ExpenseSuggestion>
{
    public async Task<Result<ExpenseSuggestion>> Handle(GetExpenseSuggestionQuery query, CancellationToken cancellationToken)
    {
        PfaRegistration? pfa = await db.PfaRegistrations.AsNoTracking().SingleOrDefaultAsync(p => p.Id == query.PfaId, cancellationToken);
        User? caller = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == user.UserId, cancellationToken);
        if (pfa is null)
        {
            return Result.Failure<ExpenseSuggestion>(ExpenseErrors.PfaNotFound);
        }

        if (caller is null || caller.IsDeleted || !(caller.Role == UserRole.Admin ||
            caller.Role == UserRole.Contabil && pfa.AssignedContabilId == caller.Id ||
            caller.Role == UserRole.Client && pfa.UserId == caller.Id))
        {
            return Result.Failure<ExpenseSuggestion>(ExpenseErrors.AccessDenied);
        }

        DeductibleExpense? expense = await db.DeductibleExpenses.AsNoTracking().SingleOrDefaultAsync(e => e.Id == query.ExpenseId && e.PfaRegistrationId == query.PfaId, cancellationToken);
        if (expense is null)
        {
            return Result.Failure<ExpenseSuggestion>(Error.NotFound("Expense.NotFound", "Cheltuiala nu există."));
        }
        if (query.Total is > 0)
        {
            expense.AmountRon = query.Total;
        }
        return await accounting.SuggestAsync(expense, cancellationToken);
    }
}

/// <summary>Upload and accountant review share the same payment and tax rules as the registers.</summary>
internal sealed class ExpenseAccountingService(IApplicationDbContext db, IUserContext user)
{
    private static string Digits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());
    private async Task<Dictionary<string, string?>> FieldsAsync(Guid documentId, CancellationToken cancellationToken) =>
        (await db.ExtractedFields.AsNoTracking().Where(f => f.DocumentId == documentId).ToListAsync(cancellationToken))
        .ToDictionary(f => f.FieldKey, f => f.ConfirmedValue ?? f.AiNormalizedValue ?? f.AiValue, StringComparer.OrdinalIgnoreCase);

    public async Task<ExpenseSuggestion> SuggestAsync(DeductibleExpense expense, CancellationToken cancellationToken)
    {
        Dictionary<string, string?> fields = await FieldsAsync(expense.DocumentId, cancellationToken);
        string? Read(string key) => fields.GetValueOrDefault(key);
        DateOnly? date = expense.ExpenseDate ?? (DateOnly.TryParse(Read("document_date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly d) ? d : null);
        decimal? total = expense.AmountRon ?? MoneyParser.Parse(Read("total_amount"));
        string? supplier = expense.SupplierName ?? Read("supplier_name");
        LedgerRules rules = await LedgerSupport.RulesAsync(db, expense.PfaRegistrationId, cancellationToken);
        DateOnly at = date ?? new DateOnly(expense.Year, expense.Month, 1);
        var valid = rules.Categories.Where(r => r.ValidFrom <= at && (r.ValidTo == null || at <= r.ValidTo))
            .GroupBy(r => r.Category).Select(g => g.OrderByDescending(r => r.ValidFrom).First())
            .Where(r => r.Category != DeductibilityService.NonRecoverableVatCategory && r.Category != "DEPRECIATION").ToList();
        string? category = LegacyCategory(expense.ItemName) ?? DeductibilityService.Classify(valid, at, supplier, Read("items_description"))?.Category;
        if (valid.Any(r => r.Category == Read("expense_category")))
        {
            category = Read("expense_category");
        }

        // Taxa la A.R.R. sau la primărie nu e „service”, orice ar propune citirea după articole.
        if (CounterpartyRules.IsPublicFeeInstitution(supplier, null, new AccountingOptions()))
        {
            category = DeductibilityService.PublicFeeCategory;
        }
        if (valid.Any(r => r.Category == expense.CatalogCategory))
        {
            category = expense.CatalogCategory;
        }
        if (!valid.Any(r => r.Category == category))
        {
            category = null;
        }

        var choices = valid.OrderBy(r => r.Label).Select(r =>
        {
            var preview = new LedgerEntry { Date = at, TransactionType = LedgerTransactionType.Expense, Category = r.Category, Amount = -1 };
            DeductibilityService.Resolve(preview, rules);
            return new ExpenseCategoryChoice(r.Category, r.Label, preview.DeductiblePercent, preview.DeductibilityType == DeductibilityType.AnnualLimit);
        }).ToList();
        ExpenseDocument? document = await db.ExpenseDocuments.AsNoTracking().SingleOrDefaultAsync(e => e.DocumentId == expense.DocumentId && e.PfaRegistrationId == expense.PfaRegistrationId, cancellationToken);
        LedgerEntry? entry = document?.LedgerEntryId is {} id ? await db.LedgerEntries.AsNoTracking().SingleOrDefaultAsync(e => e.Id == id && e.PfaRegistrationId == expense.PfaRegistrationId, cancellationToken) : null;
        List<ExpenseBankChoice> payments = total is > 0 ? await db.LedgerEntries.AsNoTracking().Where(e => e.PfaRegistrationId == expense.PfaRegistrationId &&
            e.Source == LedgerSource.Bank && e.BankTransactionId != null && e.Amount == -total &&
            e.TransactionType == LedgerTransactionType.Expense && e.Status != LedgerEntryStatus.Locked && !e.ClosedPeriodFlag &&
            (e.SourceDocumentId == null && e.SettlementGroupId == null || e.Id == (entry == null ? Guid.Empty : entry.Id)))
            .OrderByDescending(e => e.Date).Select(e => new ExpenseBankChoice(e.Id, e.Date, -e.Amount, e.Description)).ToListAsync(cancellationToken) : [];
        HashSet<string> closed = await LedgerSupport.ClosedPeriodsAsync(db, expense.PfaRegistrationId, cancellationToken);
        payments = payments.Where(p => !closed.Contains(LedgerSupport.PeriodOf(p.Date))).ToList();
        (_, IReadOnlyDictionary<Guid, DuplicateOf> duplicates) = await ExpenseDuplicates.OfDocumentsAsync(
            db, expense.PfaRegistrationId, new AccountingOptions().ExpenseMatchDays, cancellationToken);
        List<ExpenseDuplicates.Facts> facts = await ExpenseDuplicates.FactsAsync(db, expense.PfaRegistrationId, cancellationToken);
        ExpenseDuplicates.Facts? own = facts.Find(f => f.DocumentId == expense.DocumentId);
        bool isNote = own?.IsNote ?? ExpenseNotes.IsNote(expense, Read(ExpenseNotes.TypeField));
        IReadOnlyList<NoteReceipt>? receipts = own is { IsNote: true, AnnexOf: null }
            ? ExpenseNotes.ReceiptsFor(own, facts, await ExpenseNotes.PaymentsAsync(db, expense.PfaRegistrationId, facts.Select(f => f.DocumentId), cancellationToken))
            : null;
        Guid? note = facts.Find(f => f.AnnexOf == expense.DocumentId)?.DocumentId;

        // Masa cu nota ei e pentru activitate: mâncarea de pe bon nu mai e „articol personal”.
        decimal personal = entry?.PersonalAmount ?? (note is null ? document?.PersonalAmount : null) ?? (note is null ? MoneyParser.Parse(Read("personal_amount")) ?? 0 : 0);
        // Bonul în așteptare rămâne „card”; la cel neconfirmat, propunerea e ce scrie pe el.
        string? payment = (document is null ? ExpenseUploads.PaymentOn(Read(ExpenseUploads.PaymentField)) : document.PaymentOnReceipt) switch
        {
            ExpenseUploads.Card => nameof(PaymentMethod.Bank),
            ExpenseUploads.Cash => nameof(PaymentMethod.Cash),
            _ => null,
        };
        return new(supplier, date, total, expense.VatAmount ?? MoneyParser.Parse(Read("vat_amount")), expense.DocumentTypeLabel ?? Read("document_type"),
            entry?.Category ?? category, document?.Number ?? Read("document_number"), personal,
            Read("currency") ?? expense.Currency, fields.Count > 0, choices, payments, entry?.Id, entry?.PaymentMethod.ToString() ?? payment, entry?.Date,
            duplicates.GetValueOrDefault(expense.DocumentId), isNote, receipts, expense.AnnexOfDocumentId, note,
            entry is not null && await ExpenseUploads.OnlyAutoLinkedAsync(db, entry, cancellationToken));
    }

    private static string? LegacyCategory(string text)
    {
        string value = text.ToUpperInvariant();
        if (value.Contains("COMBUSTIBIL") || value.Contains("MOTORIN") || value.Contains("BENZIN") || value.Contains("GPL"))
        {
            return "FUEL";
        }

        if (value.Contains("SPĂL") || value.Contains("SPAL"))
        {
            return "CAR_WASH";
        }

        if (value.Contains("SERVICE") || value.Contains("PIESE") || value.Contains("ANVELOPE"))
        {
            return "CAR_SERVICE";
        }

        if (value.Contains("RCA") || value.Contains("CASCO"))
        {
            return "CAR_INSURANCE";
        }

        if (value.Contains("TELEFON"))
        {
            return "PHONE";
        }
        if (value.Contains("CONTABIL"))
        {
            return "ACCOUNTING";
        }
        if (value.Contains("CHIRIE AUTO"))
        {
            return "CAR_RENTAL";
        }
        if (value.Contains("SOFTWARE"))
        {
            return "SOFTWARE";
        }
        if (value.Contains("ÎNCĂRCARE") || value.Contains("INCARCARE"))
        {
            return "EV_CHARGING";
        }

        return null;
    }

    /// <summary>Plata din bancă poate primi documentul; altfel, motivul exact, ca omul să știe ce are de făcut.</summary>
    private async Task<Result> BankPaymentFitsAsync(
        DeductibleExpense expense, LedgerEntry payment, DateOnly paidOn, EFacturaMessage? invoice, bool approve, CancellationToken cancellationToken)
    {
        if (payment.SourceDocumentId is { } attached && attached != expense.DocumentId)
        {
            string? file = await db.Documents.Where(d => d.Id == attached).Select(d => d.OriginalFileName).SingleOrDefaultAsync(cancellationToken);
            return Result.Failure(Error.Problem("Expense.PaymentTaken", $"Plata are deja un document: {file ?? payment.DocumentLabel}."));
        }

        if (payment.EFacturaMessageId is { } linked && linked != invoice?.Id)
        {
            string? number = await db.EFacturaMessages.Where(i => i.Id == linked).Select(i => i.InvoiceNumber).SingleOrDefaultAsync(cancellationToken);
            return Result.Failure(Error.Problem("Expense.PaymentTaken", $"Plata e deja justificată de factura din SPV {number}.".Replace(" .", ".", StringComparison.Ordinal)));
        }

        if (payment.Amount != -expense.AmountRon)
        {
            return Result.Failure(Error.Problem("Expense.BankAmount",
                $"Totalul documentului ({AccountingJson.Amount(expense.AmountRon!.Value)} lei) nu e suma plății ({AccountingJson.Amount(Math.Abs(payment.Amount))} lei)."));
        }

        if (payment.Date != paidOn)
        {
            return Result.Failure(Error.Problem("Expense.BankDate", $"Data plății din extras e {payment.Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}."));
        }

        // Plata încă neclasificată devine cheltuială când contabilul îi pune documentul.
        bool open = approve && payment.TransactionType is LedgerTransactionType.Tax or LedgerTransactionType.Other &&
                    payment.ReconciliationStatus is ReconciliationStatus.Unmatched or ReconciliationStatus.NeedsReview;
        return payment.TransactionType == LedgerTransactionType.Expense || open
            ? Result.Success()
            : Result.Failure(Error.Problem("Expense.NotExpense", "Plata e clasificată altfel decât cheltuială. Schimbă tipul ei din Modifică, apoi asociază documentul."));
    }

    public async Task<Result> SavePaymentAsync(DeductibleExpense expense, string? method, DateOnly? paidOn,
        Guid? bankId, string? category, decimal personal, string? number, string? reason, bool approve, CancellationToken cancellationToken)
    {
        Dictionary<string, string?> fields = await FieldsAsync(expense.DocumentId, cancellationToken);
        if (ExpenseNotes.IsNote(expense, fields.GetValueOrDefault(ExpenseNotes.TypeField)))
        {
            return Result.Failure(ExpenseNoteErrors.NotAPayment);
        }

        ExpenseDocument? existing = await db.ExpenseDocuments.SingleOrDefaultAsync(d => d.PfaRegistrationId == expense.PfaRegistrationId && d.DocumentId == expense.DocumentId, cancellationToken);
        LedgerEntry? entry = existing?.LedgerEntryId is {} entryId ? await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == entryId && e.PfaRegistrationId == expense.PfaRegistrationId, cancellationToken) : null;
        if (entry != null)
        {
            Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
            if (editable.IsFailure)
            {
                return editable;
            }

            // Plata s-a legat singură cât timp formularul era deschis: e aceeași plată.
            if (method == "Bank" && bankId is null && entry.BankTransactionId != null)
            {
                (bankId, paidOn) = (entry.Id, entry.Date);
            }

            if (string.IsNullOrWhiteSpace(reason) && !await ExpenseUploads.OnlyAutoLinkedAsync(db, entry, cancellationToken))
            {
                return Result.Failure(AccountingErrors.ReasonRequired);
            }
        }
        // Old callers can save a document without claiming a payment. Never invent a payment from an invoice.
        if (method is null)
        {
            return Result.Success();
        }

        if (method == "Unpaid")
        {
            if (entry != null)
            {
                return Result.Failure(Error.Problem("Expense.PaymentExists", "Există deja o plată. Corectează plata din Încasări și plăți, cu motiv."));
            }

            existing?.PaymentOnReceipt = null;

            return Result.Success();
        }

        // Plata cu cardul n-a apărut încă în extras: documentul o așteaptă, nu se inventează nimic în registru.
        bool waiting = method == "Bank" && bankId is null && entry is null;
        if (waiting)
        {
            if (await Payments.PlanAccess.ManagesOwnBooksAsync(db, expense.UserId, cancellationToken))
            {
                return Result.Failure(Error.Problem("Expense.OwnBooks", "Trece plata cu cardul din Registre: la PFAlone registrele se completează de titular."));
            }

            paidOn = expense.ExpenseDate;
        }

        if (method is not ("Cash" or "Bank") || paidOn == null || expense.ExpenseDate == null || expense.AmountRon is not > 0 ||
            personal < 0 || personal > expense.AmountRon || paidOn < expense.ExpenseDate)
        {
            return Result.Failure(Error.Problem("Expense.InvalidPayment", "Completează data documentului, suma și data/metoda plății. Plata nu poate preceda documentul."));
        }

        if (paidOn > DateOnly.FromDateTime(Application.FiscalProfiles.FiscalProfileService.ToRomania(DateTime.UtcNow)))
        {
            return Result.Failure(Error.Problem("Expense.FuturePayment", "O plată viitoare nu poate fi înregistrată ca efectuată."));
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, expense.PfaRegistrationId, LedgerSupport.PeriodOf(paidOn.Value), cancellationToken);
        if (writable.IsFailure)
        {
            return writable;
        }

        string? supplierCui = fields.GetValueOrDefault("supplier_cui");
        string? buyerCui = fields.GetValueOrDefault("beneficiary_cui");
        number ??= fields.GetValueOrDefault("document_number");
        LedgerRules rules = await LedgerSupport.RulesAsync(db, expense.PfaRegistrationId, cancellationToken);
        if (!rules.Categories.Any(r => r.Category == category && r.ValidFrom <= paidOn && (r.ValidTo == null || paidOn <= r.ValidTo)) ||
            category is "DEPRECIATION" or DeductibilityService.NonRecoverableVatCategory)
        {
            return Result.Failure(Error.Problem("Expense.CategoryRequired", "Alege o categorie contabilă valabilă; procentul se calculează din regulile PFA-ului."));
        }

        if (fields.GetValueOrDefault("currency") is {} currency && !string.Equals(currency, "RON", StringComparison.OrdinalIgnoreCase))
        {
            return Result.Failure(Error.Problem("Expense.Currency", "Documentul în valută necesită conversie și verificare contabilă înainte de înregistrarea plății în lei."));
        }

        // An uploaded invoice and the ANAF original can justify the same payment, never two payments.
        EFacturaMessage? invoice = null;
        if (!string.IsNullOrWhiteSpace(number) && Digits(supplierCui).Length > 0)
        {
            List<EFacturaMessage> candidates = await db.EFacturaMessages.Where(i => i.PfaRegistrationId == expense.PfaRegistrationId &&
                i.Kind == EFacturaMessageKind.Received && !i.IsCreditNote && i.InvoiceNumber == number &&
                i.IssueDate == expense.ExpenseDate && i.TotalAmount == expense.AmountRon && (i.Currency == null || i.Currency == "RON")).ToListAsync(cancellationToken);
            invoice = candidates.SingleOrDefault(i => Digits(i.SupplierCif) == Digits(supplierCui));
            if (invoice != null && entry == null)
            {
                List<LedgerEntry> paid = await db.LedgerEntries.Where(e => e.PfaRegistrationId == expense.PfaRegistrationId && e.EFacturaMessageId == invoice.Id && e.Amount == -expense.AmountRon).ToListAsync(cancellationToken);
                if (paid.Count == 1)
                {
                    entry = paid[0];
                    if (waiting)
                    {
                        (waiting, bankId, paidOn) = (false, entry.Id, entry.Date);
                    }
                }
                else if (paid.Count > 1 || invoice.PaidAmount > 0)
                {
                    return Result.Failure(Error.Problem("Expense.AlreadyPaid", "Factura are deja plăți înregistrate. Asociază documentul plăților existente din Încasări și plăți."));
                }
            }
        }
        if (existing == null && !string.IsNullOrWhiteSpace(number) && Digits(supplierCui).Length > 0)
        {
            List<ExpenseDocument> copies = await db.ExpenseDocuments.Where(d => d.PfaRegistrationId == expense.PfaRegistrationId && d.Number == number && d.Date == expense.ExpenseDate && d.Total == expense.AmountRon && d.LedgerEntryId != null).ToListAsync(cancellationToken);
            if (copies.Any(d => Digits(d.MerchantCui) == Digits(supplierCui)))
            {
                return Result.Failure(Error.Problem("Expense.Duplicate", "Acest document justifică deja o plată. Deschide înregistrarea existentă; nu îl înregistra din nou."));
            }
        }
        if (waiting)
        {
            existing = Kept(existing, expense, supplierCui, buyerCui, number);
            (existing.PaymentOnReceipt, existing.PersonalAmount) = (ExpenseUploads.Card, personal);
            expense.CatalogCategory = category!;
            var preview = new LedgerEntry { Date = paidOn.Value, TransactionType = LedgerTransactionType.Expense, Category = category, Amount = -1 };
            DeductibilityService.Resolve(preview, rules);
            expense.DeductibleLabel = ExpenseUploads.Deductible(preview);
            AccountingAudit.Record(db, expense.PfaRegistrationId, nameof(ExpenseDocument), existing.Id, "AWAIT_PAYMENT", null,
                new { existing.Date, existing.Total, category, personal }, "Plată cu cardul: documentul așteaptă tranzacția din bancă.", user.UserId);
            return Result.Success();
        }

        if (entry != null)
        {
            Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
            if (editable.IsFailure)
            {
                return editable;
            }

            if (entry.BankTransactionId != null && (method != "Bank" || entry.Id != bankId || entry.Amount != -expense.AmountRon || entry.Date != paidOn) ||
                entry.BankTransactionId == null && method != "Cash")
            {
                return Result.Failure(Error.Problem("Expense.PaymentImmutable", "Plata bancară trebuie să păstreze tranzacția, data și suma din extras. Schimbarea metodei se corectează în Încasări și plăți."));
            }
        }
        else if (method == "Bank")
        {
            entry = await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == bankId && e.PfaRegistrationId == expense.PfaRegistrationId, cancellationToken);
            if (entry == null || entry.Source != LedgerSource.Bank || entry.BankTransactionId == null || entry.SettlementGroupId != null)
            {
                return Result.Failure(Error.Problem("Expense.BankRequired", "Selectează plata exactă din OpenBanking. Sincronizează banca dacă plata lipsește."));
            }

            Result fits = await BankPaymentFitsAsync(expense, entry, paidOn.Value, invoice, approve, cancellationToken);
            if (fits.IsFailure)
            {
                return fits;
            }

            Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
            if (editable.IsFailure)
            {
                return editable;
            }

            entry.TransactionType = LedgerTransactionType.Expense;
            entry.ProposedClassification = null;
        }
        else if (bankId is { } cashId)
        {
            // Plata în numerar adăugată de mână, fără document: bonul îi devine justificativ, nu a doua plată.
            entry = await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == cashId && e.PfaRegistrationId == expense.PfaRegistrationId, cancellationToken);
            if (entry == null || entry.Source != LedgerSource.Manual || entry.BankTransactionId != null || entry.Amount != -expense.AmountRon ||
                entry.Date != paidOn || entry.TransactionType != LedgerTransactionType.Expense || entry.SourceDocumentId != null || entry.EFacturaMessageId != null)
            {
                return Result.Failure(Error.Problem("Expense.CashMismatch", "Plata aleasă nu are suma și data documentului sau are deja un justificativ."));
            }

            Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
            if (editable.IsFailure)
            {
                return editable;
            }
        }
        else
        {
            entry = LedgerSupport.New(expense.PfaRegistrationId, paidOn.Value, LedgerSource.Upload, $"expense:{expense.Id:N}",
                number ?? expense.ItemName, expense.SupplierName, expense.ItemName, LedgerTransactionType.Expense, PaymentMethod.Cash,
                -expense.AmountRon.Value, "RON", LedgerEntryStatus.AutoImported, new HashSet<string>());
            entry.CreatedByUserId = user.UserId;
            db.LedgerEntries.Add(entry);
        }
        var before = new { entry.Amount, entry.Date, entry.Category, entry.PersonalAmount, entry.SourceDocumentId };
        if (entry.SourceDocumentId != null && entry.SourceDocumentId != expense.DocumentId)
        {
            return Result.Failure(Error.Problem("Expense.PaymentTaken", "Plata are deja alt document justificativ."));
        }

        if (entry.BankTransactionId == null) { entry.Amount = -expense.AmountRon.Value; entry.Date = paidOn.Value; entry.AccountingPeriod = LedgerSupport.PeriodOf(paidOn.Value); }
        entry.DocumentDate = expense.ExpenseDate;
        entry.SourceDocumentId = expense.DocumentId;
        entry.Category = category;
        entry.PersonalAmount = personal;
        string? cui = await db.PfaRegistrations.Where(p => p.Id == expense.PfaRegistrationId).Select(p => p.Cui).SingleAsync(cancellationToken);
        bool approved = approve || await db.Documents.AnyAsync(d => d.Id == expense.DocumentId && d.Status == DocumentStatus.Verified, cancellationToken);
        entry.ReconciliationStatus = ReceiptSplit.Confidence(buyerCui, cui, category, supplierCui, approved);
        entry.Description = LedgerSupport.Cut(expense.ItemName, LedgerSupport.DescriptionLength);
        entry.Counterparty = expense.SupplierName is null ? null : LedgerSupport.Cut(expense.SupplierName, LedgerSupport.CounterpartyLength);
        entry.DocumentLabel = LedgerSupport.Cut(number ?? expense.ItemName, LedgerSupport.DocumentLabelLength);
        if (invoice != null && entry.EFacturaMessageId == null)
        {
            entry.EFacturaMessageId = invoice.Id;
            invoice.PaidAmount += expense.AmountRon.Value;
            invoice.PaymentStatus = invoice.PaidAmount >= invoice.TotalAmount ? InvoicePaymentStatus.Paid : InvoicePaymentStatus.PartiallyPaid;
        }
        DeductibilityService.Resolve(entry, rules);
        Result validEntry = await LedgerSupport.ValidateAsync(db, entry, cancellationToken);
        if (validEntry.IsFailure)
        {
            return validEntry;
        }

        existing = Kept(existing, expense, supplierCui, buyerCui, number);
        existing.LedgerEntryId = entry.Id;
        if (method == "Cash" && existing.PaymentOnReceipt == ExpenseUploads.Card)
        {
            existing.PaymentOnReceipt = null;
        }

        expense.CatalogCategory = category!;
        expense.DeductibleLabel = ExpenseUploads.Deductible(entry);
        AccountingAudit.Record(db, expense.PfaRegistrationId, nameof(LedgerEntry), entry.Id, "UPDATE", before,
            new { entry.Amount, entry.Date, entry.Category, entry.PersonalAmount, entry.SourceDocumentId }, reason ?? "Cheltuială și plată confirmate", user.UserId);
        return Result.Success();
    }

    /// <summary>Documentul cheltuielii, cu datele confirmate de om.</summary>
    private ExpenseDocument Kept(ExpenseDocument? existing, DeductibleExpense expense, string? supplierCui, string? buyerCui, string? number)
    {
        if (existing == null)
        {
            existing = new ExpenseDocument { Id = Guid.NewGuid(), PfaRegistrationId = expense.PfaRegistrationId, DocumentId = expense.DocumentId, UploadedByUserId = user.UserId };
            db.ExpenseDocuments.Add(existing);
        }

        existing.Date = expense.ExpenseDate;
        existing.Total = expense.AmountRon;
        existing.Merchant = expense.SupplierName;
        existing.MerchantCui = supplierCui;
        existing.BeneficiaryCui = buyerCui;
        existing.Number = number;
        return existing;
    }

    /// <summary>Documentul abia salvat își caută plata în extrasul deja importat. True = are plată.</summary>
    public async Task<bool> MatchAsync(DeductibleExpense expense, CancellationToken cancellationToken)
    {
        LedgerRules rules = await LedgerSupport.RulesAsync(db, expense.PfaRegistrationId, cancellationToken);
        await DocumentPayments.LinkAsync(db, expense.PfaRegistrationId, await LedgerSupport.ClosedPeriodsAsync(db, expense.PfaRegistrationId, cancellationToken),
            rules, new AccountingOptions().ExpenseMatchDays, user.UserId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return await db.LedgerEntries.AnyAsync(e => e.PfaRegistrationId == expense.PfaRegistrationId && e.SourceDocumentId == expense.DocumentId, cancellationToken);
    }
}
