using Application.Abstractions.Data;
using Application.Expenses;
using Application.Expenses.Ocr;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Bonurile din tabul Cheltuieli care își așteaptă plata din bancă. Reconcilierea le ia pe toate cele citite,
/// și pe cele neconfirmate încă: plata cu cardul apare în extras și la câteva zile după bon.
/// </summary>
internal static class ExpenseUploads
{
    public const string Card = "CARD";
    public const string Cash = "NUMERAR";

    /// <summary>Câmpul citit de pe document: ce scrie pe el despre plată.</summary>
    public const string PaymentField = "payment_on_receipt";

    private static readonly string[] Keys = ["expense_category", "personal_amount", "beneficiary_cui", "currency", PaymentField];

    /// <summary>Fișele cheltuielilor, documentele fără rând propriu încă și ce se știe despre ele.</summary>
    /// <param name="Sheets">Fișa fiecărui document, după document.</param>
    /// <param name="New">Documentele citite care n-au încă rând în <c>expense_documents</c>; îl primesc când se leagă.</param>
    /// <param name="Approved">Documentele aprobate de contabil.</param>
    /// <param name="Explained">Bonurile care au notă justificativă.</param>
    /// <param name="Duplicates">Posibilele duplicate: hotărăște omul, nu reconcilierea.</param>
    public sealed record Uploads(
        IReadOnlyDictionary<Guid, DeductibleExpense> Sheets, IReadOnlyList<ExpenseDocument> New,
        IReadOnlySet<Guid> Approved, IReadOnlySet<Guid> Explained, IReadOnlySet<Guid> Duplicates)
    {
        public static readonly Uploads None = new(
            new Dictionary<Guid, DeductibleExpense>(), [], new HashSet<Guid>(), new HashSet<Guid>(), new HashSet<Guid>());
    }

    /// <summary>
    /// Plata s-a legat singură de document și de atunci n-a mai atins-o nimeni: prima confirmare a omului nu e o
    /// corecție, deci nu cere motiv.
    /// </summary>
    public static async Task<bool> OnlyAutoLinkedAsync(IApplicationDbContext db, LedgerEntry payment, CancellationToken cancellationToken)
    {
        string id = payment.Id.ToString();
        return await db.AuditLogs.AsNoTracking()
            .Where(a => a.PfaRegistrationId == payment.PfaRegistrationId && a.Entity == nameof(LedgerEntry) && a.EntityId == id)
            .OrderByDescending(a => a.AtUtc)
            .Select(a => a.Action)
            .FirstOrDefaultAsync(cancellationToken) == "LINK_DOCUMENT_PAYMENT";
    }

    /// <summary>„Card”, „numerar” sau nimic, oricum ar fi scris pe bon.</summary>
    public static string? PaymentOn(string? value)
    {
        string text = CounterpartyRules.Normalize(value ?? string.Empty);
        bool card = text.Contains(Card, StringComparison.Ordinal);
        bool cash = text.Contains(Cash, StringComparison.Ordinal) || text.Contains("CASH", StringComparison.Ordinal);
        return (card, cash) switch
        {
            (true, false) => Card,
            (false, true) => Cash,
            _ => null,
        };
    }

    public static async Task<Uploads> LoadAsync(IApplicationDbContext db, Guid pfaId, int matchDays, bool tracking, CancellationToken cancellationToken)
    {
        List<DeductibleExpense> sheets = await (tracking ? db.DeductibleExpenses : db.DeductibleExpenses.AsNoTracking())
            .Where(e => e.PfaRegistrationId == pfaId)
            .ToListAsync(cancellationToken);
        if (sheets.Count == 0)
        {
            return Uploads.None;
        }

        List<Guid> ids = [.. sheets.Select(e => e.DocumentId)];
        HashSet<Guid> known = [.. await db.ExpenseDocuments.Where(d => d.PfaRegistrationId == pfaId && ids.Contains(d.DocumentId)).Select(d => d.DocumentId).ToListAsync(cancellationToken)];
        known.UnionWith(await db.LedgerEntries.Where(e => e.PfaRegistrationId == pfaId && e.SourceDocumentId != null && ids.Contains(e.SourceDocumentId.Value)).Select(e => e.SourceDocumentId!.Value).ToListAsync(cancellationToken));
        HashSet<Guid> approved = [.. await db.Documents
            .Where(d => ids.Contains(d.Id) && d.Status == DocumentStatus.Verified && d.Category == DocumentCategory.Cheltuiala)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken)];

        // Fără documentele respinse sau înlocuite.
        List<ExpenseDuplicates.Facts> facts = await ExpenseDuplicates.FactsAsync(db, pfaId, cancellationToken);
        (_, IReadOnlyDictionary<Guid, DuplicateOf> duplicates) = await ExpenseDuplicates.OfDocumentsAsync(db, pfaId, matchDays, cancellationToken);
        HashSet<Guid> explained = [.. facts.Select(f => f.AnnexOf).OfType<Guid>()];
        ILookup<Guid, ExtractedField> fields = (await db.ExtractedFields.AsNoTracking()
            .Where(f => ids.Contains(f.DocumentId) && Keys.Contains(f.FieldKey))
            .ToListAsync(cancellationToken)).ToLookup(f => f.DocumentId);
        var byDocument = sheets.GroupBy(e => e.DocumentId).ToDictionary(g => g.Key, g => g.First());

