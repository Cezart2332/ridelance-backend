using System.Globalization;
using Application.Abstractions.Data;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Leagă documentele de cheltuieli (bonuri, chitanțe, facturi încărcate) de plățile din bancă, în
/// ambele ordini: bonul înaintea plății sau plata înaintea bonului dau aceeași legătură.
/// Rulează după celelalte surse, la fiecare import.
/// </summary>
internal sealed class DocumentPaymentSource(IApplicationDbContext db) : ILedgerSource
{
    /// <summary>După bancă, platforme, Oblio și e-Factura: factura din SPV are întâietate la plată.</summary>
    public int Order => 4;

    public async Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        DocumentPaymentResult result = await DocumentPayments.LinkAsync(db, context.PfaId, context.ClosedPeriods, context.Rules, context.Options.ExpenseMatchDays, null, cancellationToken);
        List<string> notes = [];
        if (result.Linked > 0)
        {
            notes.Add($"{result.Linked} documente legate de plata lor din bancă.");
        }

        if (result.Duplicates > 0)
        {
            notes.Add($"{result.Duplicates} documente încărcate de două ori; a rămas o singură plată.");
        }

        return new LedgerImportResult(LedgerSource.Upload, 0, result.Linked + result.Duplicates, notes);
    }
}

/// <summary>Câte documente s-au legat de plata din bancă și câte erau dubluri.</summary>
public sealed record DocumentPaymentResult(int Linked, int Duplicates);

/// <summary>O plată din bancă pe care documentul o poate justifica, cu scorul (mai mic = mai sigur) și explicația.</summary>
internal sealed record DocumentPaymentCandidate(LedgerEntry Document, LedgerEntry Payment, int Score, string Why);

/// <summary>
/// Regulile legăturii document ↔ plată (plan registre ca la carte, §3.2 și §3.4):
/// <list type="number">
/// <item>Același document încărcat de două ori (aceeași sumă, aceeași dată, același comerciant, același
/// număr când există) justifică o singură plată: dublura se anulează, nu rămâne o a doua ieșire de bani.</item>
/// <item>Un document trecut „numerar” sau „card / cont neconectat” se leagă de plata din bancă cu exact
/// aceeași sumă, în ± N zile, la același comerciant (sau, fără nume în extras, în aceeași zi ori a doua zi).
/// Ca la tieout: fiecare pereche are un scor (zilele dintre bon și plată, cât de sigur e comerciantul, ce
/// scrie pe bon), iar perechea se leagă doar când e cea mai bună pentru ambele părți. La egalitate nu se
/// ghicește: plata ajunge în „De rezolvat”, cu bonurile dintre care se alege. Pe un bon pe care scrie
/// NUMERAR nu se leagă nicio plată din bancă. Plata din bancă rămâne înregistrarea, documentul devine
/// justificativul ei, iar plata „numerar” inventată se anulează.</item>
/// </list>
/// Lunile închise și înregistrările blocate nu se ating. Nimic nu se șterge: anulările rămân ca urmă, cu
/// suma 0, iar jurnalul de audit păstrează valorile de dinainte.
/// </summary>
public static class DocumentPayments
{
    private static readonly CultureInfo Ro = CultureInfo.GetCultureInfo("ro-RO");

    public static async Task<DocumentPaymentResult> LinkAsync(
        IApplicationDbContext db,
        Guid pfaId,
        IReadOnlySet<string> closedPeriods,
        LedgerRules rules,
        int matchDays,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(closedPeriods);
        ArgumentNullException.ThrowIfNull(rules);

        List<string> closed = [.. closedPeriods];
        List<LedgerEntry> documented = await DocumentedAsync(db, pfaId, closed, tracking: true, cancellationToken);
        if (documented.Count == 0)
        {
            return new DocumentPaymentResult(0, 0);
        }

        List<ExpenseDocument> documents = await db.ExpenseDocuments
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId != null)
            .ToListAsync(cancellationToken);

