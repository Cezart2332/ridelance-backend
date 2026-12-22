using System.Globalization;
using System.Linq.Expressions;
using Application.Abstractions.Data;
using Application.Accounting.Contracts;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>Ce au în comun importatorii și comenzile ledger-ului.</summary>
internal static class LedgerSupport
{
    public const int DocumentLabelLength = 128;

    /// <summary>Comisionul reținut de platformă, cheltuială deductibilă (regula din migrația B7).</summary>
    public const string PlatformCommissionCategory = "PLATFORM_COMMISSION";
    public const int CounterpartyLength = 256;
    public const int DescriptionLength = 500;

    public static string PeriodOf(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public static async Task<LedgerRules> RulesAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken) => new(
        await db.ExpenseCategoryRules.AsNoTracking().ToListAsync(cancellationToken),
        await db.PfaAccountingSettings.AsNoTracking()
            .Where(s => s.PfaRegistrationId == pfaId && s.Key == PfaAccountingSettingKeys.VehicleDeductibility)
            .ToListAsync(cancellationToken),
        await db.FixedAssetRules.AsNoTracking().ToListAsync(cancellationToken),
        await db.PfaAccountingSettings.AsNoTracking()
            .Where(s => s.PfaRegistrationId == pfaId && s.Key.StartsWith(PfaAccountingSettingKeys.CategoryDeductibilityPrefix))
            .ToListAsync(cancellationToken));