        var added = new List<ExpenseDocument>();
        foreach (ExpenseDuplicates.Facts fact in facts.Where(f => !f.IsNote && !known.Contains(f.DocumentId) && f is { Date: not null, Total: > 0 }))
        {
            string? Read(string key) => fields[fact.DocumentId].FirstOrDefault(f => f.FieldKey == key) is { } field
                ? field.ConfirmedValue ?? field.AiNormalizedValue ?? field.AiValue
                : null;
            if (!byDocument.TryGetValue(fact.DocumentId, out DeductibleExpense? sheet) ||
                Read("currency") is { Length: > 0 } currency && !string.Equals(currency, "RON", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string buyer = ReceiptSplit.Digits(Read("beneficiary_cui"));
            added.Add(new ExpenseDocument
            {
                Id = sheet.Id,
                PfaRegistrationId = pfaId,
                DocumentId = fact.DocumentId,
                Merchant = fact.Supplier is null ? null : LedgerSupport.Cut(fact.Supplier, 256),
                MerchantCui = string.IsNullOrEmpty(fact.Cui) ? null : LedgerSupport.Cut(fact.Cui, 16),
                BeneficiaryCui = buyer.Length == 0 ? null : LedgerSupport.Cut(buyer, 16),
                Date = fact.Date,
                Total = fact.Total,
                Number = fact.Number is null ? null : LedgerSupport.Cut(fact.Number, 64),
                PersonalAmount = MoneyParser.Parse(Read("personal_amount")) ?? 0,
                PaymentOnReceipt = PaymentOn(Read(PaymentField)),
                UploadedByUserId = sheet.CreatedByUserId,
                UploadedAtUtc = fact.UploadedAt,
            });
        }

        return new Uploads(byDocument, added, approved, explained, duplicates.Keys.ToHashSet());
    }

    /// <summary>
    /// Categoria de pe fișă: cea aleasă de om (sau „Protocol”, de la nota justificativă), apoi taxa la instituții,
    /// apoi cea citită. Null = hotărăște plata sau comerciantul.
    /// </summary>
    public static async Task<string?> CategoryAsync(IApplicationDbContext db, DeductibleExpense sheet, string? merchant, LedgerRules rules, CancellationToken cancellationToken)
    {
        bool Valid(string? category) => category is not null and not "DEPRECIATION" and not DeductibilityService.NonRecoverableVatCategory &&
                                        rules.Categories.Any(r => r.Category == category);
        if (Valid(sheet.CatalogCategory))
        {
            return sheet.CatalogCategory;
        }

        if (CounterpartyRules.IsPublicFeeInstitution(merchant, null, new AccountingOptions()) && Valid(DeductibilityService.PublicFeeCategory))
        {
            return DeductibilityService.PublicFeeCategory;
        }

        ExtractedField? read = await db.ExtractedFields.AsNoTracking()
            .FirstOrDefaultAsync(f => f.DocumentId == sheet.DocumentId && f.FieldKey == "expense_category", cancellationToken);
        string? category = read?.ConfirmedValue ?? read?.AiNormalizedValue ?? read?.AiValue;
        return Valid(category) ? category : null;
    }

    /// <summary>Fișa neconfirmată ia datele citite și categoria plății; rămâne ciornă până o confirmă cineva.</summary>
    public static void Complete(DeductibleExpense sheet, ExpenseDocument document, LedgerEntry payment, LedgerRules rules)
    {
        if (sheet.Status == ExpenseStatus.Draft)
        {
            sheet.AmountRon ??= document.Total;
            sheet.SupplierName ??= document.Merchant;
            if (sheet.ExpenseDate is null && document.Date is { } date)
            {
                (sheet.ExpenseDate, sheet.Year, sheet.Month) = (date, date.Year, date.Month);
            }
        }

        if (payment.Category is { } category)
        {
            sheet.CatalogCategory = category;
            sheet.ItemName = rules.Categories.Where(r => r.Category == category).OrderByDescending(r => r.ValidFrom).FirstOrDefault()?.Label ?? sheet.ItemName;
        }

        sheet.DeductibleLabel = Deductible(payment);
        sheet.UpdatedAtUtc = DateTime.UtcNow;
    }

    public static string Deductible(LedgerEntry payment)
    {
        if (payment.DeductibilityType == DeductibilityType.AnnualLimit)
        {
            return "Max. 2% pe an";
        }

        return payment.DeductiblePercent is { } percent ? $"{percent:0.##}%" : "Verificare / amortizare";
    }
}
