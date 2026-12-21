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
/// Plata egală cu restul de plată se leagă de factura cea mai apropiată ca dată (chiria săptămânală are mereu
/// aceeași sumă), dacă e plătită în cel mult o săptămână și nici factura n-are o plată mai apropiată; numărul
/// facturii în detalii bate data. Altfel, cu mai multe facturi de aceeași sumă, rămâne întrebare. O plată mai mică e o tranșă: se leagă când factura e singura posibilă pentru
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

            foreach (LedgerEntry payment in open)
            {
                decimal paid = Math.Abs(payment.Amount);
                int days = payment.Date.DayNumber - invoice.IssueDate!.Value.DayNumber;
                // La plata cu cardul, factura poate veni după câteva zile; tranșa e mereu după factură.
                if (paid > due || days < (paid == due ? -EarlyDays : 0))
                {
                    continue;
                }

                string? iban = payment.BankTransactionId is { } id ? payeeIbans.GetValueOrDefault(id) : null;
                if (MentionsNumber(payment, invoice.InvoiceNumber) || SameSupplier(payment, iban, invoice) ||
                    paid == due && days <= SimilarNameDays && SimilarSupplier(payment, invoice))
                {
                    candidates.Add(new InvoiceCandidate(invoice, payment, paid < due));
                }
            }
        }

        candidates.AddRange(ByAmount(invoices, open, candidates));
        return candidates;
    }

    /// <summary>Cu câte zile înaintea facturii poate fi plata cu aceeași sumă.</summary>
    internal const int EarlyDays = 3;

    /// <summary>Cât de departe mai contează un nume doar asemănător, la aceeași sumă.</summary>
    private const int SimilarNameDays = 30;

    /// <summary>
    /// POS-ul poate avea alt nume decât firma de pe factură. O sumă cu bani (318,84), plătită în cel mult trei
    /// zile, cu o singură factură și o singură plată de atât, e aceeași: întâmplarea nu dă bani la bani. Un
    /// comerciant cunoscut (OMV, LIDL) nu se leagă de factura altcuiva.
    /// </summary>
    private static List<InvoiceCandidate> ByAmount(IEnumerable<EFacturaMessage> invoices, List<LedgerEntry> payments, List<InvoiceCandidate> named)
    {
        List<InvoiceCandidate> same = [.. invoices
            .Where(i => i.PaidAmount == 0 && named.TrueForAll(c => c.Invoice.Id != i.Id) && i.TotalAmount!.Value % 1 != 0)
            .SelectMany(i => payments
                .Where(p => Math.Abs(p.Amount) == i.TotalAmount!.Value &&
                            p.Date.DayNumber - i.IssueDate!.Value.DayNumber is >= 0 and <= 3 &&
                            named.TrueForAll(c => c.Payment.Id != p.Id) &&
                            (p.Counterparty is not { Length: >= 3 } merchant || CardMerchants.Resolve(merchant) is null))
                .Select(p => new InvoiceCandidate(i, p, false)))];
        return [.. same.Where(c => same.Count(o => o.Invoice.Id == c.Invoice.Id) == 1 && same.Count(o => o.Payment.Id == c.Payment.Id) == 1)];
    }

    /// <summary>Cuvintele care spun ce e firma, nu care e: singure nu fac doi comercianți să fie același.</summary>
    private static readonly HashSet<string> Generic = new(StringComparer.Ordinal)
    {
        "SC", "COM", "EXIM", "IMPEX", "IMPORT", "EXPORT", "GROUP", "GRUP", "ROMANIA", "RO", "AUTO", "SERVICE", "SERVICII", "SERVICES", "MAGAZIN",
        "SHOP", "MARKET", "FARMACIA", "RESTAURANT", "HOTEL", "STATIE", "STATIA", "BENZINARIA", "PARCARE", "INVEST", "TRADING", "DISTRIBUTIE", "TRANS",
    };

    private static List<string> OwnWords(string? name) =>
        [.. CounterpartyRules.NormalizeMerchant(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(word => word.Length >= 3 && !Generic.Contains(word))];

    /// <summary>
    /// Nume scurtat de POS: „MJD PRESTIGE T.MAG” și „M.J.D. PRESTIGE EXIM SRL” încep cu același cuvânt
    /// propriu. Se folosește doar la aceeași sumă.
    /// </summary>
    private static bool SimilarSupplier(LedgerEntry payment, EFacturaMessage invoice)
    {
        List<string> supplier = OwnWords(invoice.SupplierName);
        List<string> paid = OwnWords(PayeeOf(payment));
        return supplier.Count > 0 && paid.Count > 0 && supplier[0] == paid[0];
    }

    /// <summary>Beneficiarul plății; la card, comerciantul din detaliile băncii.</summary>
    private static string? PayeeOf(LedgerEntry payment) =>
        string.IsNullOrWhiteSpace(payment.Counterparty) ? CardMerchants.FromDetails(payment.Description) : payment.Counterparty;

    /// <summary>Numele fără forme juridice și fără „S.C.” din față.</summary>
    private static string SupplierName(string? name)
    {
        string normalized = CounterpartyRules.NormalizeMerchant(name);
        return normalized.StartsWith("SC ", StringComparison.Ordinal) ? normalized[3..] : normalized;
    }

    public static InvoiceMatches Resolve(IReadOnlyList<InvoiceCandidate> candidates)
    {
        var links = new List<InvoiceCandidate>();
        var linkedPayments = new HashSet<Guid>();
        var linkedInvoices = new HashSet<Guid>();

        // Plata exactă bate tranșa. Perechea se leagă când fiecare îi e celeilalte cea mai apropiată; ce rămâne
        // se compară din nou, fără facturile și plățile deja legate.
        List<InvoiceCandidate> exact = [.. candidates.Where(c => !c.Partial)];
        List<InvoiceCandidate> nearest;
        do
        {
            nearest = [.. exact.Where(c => IsNearest(c, exact.Where(other => other.Payment.Id == c.Payment.Id)) &&
                                           IsNearest(c, exact.Where(other => other.Invoice.Id == c.Invoice.Id)))];
            foreach (InvoiceCandidate candidate in nearest)
            {
                links.Add(candidate);
                linkedPayments.Add(candidate.Payment.Id);
                linkedInvoices.Add(candidate.Invoice.Id);
            }

            exact.RemoveAll(c => linkedPayments.Contains(c.Payment.Id) || linkedInvoices.Contains(c.Invoice.Id));
        }
        while (nearest.Count > 0);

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
            .Where(c => !linkedPayments.Contains(c.Payment.Id) && !linkedInvoices.Contains(c.Invoice.Id))
            .GroupBy(c => c.Payment.Id)
            .Where(g => candidates.Count(c => c.Payment.Id == g.Key) > 1 || exact.Count(c => c.Invoice.Id == g.First().Invoice.Id) > 1)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<EFacturaMessage>)[.. g.Select(c => c.Invoice).DistinctBy(i => i.Id).OrderBy(i => i.IssueDate).ThenBy(i => i.InvoiceNumber, StringComparer.Ordinal)]);
        return new InvoiceMatches(links, ambiguous);
    }

    /// <summary>Cât de târziu mai e limpede că plata e a ultimei facturi, când sunt mai multe de aceeași sumă.</summary>
    private const int ObviousDays = 7;

    /// <summary>Singura variantă sau, dintre mai multe, strict cea mai apropiată și plătită la timp.</summary>
    private static bool IsNearest(InvoiceCandidate candidate, IEnumerable<InvoiceCandidate> all)
    {
        List<InvoiceCandidate> others = [.. all.Where(other => other != candidate)];
        return others.Count == 0 || Distance(candidate) <= ObviousDays && others.All(other => Distance(candidate) < Distance(other));
    }

    /// <summary>Zilele dintre factură și plată; numărul facturii scris în plată e mai sigur decât orice dată.</summary>
    private static int Distance(InvoiceCandidate candidate) =>
        MentionsNumber(candidate.Payment, candidate.Invoice.InvoiceNumber)
            ? -1
            : Math.Abs(candidate.Payment.Date.DayNumber - candidate.Invoice.IssueDate!.Value.DayNumber);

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

        string supplier = SupplierName(invoice.SupplierName);
        string counterparty = SupplierName(PayeeOf(payment));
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
