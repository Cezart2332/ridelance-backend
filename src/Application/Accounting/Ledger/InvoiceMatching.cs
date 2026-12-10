using System.Globalization;
using System.Linq.Expressions;
using System.Text.RegularExpressions;
using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>O plată din bancă și o factură primită care i se potrivește.</summary>
/// <param name="Partial">Plata acoperă doar o parte din restul de plată (o tranșă).</param>
internal sealed record InvoiceCandidate(EFacturaMessage Invoice, LedgerEntry Payment, bool Partial);

/// <summary>Ce se poate lega sigur și ce rămâne de ales de admin.</summary>
/// <param name="Links">Legăturile sigure, în ordinea aplicării (tranșele cronologic).</param>
/// <param name="Ambiguous">Plățile cu mai multe facturi posibile: nu se ghicește, adminul alege.</param>
internal sealed record InvoiceMatches(IReadOnlyList<InvoiceCandidate> Links, IReadOnlyDictionary<Guid, IReadOnlyList<EFacturaMessage>> Ambiguous);

/// <summary>
/// Plățile din bancă ↔ facturile primite în e-Factura (spec flux contabil R04, R04b; plan registre faza 2).
/// </summary>
/// <remarks>
/// <para>
/// Întâi furnizorul, apoi suma. Furnizorul e același când IBAN-ul beneficiarului din plată e un cont din
/// factură, când CUI-ul furnizorului apare în detaliile plății sau când numele normalizate se cuprind.
/// Numărul facturii în detalii ține loc de furnizor.
/// </para>
/// <para>
/// Plata egală cu restul de plată se leagă când e singura factură posibilă pentru plată și singura plată
/// posibilă pentru factură. O plată mai mică e o tranșă: se leagă când factura e singura posibilă pentru
/// ea; tranșele aceleiași facturi se aplică cronologic, cât încap în rest. Orice altceva rămâne ambiguu.
/// </para>
/// </remarks>
internal static class InvoiceMatching
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Facturile primite care mai au ceva de plată, în lei. Facturile curselor (emise de Fonoa/Oblio pentru
    /// pasageri) nu intră niciodată în registre: venitul din curse e doar suma intrată în bancă.
    /// </summary>
    public static Task<List<EFacturaMessage>> OpenInvoicesAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken, bool tracking = true)
    {
        IQueryable<EFacturaMessage> invoices = tracking ? db.EFacturaMessages : db.EFacturaMessages.AsNoTracking();
        return invoices
            .Where(m => m.PfaRegistrationId == pfaId &&
                        m.Kind == EFacturaMessageKind.Received &&
                        !m.IsCreditNote &&
                        !m.IsRideInvoice &&
                        m.TotalAmount > 0 &&
                        m.IssueDate != null &&
                        (m.Currency == null || m.Currency == "RON") &&
                        m.PaymentStatus != InvoicePaymentStatus.Paid)
            .ToListAsync(cancellationToken);
    }

    /// <summary>Plata bancară încă fără document, dintr-o lună deschisă.</summary>
    private static readonly Expression<Func<LedgerEntry, bool>> OpenPayment = e =>
        e.Source == LedgerSource.Bank &&
        e.TransactionType == LedgerTransactionType.Expense &&
        e.BankTransactionId != null &&
        e.EFacturaMessageId == null &&
        e.SourceDocumentId == null &&
        e.StornoOfEntryId == null &&
        e.ReconciliationStatus == ReconciliationStatus.Unmatched &&
        e.Status != LedgerEntryStatus.Locked &&
        !e.ClosedPeriodFlag;

    private static readonly Func<LedgerEntry, bool> IsOpen = OpenPayment.Compile();

    /// <summary>Plățile bancare încă fără document, din lunile deschise.</summary>
    public static IQueryable<LedgerEntry> OpenPayments(IQueryable<LedgerEntry> entries, Guid pfaId) =>
        entries.Where(e => e.PfaRegistrationId == pfaId).Where(OpenPayment);

    public static bool IsOpenPayment(LedgerEntry entry) => IsOpen(entry);

    /// <summary>IBAN-ul beneficiarului fiecărei plăți, din tranzacția bancară.</summary>
    public static async Task<Dictionary<Guid, string>> PayeeIbansAsync(IApplicationDbContext db, IEnumerable<LedgerEntry> payments, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. payments.Select(p => p.BankTransactionId).OfType<Guid>().Distinct()];
        if (ids.Count == 0)
        {
            return [];
        }

        var rows = await db.BankTransactions.AsNoTracking()
            .Where(t => ids.Contains(t.Id) && t.CounterpartyIban != null)
            .Select(t => new { t.Id, t.CounterpartyIban })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id, r => Iban(r.CounterpartyIban!));
    }

    public static List<InvoiceCandidate> Candidates(IEnumerable<EFacturaMessage> invoices, IEnumerable<LedgerEntry> payments, IReadOnlyDictionary<Guid, string> payeeIbans)
    {
        List<LedgerEntry> open = [.. payments];
        var candidates = new List<InvoiceCandidate>();
        foreach (EFacturaMessage invoice in invoices)
        {
            decimal due = invoice.TotalAmount!.Value - invoice.PaidAmount;
            if (due <= 0)
            {
                continue;
            }

            foreach (LedgerEntry payment in open.Where(p => p.Date >= invoice.IssueDate!.Value))
            {
                decimal paid = Math.Abs(payment.Amount);
                if (paid > due)
                {
                    continue;
                }

                string? iban = payment.BankTransactionId is { } id ? payeeIbans.GetValueOrDefault(id) : null;
                if (MentionsNumber(payment, invoice.InvoiceNumber) || SameSupplier(payment, iban, invoice))
                {
                    candidates.Add(new InvoiceCandidate(invoice, payment, paid < due));
                }
            }
        }

        return candidates;
    }

    public static InvoiceMatches Resolve(IReadOnlyList<InvoiceCandidate> candidates)
    {
        var links = new List<InvoiceCandidate>();
        var linkedPayments = new HashSet<Guid>();
        var linkedInvoices = new HashSet<Guid>();

        // Plata exactă: singura factură posibilă cu acest rest, iar factura n-are altă plată exactă.
        List<InvoiceCandidate> exact = [.. candidates.Where(c => !c.Partial)];
        foreach (InvoiceCandidate candidate in exact)
        {
            if (exact.Count(c => c.Payment.Id == candidate.Payment.Id) == 1 &&
                exact.Count(c => c.Invoice.Id == candidate.Invoice.Id) == 1 &&
                candidates.Count(c => c.Payment.Id == candidate.Payment.Id) == 1)
            {
                links.Add(candidate);
                linkedPayments.Add(candidate.Payment.Id);
                linkedInvoices.Add(candidate.Invoice.Id);
            }
        }

        // Tranșele: plăți pentru care factura e singura posibilă, cronologic, cât încap în rest.
        IEnumerable<IGrouping<Guid, InvoiceCandidate>> tranches = candidates
            .Where(c => c.Partial && !linkedPayments.Contains(c.Payment.Id) && !linkedInvoices.Contains(c.Invoice.Id) &&
                        candidates.Count(other => other.Payment.Id == c.Payment.Id) == 1)
            .GroupBy(c => c.Invoice.Id);
        foreach (IGrouping<Guid, InvoiceCandidate> group in tranches)
        {
            EFacturaMessage invoice = group.First().Invoice;
            decimal left = invoice.TotalAmount!.Value - invoice.PaidAmount;
            foreach (InvoiceCandidate tranche in group.OrderBy(c => c.Payment.Date).ThenBy(c => c.Payment.CreatedAtUtc))
            {
                decimal paid = Math.Abs(tranche.Payment.Amount);
                if (paid > left)
                {
                    break;
                }

                left -= paid;
                links.Add(tranche with { Partial = left > 0 });
                linkedPayments.Add(tranche.Payment.Id);
            }
        }

        var ambiguous = candidates
            .Where(c => !linkedPayments.Contains(c.Payment.Id))
            .GroupBy(c => c.Payment.Id)
            .Where(g => g.Select(c => c.Invoice.Id).Distinct().Count() > 1 || exact.Count(c => c.Invoice.Id == g.First().Invoice.Id) > 1)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<EFacturaMessage>)[.. g.Select(c => c.Invoice).DistinctBy(i => i.Id).OrderBy(i => i.IssueDate)]);
        return new InvoiceMatches(links, ambiguous);
    }

    /// <summary>R04 / R04b: plata devine „plata facturii”, factura își actualizează suma plătită.</summary>
    public static void Link(EFacturaMessage invoice, LedgerEntry payment, bool partial)
    {
        string supplier = invoice.SupplierName ?? "furnizor";
        payment.EFacturaMessageId = invoice.Id;
        payment.DocumentDate = invoice.IssueDate;
        payment.Counterparty ??= LedgerSupport.Cut(supplier, LedgerSupport.CounterpartyLength);
        payment.Description = LedgerSupport.Cut(
            $"{(partial ? "Plata parțială a facturii" : "Plata facturii")} {invoice.InvoiceNumber} {supplier}".Trim(),
            LedgerSupport.DescriptionLength);
        payment.ReconciliationStatus = partial ? ReconciliationStatus.Partial : ReconciliationStatus.Matched;

        invoice.PaidAmount = LedgerInvariants.Round(invoice.PaidAmount + Math.Abs(payment.Amount));
        invoice.PaymentStatus = invoice.PaidAmount >= invoice.TotalAmount ? InvoicePaymentStatus.Paid : InvoicePaymentStatus.PartiallyPaid;
    }

    /// <summary>
    /// Furnizorul facturii e beneficiarul plății: IBAN-ul din plată e un cont din factură, CUI-ul apare în
    /// detalii sau numele normalizate se cuprind.
    /// </summary>
    public static bool SameSupplier(LedgerEntry payment, string? payeeIban, EFacturaMessage invoice)
    {
        if (payeeIban is { Length: >= 15 } && invoice.PayeeIbans is { Length: > 0 } ibans &&
            ibans.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(iban => Iban(iban) == payeeIban))
        {
            return true;
        }

        string cui = new([.. (invoice.SupplierCif ?? string.Empty).Where(char.IsDigit)]);
        if (cui.Length >= 2 && (payment.Description + " " + payment.Counterparty).Contains(cui, StringComparison.Ordinal))
        {
            return true;
        }

        string supplier = CounterpartyRules.NormalizeMerchant(invoice.SupplierName);
        string counterparty = CounterpartyRules.NormalizeMerchant(payment.Counterparty);
        return supplier.Length >= 3 && counterparty.Length >= 3 &&
               (supplier.Contains(counterparty, StringComparison.Ordinal) || counterparty.Contains(supplier, StringComparison.Ordinal));
    }

    /// <summary>
    /// Numărul facturii apare în detaliile plății („OP fact.1234”) ca număr întreg: „123” nu se
    /// găsește în „4123”. Un număr cu serie și spațiu („ABC 1234”) se caută și ca atare.
    /// </summary>
    public static bool MentionsNumber(LedgerEntry payment, string? number)
    {
        string needle = number?.Trim() ?? string.Empty;
        string compact = Regex.Replace(needle.ToUpperInvariant(), "[^A-Z0-9]", string.Empty, RegexOptions.None, PatternTimeout);
        if (compact.Length < 3)
        {
            return false;
        }

        string details = payment.Description.ToUpperInvariant();
        string[] words = Regex.Split(details, "[^A-Z0-9]+", RegexOptions.None, PatternTimeout);
        return words.Contains(compact, StringComparer.Ordinal) ||
               needle.Any(ch => !char.IsLetterOrDigit(ch)) && details.Contains(needle.ToUpperInvariant(), StringComparison.Ordinal);
    }

    /// <summary>Întrebarea pentru admin, cu furnizorul și suma plății.</summary>
    public static string Question(LedgerEntry payment, IReadOnlyList<EFacturaMessage> invoices)
    {
        string supplier = invoices.Select(i => i.SupplierName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? payment.Counterparty ?? "furnizor";
        return $"Plata de {AccountingJson.Amount(Math.Abs(payment.Amount))} lei din {payment.Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)} către {supplier}: " +
               $"{invoices.Count} facturi posibile. Care factură a fost plătită?";
    }

    private static string Iban(string value) => new([.. value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);
}
