using System.Text.RegularExpressions;
using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Categoria cheltuielii, din ce scrie pe factura e-Factura („Prestări servicii închiriere auto fără șofer”
/// = chirie auto). Numele furnizorului nu spune mereu ce s-a cumpărat; articolele facturii da („ZEUS SERVICE”
/// vinde case de marcat, nu repară mașini). Întâi citirea AI (<see cref="InvoiceReader"/>), apoi cuvintele cheie.
/// </summary>
/// <remarks>
/// Se schimbă doar categoria lipsă sau ghicită după nume: alegerea omului și categoria învățată pe furnizor
/// au întâietate. Textul care duce la două categorii nu alege niciuna.
/// </remarks>
public static class InvoiceCategories
{
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>„Chirie” singură poate fi a unui spațiu; cere și un autovehicul în text.</summary>
    private static readonly Regex Rental = new(@"\b(INCHIRI\w*|CHIRIE|CHIRIA|RENT|RENTAL|RENT ?A ?CAR|LEASING OPERATIONAL)\b", Options, PatternTimeout);
    private static readonly Regex Vehicle = new(@"\b(AUTO|AUTOTURISM\w*|AUTOVEHICUL\w*|MASIN\w*|VEHICUL\w*|SOFER|CAR)\b", Options, PatternTimeout);

    private static readonly (string Category, Regex Pattern)[] Items =
    [
        ("CASH_REGISTER", new(@"\b(CAS[AE] DE MARCAT|ROLE? (TH|TERMIC\w*)|REGISTRU SPECIAL|CARTE DE INTERVENTI[EI]|TRANSMITERE DATE GPRS|FISCALIZARE)\b", Options, PatternTimeout)),
        ("FUEL", new(@"\b(MOTORINA|BENZINA|DIESEL|GPL|CARBURANT\w*|COMBUSTIBIL\w*)\b", Options, PatternTimeout)),
        ("EV_CHARGING", new(@"\b(INCARCARE ELECTRICA|INCARCARE (AUTO|VEHICUL\w*) ELECTRIC\w*)\b", Options, PatternTimeout)),
        ("CAR_WASH", new(@"\b(SPALAT AUTO|SPALARE AUTO|SPALATORIE\w*|SPALARE (EXTERIOR|INTERIOR)\w*)\b", Options, PatternTimeout)),
        ("CAR_INSURANCE", new(@"\b(RCA|CASCO)\b", Options, PatternTimeout)),
        ("CAR_SERVICE", new(@"\b(REVIZIE|REPARATI[EI]\w* AUTO|SCHIMB ULEI|PLACUTE FRANA|ANVELOP\w*|PIESE AUTO|GEOMETRIE ROTI|ANTIGEL|(INSTALATIE|SISTEM|LICHID) (DE )?RACIRE|FILTRU (ULEI|AER|POLEN|HABITACLU)|DISCURI FRANA|AMORTIZO\w*|VULCANIZARE)\b", Options, PatternTimeout)),
        ("ACCOUNTING", new(@"\b(SERVICII (DE )?CONTABIL\w*|CONTABILITATE)\b", Options, PatternTimeout)),
        ("PHONE", new(@"\b(TELEFONIE|ABONAMENT (MOBIL|TELEFON\w*))\b", Options, PatternTimeout)),
    ];

    /// <summary>Categoria după articole; <c>null</c> când textul nu e limpede.</summary>
    public static string? Of(string? itemsText)
    {
        string text = CounterpartyRules.Normalize(itemsText);
        if (text.Length == 0)
        {
            return null;
        }

        // Chiria întâi: contractul de închiriere poate pomeni și RCA, CASCO sau revizia.
        if (Rental.IsMatch(text) && Vehicle.IsMatch(text))
        {
            return "CAR_RENTAL";
        }

        List<string> found = [.. Items.Where(item => item.Pattern.IsMatch(text)).Select(item => item.Category)];
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>Sub această încredere, verdictul AI rămâne o informație, nu o categorie.</summary>
    public const double MinConfidence = 0.8;

    /// <summary>Categoria unei facturi: ce a citit AI-ul, dacă e sigur; altfel cuvintele cheie.</summary>
    public static string? For(EFacturaMessage invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return invoice.ExpenseCategory is { Length: > 0 } read && invoice.ExpenseConfidence >= MinConfidence ? read : Of(invoice.ItemsText);
    }

    /// <summary>Plățile legate de o factură, din lunile deschise, primesc categoria de pe ea.</summary>
    public static async Task<int> ApplyAsync(IApplicationDbContext db, Guid pfaId, LedgerRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        List<LedgerEntry> open = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfaId && e.TransactionType == LedgerTransactionType.Expense && e.EFacturaMessageId != null && e.SourceDocumentId == null &&
                        (e.Category == null || e.Status == LedgerEntryStatus.AutoImported || e.Status == LedgerEntryStatus.NeedsReview) &&
                        e.Status != LedgerEntryStatus.Locked && !e.ClosedPeriodFlag && e.StornoOfEntryId == null && !closed.Contains(e.AccountingPeriod))
            .ToListAsync(cancellationToken);
        return open.Count == 0 ? 0 : await ApplyToAsync(db, open, rules, cancellationToken);
    }

    /// <summary>Aplică pe plățile date; ce a ales un om (pe rând sau pe furnizor) nu se atinge.</summary>
    internal static async Task<int> ApplyToAsync(IApplicationDbContext db, IReadOnlyCollection<LedgerEntry> payments, LedgerRules rules, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. payments.Select(e => e.EFacturaMessageId).OfType<Guid>().Distinct()];
        Dictionary<Guid, EFacturaMessage> invoices = await db.EFacturaMessages.AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, cancellationToken);

        List<Guid> pfas = [.. payments.Select(e => e.PfaRegistrationId).Distinct()];
        HashSet<string> learned = [.. await db.SupplierCategoryRules.AsNoTracking()
            .Where(r => pfas.Contains(r.PfaRegistrationId)).Select(r => r.NameKey).ToListAsync(cancellationToken)];
        List<string> entryIds = [.. payments.Where(e => e.Category is not null).Select(e => e.Id.ToString())];
        HashSet<string> edited = [.. await db.AuditLogs.AsNoTracking()
            .Where(a => a.Entity == nameof(LedgerEntry) && a.Action == "UPDATE" && a.UserId != null && entryIds.Contains(a.EntityId))
            .Select(a => a.EntityId)
            .ToListAsync(cancellationToken)];

        int applied = 0;
        foreach (LedgerEntry payment in payments)
        {
            if (payment.EFacturaMessageId is not { } id || !invoices.TryGetValue(id, out EFacturaMessage? invoice) ||
                For(invoice) is not { } category || category == payment.Category || rules.Categories.All(c => c.Category != category) ||
                payment.Category is not null && (edited.Contains(payment.Id.ToString()) || SupplierCategories.KeyOf(payment.Counterparty) is { } key && learned.Contains(key)))
            {
                continue;
            }

            string? before = payment.Category;
            payment.Category = category;
            DeductibilityService.Resolve(payment, rules);
            BankClassifications.Sync(payment, rules);
            if (payment.Status == LedgerEntryStatus.NeedsReview && payment.ReconciliationStatus is ReconciliationStatus.Matched or ReconciliationStatus.Partial)
            {
                payment.Status = LedgerEntryStatus.AutoImported;
            }

            AccountingAudit.Record(db, payment.PfaRegistrationId, nameof(LedgerEntry), payment.Id, "INVOICE_CATEGORY", new { Category = before },
                new { payment.Category }, Reason(invoice), null);
            applied++;
        }

        return applied;
    }

    private static string Reason(EFacturaMessage invoice) =>
        LedgerSupport.Cut($"De pe factura {invoice.InvoiceNumber}: {invoice.ExpenseSummary ?? invoice.ItemsText}", 1000);
}
