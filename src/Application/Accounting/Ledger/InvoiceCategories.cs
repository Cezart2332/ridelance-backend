using System.Text.RegularExpressions;
using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Categoria cheltuielii, din ce scrie pe factura e-Factura („Prestări servicii închiriere auto fără șofer”
/// = chirie auto). Numele furnizorului nu spune mereu ce s-a cumpărat; articolele facturii da.
/// </summary>
/// <remarks>
/// Se completează doar o cheltuială fără categorie: alegerea omului și categoria învățată pe furnizor au
/// întâietate. Textul care duce la două categorii nu alege niciuna.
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
        ("FUEL", new(@"\b(MOTORINA|BENZINA|DIESEL|GPL|CARBURANT\w*|COMBUSTIBIL\w*)\b", Options, PatternTimeout)),
        ("EV_CHARGING", new(@"\b(INCARCARE ELECTRICA|INCARCARE (AUTO|VEHICUL\w*) ELECTRIC\w*)\b", Options, PatternTimeout)),
        ("CAR_WASH", new(@"\b(SPALAT AUTO|SPALARE AUTO|SPALATORIE\w*|SPALARE (EXTERIOR|INTERIOR)\w*)\b", Options, PatternTimeout)),
        ("CAR_INSURANCE", new(@"\b(RCA|CASCO)\b", Options, PatternTimeout)),
        ("CAR_SERVICE", new(@"\b(REVIZIE|REPARATI[EI]\w* AUTO|SCHIMB ULEI|PLACUTE FRANA|ANVELOP\w*|PIESE AUTO|GEOMETRIE ROTI)\b", Options, PatternTimeout)),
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

    /// <summary>Pune categoria de pe factură pe plata ei, dacă n-are una. Deductibilitatea o calculează apelantul.</summary>
    public static bool Fill(LedgerEntry payment, EFacturaMessage invoice, LedgerRules rules)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(rules);
        if (payment.Category is not null || payment.TransactionType != LedgerTransactionType.Expense ||
            Of(invoice.ItemsText) is not { } category || !rules.Categories.Any(c => c.Category == category))
        {
            return false;
        }

        payment.Category = category;
        return true;
    }

    /// <summary>Plățile legate deja de o factură, dar rămase fără categorie, din lunile deschise.</summary>
    public static async Task<int> ApplyAsync(IApplicationDbContext db, Guid pfaId, LedgerRules rules, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        List<LedgerEntry> open = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfaId && e.TransactionType == LedgerTransactionType.Expense && e.Category == null && e.EFacturaMessageId != null &&
                        e.Status != LedgerEntryStatus.Locked && !e.ClosedPeriodFlag && e.StornoOfEntryId == null && !closed.Contains(e.AccountingPeriod))
            .ToListAsync(cancellationToken);
        if (open.Count == 0)
        {
            return 0;
        }

        List<Guid> ids = [.. open.Select(e => e.EFacturaMessageId!.Value).Distinct()];
        Dictionary<Guid, EFacturaMessage> invoices = await db.EFacturaMessages.AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, cancellationToken);
        int filled = 0;
        foreach (LedgerEntry payment in open)
        {
            if (invoices.TryGetValue(payment.EFacturaMessageId!.Value, out EFacturaMessage? invoice) && Fill(payment, invoice, rules))
            {
                DeductibilityService.Resolve(payment, rules);
                BankClassifications.Sync(payment, rules);
                filled++;
            }
        }

        return filled;
    }
}
