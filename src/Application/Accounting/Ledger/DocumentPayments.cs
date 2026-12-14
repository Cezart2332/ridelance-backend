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

/// <summary>
/// Regulile legăturii document ↔ plată (plan registre ca la carte, §3.2 și §3.4):
/// <list type="number">
/// <item>Același document încărcat de două ori (aceeași sumă, aceeași dată, același comerciant, același
/// număr când există) justifică o singură plată: dublura se anulează, nu rămâne o a doua ieșire de bani.</item>
/// <item>Un document trecut „numerar” sau „card / cont neconectat” se leagă de plata din bancă cu exact
/// aceeași sumă, în ± N zile, la același comerciant (sau, fără nume în extras, în aceeași zi ori a doua zi).
/// Doar perechile unice în ambele sensuri; la egalitate nu se ghicește. Plata din bancă rămâne
/// înregistrarea, documentul devine justificativul ei, iar plata „numerar” inventată se anulează.</item>
/// </list>
/// Lunile închise și înregistrările blocate nu se ating. Nimic nu se șterge: anulările rămân ca urmă, cu
/// suma 0, iar jurnalul de audit păstrează valorile de dinainte.
/// </summary>
public static class DocumentPayments
{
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
        List<LedgerEntry> documented = await db.LedgerEntries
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
        if (documented.Count == 0)
        {
            return new DocumentPaymentResult(0, 0);
        }

        HashSet<Guid> referenced = await ReferencedAsync(db, [.. documented.Select(e => e.Id)], cancellationToken);
        documented.RemoveAll(e => referenced.Contains(e.Id));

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
        int linked = await LinkToBankAsync(db, pfaId, closed, rules, matchDays, documented, documents, userId, cancellationToken);
        return new DocumentPaymentResult(linked, duplicates);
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
                    new { duplicateOf = original.Id }, "Același document încărcat de două ori.", userId);
                documented.Remove(entry);
                voided++;
            }
        }

        return voided;
    }

    /// <summary>Același document: același comerciant și, când ambele au număr, același număr.</summary>
    private static bool SameDocument(LedgerEntry first, LedgerEntry second, List<ExpenseDocument> documents)
    {
        if (!CounterpartyRules.SimilarMerchant(first.Counterparty, second.Counterparty))
        {
            return false;
        }

        string? a = documents.FirstOrDefault(d => d.LedgerEntryId == first.Id)?.Number?.Trim();
        string? b = documents.FirstOrDefault(d => d.LedgerEntryId == second.Id)?.Number?.Trim();
        return string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<int> LinkToBankAsync(
        IApplicationDbContext db,
        Guid pfaId,
        List<string> closed,
        LedgerRules rules,
        int matchDays,
        List<LedgerEntry> documented,
        List<ExpenseDocument> documents,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        if (documented.Count == 0)
        {
            return 0;
        }

        DateOnly from = documented.Min(DocumentDateOf).AddDays(-1);
        DateOnly to = documented.Max(DocumentDateOf).AddDays(matchDays);
        List<decimal> amounts = [.. documented.Select(e => e.Amount).Distinct()];
        List<LedgerEntry> payments = await db.LedgerEntries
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

        List<(LedgerEntry Document, LedgerEntry Payment)> pairs = [.. documented
            .SelectMany(document => payments.Where(payment => Fits(document, payment, matchDays)).Select(payment => (document, payment)))];

        int linked = 0;
        bool progress = true;
        while (progress)
        {
            progress = false;
            foreach ((LedgerEntry document, LedgerEntry payment) in pairs.ToList())
            {
                // Doar perechea unică în ambele sensuri; la egalitate rămâne întrebare, nu potrivire.
                if (pairs.Count(p => p.Document == document) != 1 || pairs.Count(p => p.Payment == payment) != 1)
                {
                    continue;
                }

                Merge(db, pfaId, rules, document, payment, documents, userId);
                pairs.RemoveAll(p => p.Document == document || p.Payment == payment);
                linked++;
                progress = true;
            }
        }

        return linked;
    }

    /// <summary>Aceeași sumă, plata în ± N zile de la document, același comerciant.</summary>
    private static bool Fits(LedgerEntry document, LedgerEntry payment, int matchDays)
    {
        if (payment.Amount != document.Amount)
        {
            return false;
        }

        int days = payment.Date.DayNumber - DocumentDateOf(document).DayNumber;
        if (days < -1 || days > matchDays)
        {
            return false;
        }

        return CounterpartyRules.SimilarMerchant(document.Counterparty, payment.Counterparty) ||
               CounterpartyRules.SimilarMerchant(document.Counterparty, payment.Description) ||
               string.IsNullOrWhiteSpace(payment.Counterparty) && days is >= 0 and <= 1;
    }

    /// <summary>Plata din bancă primește documentul; plata „numerar / card neconectat” se anulează.</summary>
    private static void Merge(
        IApplicationDbContext db, Guid pfaId, LedgerRules rules, LedgerEntry document, LedgerEntry payment, List<ExpenseDocument> documents, Guid? userId)
    {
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
            new { paymentId = payment.Id, voidedId = document.Id }, "Documentul are plata în extras: aceeași sumă, aceeași perioadă, același comerciant.", userId);
    }

    private static DateOnly DocumentDateOf(LedgerEntry entry) => entry.DocumentDate ?? entry.Date;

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