        // Plățile care au deja un document: o a doua încărcare a aceluiași bon e dublura lor.
        List<Guid> documentedIds = [.. documented.Select(e => e.Id)];
        List<decimal> amounts = [.. documented.Select(e => e.Amount).Distinct()];
        List<LedgerEntry> justified = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfaId && e.SourceDocumentId != null && e.StornoOfEntryId == null &&
                        amounts.Contains(e.Amount) && !documentedIds.Contains(e.Id))
            .ToListAsync(cancellationToken);

        int duplicates = VoidDuplicates(db, pfaId, documented, justified, documents, userId);
        if (documented.Count == 0)
        {
            return new DocumentPaymentResult(0, duplicates);
        }

        List<LedgerEntry> payments = await PaymentsAsync(db, pfaId, closed, documented, matchDays, tracking: true, cancellationToken);
        (List<DocumentPaymentCandidate> links, _) = Resolve(Candidates(documented, payments, documents, matchDays));
        foreach (DocumentPaymentCandidate link in links)
        {
            Merge(db, pfaId, rules, link, documents, null, userId);
        }

        return new DocumentPaymentResult(links.Count, duplicates);
    }

    /// <summary>Plățile din bancă cu mai multe bonuri la fel de potrivite: adminul alege (excepția „Bon de ales”).</summary>
    internal static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>>> ChoicesAsync(
        IApplicationDbContext db, Guid pfaId, int matchDays, CancellationToken cancellationToken)
    {
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        List<LedgerEntry> documented = await DocumentedAsync(db, pfaId, closed, tracking: false, cancellationToken);
        if (documented.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>>();
        }

        List<ExpenseDocument> documents = await db.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId != null)
            .ToListAsync(cancellationToken);
        List<LedgerEntry> payments = await PaymentsAsync(db, pfaId, closed, documented, matchDays, tracking: false, cancellationToken);
        return Resolve(Candidates(documented, payments, documents, matchDays)).Ties;
    }

    /// <summary>
    /// Răspunsul la „Bon de ales”: documentul ales devine justificativul plății. Doar o pereche care trece
    /// aceleași reguli ca potrivirea automată.
    /// </summary>
    internal static async Task<bool> LinkChosenAsync(
        IApplicationDbContext db, Guid pfaId, Guid paymentId, Guid documentEntryId, LedgerRules rules, int matchDays, Guid? userId, CancellationToken cancellationToken)
    {
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        List<LedgerEntry> documented = [.. (await DocumentedAsync(db, pfaId, closed, tracking: true, cancellationToken)).Where(e => e.Id == documentEntryId)];
        if (documented.Count == 0)
        {
            return false;
        }

        List<ExpenseDocument> documents = await db.ExpenseDocuments
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId == documentEntryId)
            .ToListAsync(cancellationToken);
        List<LedgerEntry> payments = [.. (await PaymentsAsync(db, pfaId, closed, documented, matchDays, tracking: true, cancellationToken)).Where(e => e.Id == paymentId)];
        DocumentPaymentCandidate? chosen = Candidates(documented, payments, documents, matchDays).SingleOrDefault();
        if (chosen is null)
        {
            return false;
        }

        Merge(db, pfaId, rules, chosen, documents, "Bonul ales de admin.", userId);
        return true;
    }

    /// <summary>Plățile „numerar” sau „card neconectat” cu document, din lunile deschise, de care nu depinde altceva.</summary>
    private static async Task<List<LedgerEntry>> DocumentedAsync(
        IApplicationDbContext db, Guid pfaId, List<string> closed, bool tracking, CancellationToken cancellationToken)
    {
        IQueryable<LedgerEntry> entries = tracking ? db.LedgerEntries : db.LedgerEntries.AsNoTracking();
        List<LedgerEntry> documented = await entries
            .Where(e => e.PfaRegistrationId == pfaId &&
                        e.Source == LedgerSource.Upload &&
                        e.BankTransactionId == null &&
                        (e.PaymentMethod == PaymentMethod.Manual || e.PaymentMethod == PaymentMethod.Cash) &&
                        e.Amount < 0 &&
                        e.SourceDocumentId != null &&
                        e.Status != LedgerEntryStatus.Locked &&
                        !e.ClosedPeriodFlag &&
                        e.StornoOfEntryId == null &&
                        e.CorrectsEntryId == null &&
                        !closed.Contains(e.AccountingPeriod))
            .ToListAsync(cancellationToken);
        if (documented.Count > 0)
        {
            HashSet<Guid> referenced = await ReferencedAsync(db, [.. documented.Select(e => e.Id)], cancellationToken);
            documented.RemoveAll(e => referenced.Contains(e.Id));
        }

        return documented;
    }

    /// <summary>Plățile din bancă încă fără document, cu sumele documentelor, în jurul datelor lor.</summary>
    private static Task<List<LedgerEntry>> PaymentsAsync(
        IApplicationDbContext db, Guid pfaId, List<string> closed, List<LedgerEntry> documented, int matchDays, bool tracking, CancellationToken cancellationToken)
    {
        DateOnly from = documented.Min(DocumentDateOf).AddDays(-1);
        DateOnly to = documented.Max(DocumentDateOf).AddDays(matchDays);
        List<decimal> amounts = [.. documented.Select(e => e.Amount).Distinct()];
        IQueryable<LedgerEntry> entries = tracking ? db.LedgerEntries : db.LedgerEntries.AsNoTracking();
        return entries
            .Where(e => e.PfaRegistrationId == pfaId &&
                        e.Source == LedgerSource.Bank &&
                        e.BankTransactionId != null &&
                        e.TransactionType == LedgerTransactionType.Expense &&
                        e.SourceDocumentId == null &&
                        e.EFacturaMessageId == null &&
                        e.SettlementGroupId == null &&
                        e.Status != LedgerEntryStatus.Locked &&
                        !e.ClosedPeriodFlag &&
                        e.StornoOfEntryId == null &&
                        !closed.Contains(e.AccountingPeriod) &&
                        e.Date >= from && e.Date <= to &&
                        amounts.Contains(e.Amount))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Documentele aceluiași bon: rămâne primul, ceilalți îl indică pe el.</summary>
    private static int VoidDuplicates(
        IApplicationDbContext db, Guid pfaId, List<LedgerEntry> documented, List<LedgerEntry> justified, List<ExpenseDocument> documents, Guid? userId)
    {
        int voided = 0;
        foreach (IGrouping<(decimal Amount, DateOnly Date), LedgerEntry> group in documented
                     .GroupBy(e => (e.Amount, DocumentDateOf(e)))
                     .ToList())
        {
            List<LedgerEntry> kept = [.. justified.Where(e => e.Amount == group.Key.Amount && DocumentDateOf(e) == group.Key.Date)];
            foreach (LedgerEntry entry in group.OrderBy(e => e.CreatedAtUtc).ThenBy(e => e.Id))
            {
                LedgerEntry? original = kept.FirstOrDefault(k => SameDocument(k, entry, documents));
                if (original is null)
                {
                    kept.Add(entry);
                    continue;
                }

                object before = Snapshot(entry);
                foreach (ExpenseDocument document in documents.Where(d => d.LedgerEntryId == entry.Id))
                {
                    document.LedgerEntryId = original.Id;
                }

                LedgerSupport.Void(entry, $"dublura documentului {original.DocumentLabel}; plata e o singură dată în registru.");
                entry.SourceDocumentId = null;
                AccountingAudit.Record(db, pfaId, nameof(LedgerEntry), entry.Id, "DUPLICATE_DOCUMENT", before,
                    new { duplicateOf = original.Id },
                    $"Același document ({original.DocumentLabel}, {Lei(entry.Amount)}, {DocumentDateOf(entry).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}) încărcat de două ori.",
                    userId);
                documented.Remove(entry);
                voided++;
            }
        }

        return voided;
    }

    /// <summary>Același document: același furnizor (CUI, altfel numele) și, când ambele au număr, același număr.</summary>
    private static bool SameDocument(LedgerEntry first, LedgerEntry second, List<ExpenseDocument> documents)
    {
        ExpenseDocument? a = documents.FirstOrDefault(d => d.LedgerEntryId == first.Id);
        ExpenseDocument? b = documents.FirstOrDefault(d => d.LedgerEntryId == second.Id);
        bool sameSupplier = a?.MerchantCui is { Length: > 0 } cuiA && b?.MerchantCui is { Length: > 0 } cuiB
            ? cuiA == cuiB
            : CounterpartyRules.SimilarMerchant(first.Counterparty, second.Counterparty);
        if (!sameSupplier)
        {
            return false;
        }

        string? numberA = a?.Number?.Trim();
        string? numberB = b?.Number?.Trim();
        return string.IsNullOrEmpty(numberA) || string.IsNullOrEmpty(numberB) || string.Equals(numberA, numberB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Toate perechile posibile document ↔ plată, cu scor și explicație.</summary>
    internal static List<DocumentPaymentCandidate> Candidates(
        IEnumerable<LedgerEntry> documented, IEnumerable<LedgerEntry> payments, IReadOnlyCollection<ExpenseDocument> documents, int matchDays)
    {
        List<LedgerEntry> open = [.. payments];
        var candidates = new List<DocumentPaymentCandidate>();
        foreach (LedgerEntry document in documented)
        {
            string? onReceipt = documents.FirstOrDefault(d => d.LedgerEntryId == document.Id)?.PaymentOnReceipt;
            foreach (LedgerEntry payment in open)
            {
                if (Score(document, payment, onReceipt, matchDays) is { } scored)
                {
                    candidates.Add(new DocumentPaymentCandidate(document, payment, scored.Score, scored.Why));
                }
            }
        }

        return candidates;
    }

    /// <summary>
    /// Scorul unei perechi (mai mic = mai sigur): 10 pe zi între bon și plată; comerciantul din detalii
    /// adaugă 5, extrasul fără nume 20; „CARD” pe bon scade 3. Pe bonul cu „NUMERAR” nu se leagă nimic.
    /// </summary>
    private static (int Score, string Why)? Score(LedgerEntry document, LedgerEntry payment, string? onReceipt, int matchDays)
    {
        if (payment.Amount != document.Amount || onReceipt == "NUMERAR")
        {
            return null;
        }

        int days = payment.Date.DayNumber - DocumentDateOf(document).DayNumber;
        if (days < -1 || days > matchDays)
        {
            return null;
        }

        int merchantScore;
        string merchant;
        if (CounterpartyRules.SimilarMerchant(document.Counterparty, payment.Counterparty))
        {
            (merchantScore, merchant) = (0, $"{payment.Counterparty!.Trim()} în extras");
        }
        else if (CounterpartyRules.SimilarMerchant(document.Counterparty, payment.Description))
        {
            (merchantScore, merchant) = (5, $"{document.Counterparty!.Trim()} în detaliile plății");
        }
        else if (string.IsNullOrWhiteSpace(payment.Counterparty) && days is >= 0 and <= 1)
        {
            (merchantScore, merchant) = (20, "extrasul n-are numele comerciantului");
        }
        else
        {
            return null;
        }

        string when = days switch
        {
            0 => "aceeași zi",
            1 => "plata a doua zi după bon",
            -1 => "plata cu o zi înaintea bonului",
            _ => $"plata la {days} zile după bon",
        };
        bool card = onReceipt == "CARD";
        string why = $"Aceeași sumă ({Lei(payment.Amount)}), {when}, {merchant}{(card ? ", pe bon scrie CARD" : string.Empty)}.";
        return (Math.Abs(days) * 10 + merchantScore - (card ? 3 : 0), why);
    }

    /// <summary>
    /// Potrivirea „cea mai bună pentru ambele” (tieout): perechea se leagă când are, singură, cel mai mic scor
    /// și pentru document, și pentru plată. Ce rămâne sunt egalități: întrebări, pe plată.
    /// </summary>
    internal static (List<DocumentPaymentCandidate> Links, IReadOnlyDictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>> Ties) Resolve(
        IReadOnlyList<DocumentPaymentCandidate> candidates)
    {
        var links = new List<DocumentPaymentCandidate>();
        List<DocumentPaymentCandidate> open = [.. candidates];
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach (DocumentPaymentCandidate candidate in open.OrderBy(c => c.Score).ToList())
            {
                if (!open.Contains(candidate) ||
                    !UniqueBest(open.Where(c => c.Document == candidate.Document), candidate) ||
                    !UniqueBest(open.Where(c => c.Payment == candidate.Payment), candidate))
                {
                    continue;
                }

                links.Add(candidate);
                open.RemoveAll(c => c.Document == candidate.Document || c.Payment == candidate.Payment);
                progress = true;
            }
        }

        var ties = open
            .GroupBy(c => c.Payment.Id)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DocumentPaymentCandidate>)[.. g.OrderBy(c => c.Score).ThenBy(c => DocumentDateOf(c.Document))]);
        return (links, ties);
    }

    private static bool UniqueBest(IEnumerable<DocumentPaymentCandidate> rivals, DocumentPaymentCandidate candidate)
    {
        List<DocumentPaymentCandidate> all = [.. rivals];
        int best = all.Min(c => c.Score);
        return candidate.Score == best && all.Count(c => c.Score == best) == 1;
    }

    /// <summary>Plata din bancă primește documentul; plata „numerar / card neconectat” se anulează.</summary>
    private static void Merge(
        IApplicationDbContext db, Guid pfaId, LedgerRules rules, DocumentPaymentCandidate link, List<ExpenseDocument> documents, string? chosenBy, Guid? userId)
    {
        LedgerEntry document = link.Document;
        LedgerEntry payment = link.Payment;
        var before = new { document = Snapshot(document), payment = Snapshot(payment) };
        DateOnly documentDate = DocumentDateOf(document);
        payment.SourceDocumentId = document.SourceDocumentId;
        payment.PersonalAmount = document.PersonalAmount;
        payment.Category = document.Category ?? payment.Category;
        payment.DocumentDate = documentDate == payment.Date ? null : documentDate;
        payment.ProposedClassification = null;
        payment.ReconciliationStatus = document.ReconciliationStatus;
        if (payment.Status == LedgerEntryStatus.NeedsReview && payment.Category is not null)
        {
            payment.Status = LedgerEntryStatus.AutoImported;
        }

        DeductibilityService.Resolve(payment, rules);
        foreach (ExpenseDocument expenseDocument in documents.Where(d => d.LedgerEntryId == document.Id))
        {
            expenseDocument.LedgerEntryId = payment.Id;
        }

        string label = document.DocumentLabel;
        LedgerSupport.Void(document, $"{label} e plătit din bancă pe {payment.Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}; documentul justifică acea plată.");
        document.SourceDocumentId = null;
        AccountingAudit.Record(db, pfaId, nameof(LedgerEntry), payment.Id, "LINK_DOCUMENT_PAYMENT", before,
            new { paymentId = payment.Id, voidedId = document.Id, score = link.Score },
            chosenBy is null ? link.Why : $"{chosenBy} {link.Why}", userId);
    }

    internal static DateOnly DocumentDateOf(LedgerEntry entry) => entry.DocumentDate ?? entry.Date;

    private static string Lei(decimal value) => Math.Abs(value).ToString("#,##0.00", Ro) + " lei";

    private static object Snapshot(LedgerEntry entry) => new
    {
        entry.Id, entry.Date, entry.DocumentDate, entry.Amount, entry.PaymentMethod, entry.TransactionType, entry.Category,
        entry.PersonalAmount, entry.SourceDocumentId, entry.DocumentLabel, entry.Description, entry.Status, entry.ReconciliationStatus,
    };

    /// <summary>Înregistrările de care depinde altceva (corecturi, active, chirii, plăți nerezidenți): nu se ating.</summary>
    private static async Task<HashSet<Guid>> ReferencedAsync(IApplicationDbContext db, List<Guid> ids, CancellationToken cancellationToken)
    {
        var referenced = new HashSet<Guid>();
        referenced.UnionWith(await db.LedgerEntries.Where(e => e.StornoOfEntryId != null && ids.Contains(e.StornoOfEntryId.Value)).Select(e => e.StornoOfEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.LedgerEntries.Where(e => e.CorrectsEntryId != null && ids.Contains(e.CorrectsEntryId.Value)).Select(e => e.CorrectsEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.PeriodCorrections.Where(c => c.LedgerEntryId != null && ids.Contains(c.LedgerEntryId.Value)).Select(c => c.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.PfaAssets.Where(a => a.AcquisitionEntryId != null && ids.Contains(a.AcquisitionEntryId.Value)).Select(a => a.AcquisitionEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.NonResidentPayments.Where(p => p.LedgerEntryId != null && ids.Contains(p.LedgerEntryId.Value)).Select(p => p.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.RentPayments.Where(p => p.LedgerEntryId != null && ids.Contains(p.LedgerEntryId.Value)).Select(p => p.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        return referenced;
    }
}