    public static async Task<HashSet<string>> ClosedPeriodsAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken) =>
        [.. await db.PfaAccountingPeriods
            .Where(p => p.PfaRegistrationId == pfaId && p.Status == AccountingPeriodStatus.Closed)
            .Select(p => p.Period)
            .ToListAsync(cancellationToken)];

    /// <summary>
    /// O înregistrare nouă dintr-un import. Dacă luna e închisă, importul nu o modifică: intră la
    /// verificare, cu flag-ul „perioadă închisă” (B6), și nu contează în registre până la corecție.
    /// </summary>
    public static LedgerEntry New(
        Guid pfaId,
        DateOnly date,
        LedgerSource source,
        string? externalId,
        string documentLabel,
        string? counterparty,
        string description,
        LedgerTransactionType type,
        PaymentMethod method,
        decimal amount,
        string currency,
        LedgerEntryStatus status,
        IReadOnlySet<string> closedPeriods)
    {
        string period = PeriodOf(date);
        bool closed = closedPeriods.Contains(period);
        return new LedgerEntry
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfaId,
            Date = date,
            Source = source,
            ExternalId = externalId,
            DocumentLabel = Cut(documentLabel, DocumentLabelLength),
            Counterparty = string.IsNullOrWhiteSpace(counterparty) ? null : Cut(counterparty.Trim(), CounterpartyLength),
            Description = Cut(description, DescriptionLength),
            TransactionType = type,
            PaymentMethod = method,
            Amount = amount,
            Currency = string.IsNullOrWhiteSpace(currency) ? "RON" : currency.ToUpperInvariant(),
            Status = closed ? LedgerEntryStatus.NeedsReview : status,
            AccountingPeriod = period,
            ClosedPeriodFlag = closed,
            CreatedAtUtc = DateTime.UtcNow,
        };
    }

    /// <summary>
    /// Anularea unei înregistrări: rămâne ca urmă, cu suma 0, fără efect în registre, taxe sau controale.
    /// Nimic contabil nu se șterge fizic. Cheia de import se eliberează.
    /// </summary>
    public static void Void(LedgerEntry entry, string description)
    {
        entry.ExternalId = entry.ExternalId is null ? null : $"{entry.ExternalId}:void:{Guid.NewGuid():N}";
        entry.Amount = 0;
        entry.PersonalAmount = 0;
        entry.TransactionType = LedgerTransactionType.Other;
        entry.Category = null;
        entry.VehicleRelated = false;
        entry.DeductibilityType = null;
        entry.DeductiblePercent = null;
        entry.DeductibleAmount = null;
        entry.DeductibilitySettingId = null;
        entry.DeductibilityRuleId = null;
        entry.DeductibilityValidFrom = null;
        entry.ProposedClassification = null;
        entry.FixedAssetReview = FixedAssetReview.None;
        entry.Status = LedgerEntryStatus.Verified;
        entry.ReconciliationStatus = ReconciliationStatus.Matched;
        entry.Description = Cut($"Anulată: {description}", DescriptionLength);
    }

    public static string Cut(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>
    /// Invarianții ledger-ului (spec flux contabil §4) pe o înregistrare modificată, ca eroare de afișat.
    /// <c>SaveChanges</c> îi verifică oricum; aici se prind înainte, cu un mesaj pentru om.
    /// </summary>
    public static async Task<SharedKernel.Result> ValidateAsync(IApplicationDbContext db, LedgerEntry entry, CancellationToken cancellationToken)
    {
        List<string> violations = [.. LedgerInvariants.Check(entry)];
        if (PaymentChannels.Violation(entry) is { } channel)
        {
            violations.Add(channel);
        }

        if (entry.BankTransactionId is { } transactionId)
        {
            decimal? amount = await db.BankTransactions.AsNoTracking()
                .Where(t => t.Id == transactionId)
                .Select(t => (decimal?)t.Amount)
                .SingleOrDefaultAsync(cancellationToken);
            if (amount is { } total)
            {
                List<LedgerEntry> others = await db.LedgerEntries.AsNoTracking()
                    .Where(e => e.PfaRegistrationId == entry.PfaRegistrationId && e.BankTransactionId == transactionId && e.Id != entry.Id)
                    .ToListAsync(cancellationToken);
                violations.AddRange(LedgerInvariants.CheckBankLinks(total, [.. others, entry]));
            }
        }

        return violations.Count == 0 ? SharedKernel.Result.Success() : SharedKernel.Result.Failure(LedgerErrors.Invariant(violations));
    }

    /// <summary>Înregistrările, cu versiunea rândului (<c>xmin</c>), în forma din contract.</summary>
    /// <summary>
    /// Înregistrările, cu explicația, documentul și excepția din RJIP (QA 1, 21): ecranul Bancă arată
    /// aceeași clasificare ca registrul. Fără <paramref name="db"/> (apeluri interne), fără ele.
    /// </summary>
    public static async Task<List<LedgerEntryDto>> DtosAsync(
        IQueryable<LedgerEntry> entries,
        CancellationToken cancellationToken,
        IApplicationDbContext? db = null)
    {
        var rows = await entries
            .Select(e => new { Entry = e, RowVersion = EF.Property<uint>(e, "xmin") })
            .ToListAsync(cancellationToken);
        Registers.RjipSources? sources = db is null
            ? null
            : await Registers.RjipSources.LoadAsync(db, rows.Select(row => new Registers.RegisterEntry(row.Entry, row.Entry.Amount, row.Entry.DeductibleAmount, null)), cancellationToken);
        List<Guid> invoiceIds = [.. rows.Select(row => row.Entry.EFacturaMessageId).OfType<Guid>().Distinct()];
        if (db is null)
        {
            return [.. rows.Select(row => Dto(row.Entry, row.RowVersion, sources))];
        }

        IReadOnlyDictionary<Guid, string> reviews = await DocumentReviews.ReasonsAsync(db, [.. rows.Select(row => row.Entry)], cancellationToken);
        IReadOnlyDictionary<Guid, DuplicateOf> duplicates = await ExpenseDuplicates.OfEntriesAsync(
            db, rows.Select(row => row.Entry), new AccountingOptions().ExpenseMatchDays, cancellationToken);
        List<LedgerEntry> protocol = [.. rows.Select(row => row.Entry).Where(e => e.Category == DeductibilityService.ProtocolCategory)];
        IReadOnlyDictionary<Guid, Guid> noteOf = await ExpenseNotes.OfReceiptsAsync(db, protocol.Select(e => e.SourceDocumentId).OfType<Guid>(), cancellationToken);
        IReadOnlyDictionary<Guid, decimal> limited = await FiscalRegister.ProtocolLimit.InRefAsync(db, protocol, cancellationToken);
        List<LedgerEntryDto> items = [.. rows.Select(row => Dto(row.Entry, row.RowVersion, sources) with
        {
            RefDeductibleAmount = limited.TryGetValue(row.Entry.Id, out decimal inRef) ? inRef : RefDeductible(row.Entry),
            NoteDocumentId = row.Entry.SourceDocumentId is { } receipt && noteOf.TryGetValue(receipt, out Guid note) ? note : null,
            ReviewReason = reviews.GetValueOrDefault(row.Entry.Id),
            Duplicate = duplicates.GetValueOrDefault(row.Entry.Id),
        })];
        if (invoiceIds.Count == 0)
        {
            return items;
        }

        // Ce s-a cumpărat, de pe factura din SPV.
        var invoices = await db.EFacturaMessages.AsNoTracking()
            .Where(m => invoiceIds.Contains(m.Id))
            .Select(m => new { m.Id, Summary = m.ExpenseSummary ?? m.ItemsText, m.SupplierActivity })
            .ToDictionaryAsync(m => m.Id, cancellationToken);
        return [.. items.Select(item => item.EFacturaMessageId is { } id && invoices.TryGetValue(id, out var invoice)
            ? item with { InvoiceSummary = invoice.Summary, SupplierActivity = invoice.SupplierActivity }
            : item)];
    }

    public static async Task<LedgerEntryDto> DtoAsync(IApplicationDbContext db, Guid id, CancellationToken cancellationToken) =>
        (await DtosAsync(db.LedgerEntries.AsNoTracking().Where(e => e.Id == id), cancellationToken, db)).Single();

    public static LedgerEntryDto Dto(LedgerEntry e, uint rowVersion, Registers.RjipSources? sources = null) => new(
        e.Id,
        e.PfaRegistrationId,
        e.Date,
        e.DocumentLabel,
        e.SourceDocumentId,
        e.Source,
        e.ExternalId,
        e.Counterparty,
        e.Description,
        e.TransactionType,
        e.PaymentMethod,
        e.Amount,
        e.Currency,
        e.Category,
        e.VehicleRelated,
        e.DeductibilityType,
        e.DeductiblePercent,
        e.DeductibleAmount,
        RuleOf(e),
        e.Status,
        e.AccountingPeriod,
        e.ClosedPeriodFlag,
        rowVersion.ToString(CultureInfo.InvariantCulture),
        e.ReconciliationStatus,
        e.SettlementGroupId,
        e.EFacturaMessageId,
        e.DocumentDate,
        e.PersonalAmount,
        e.StornoOfEntryId,
        e.CorrectsEntryId,
        sources is null ? null : Registers.RjipExplanations.Explain(e, sources),
        sources is null ? null : Registers.RjipExplanations.Document(e, sources),
        Registers.RjipExplanations.ExceptionOf(e),
        e.ProposedClassification,
        RefDeductible(e));

    /// <summary>Cât din cheltuială intră în REF: doar justificată cu document (R01), aceeași regulă ca registrul.</summary>
    public static decimal? RefDeductible(LedgerEntry e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (e.TransactionType != LedgerTransactionType.Expense || !e.IsCashMovement)
        {
            return null;
        }

        return e.ReconciliationStatus is ReconciliationStatus.Matched or ReconciliationStatus.Partial ? e.DeductibleAmount ?? 0 : 0;
    }

    /// <summary>Regula sau setarea aplicată, pentru „sumă × % = deductibil”.</summary>
    private static DeductibilityRuleRef? RuleOf(LedgerEntry e)
    {
        if (e.DeductibilityValidFrom is not { } validFrom)
        {
            return null;
        }

        return new DeductibilityRuleRef(SettingKeyOf(e), e.DeductibilityRuleId, validFrom);
    }

    /// <summary>Categoriile auto au doar setarea auto; restul, doar setarea categoriei lor.</summary>
    private static string? SettingKeyOf(LedgerEntry e)
    {
        if (e.DeductibilitySettingId is null)
        {
            return null;
        }

        return e.VehicleRelated || e.Category is null
            ? PfaAccountingSettingKeys.VehicleDeductibility
            : PfaAccountingSettingKeys.CategoryDeductibility(e.Category);
    }

    /// <summary>Plățile din bancă fără document justificativ, pe care un document le-ar putea acoperi.</summary>
    public static Expression<Func<LedgerEntry, bool>> UndocumentedBankExpense(Guid pfaId) =>
        e => e.PfaRegistrationId == pfaId &&
             e.TransactionType == LedgerTransactionType.Expense &&
             e.PaymentMethod == PaymentMethod.Bank &&
             e.SourceDocumentId == null &&
             e.Status != LedgerEntryStatus.Locked &&
             !e.ClosedPeriodFlag;
}
