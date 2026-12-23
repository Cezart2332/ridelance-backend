using System.Globalization;
using Application.Abstractions.Data;
using Application.Accounting.Contracts;
using Domain.Accounting;
using Domain.Expenses;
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
        // Întâi notele: bonul explicat de o notă își primește plata direct la „Protocol”.
        int explained = await ExpenseNotes.LinkAsync(db, context.PfaId, cancellationToken);
        if (explained > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        DocumentPaymentResult result = await DocumentPayments.LinkAsync(db, context.PfaId, context.ClosedPeriods, context.Rules, context.Options.ExpenseMatchDays, null, cancellationToken);
        List<string> notes = [];
        if (explained > 0)
        {
            notes.Add(explained == 1 ? "O notă justificativă legată de bonul ei." : $"{explained} note justificative legate de bonurile lor.");
        }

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

/// <summary>Un document încărcat fără plată găsită, cu plățile din bancă de aceeași sumă din jurul datei.</summary>
/// <param name="Unreadable">Data sau totalul nu s-au putut citi: omul le completează la răspuns.</param>
internal sealed record UnpaidDocument(ExpenseDocument Document, IReadOnlyList<LedgerEntry> Payments, bool Unreadable = false)
{
    /// <summary>Data din document sau, necitită, ziua încărcării.</summary>
    public DateOnly Date => Document.Date ?? DateOnly.FromDateTime(Document.UploadedAtUtc);
}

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
    /// <summary>Plata cu cardul de vineri seara apare în extras marți sau miercuri: bonul pe care scrie CARD așteaptă mai mult.</summary>
    private const int CardMatchDays = 5;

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
        List<ExpenseDocument> documents = await db.ExpenseDocuments
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId != null)
            .ToListAsync(cancellationToken);

        int duplicates = 0;
        if (documented.Count > 0)
        {
            // Plățile care au deja un document: o a doua încărcare a aceluiași bon e dublura lor.
            List<Guid> documentedIds = [.. documented.Select(e => e.Id)];
            List<decimal> amounts = [.. documented.Select(e => e.Amount).Distinct()];
            List<LedgerEntry> justified = await db.LedgerEntries
                .Where(e => e.PfaRegistrationId == pfaId && e.SourceDocumentId != null && e.StornoOfEntryId == null &&
                            amounts.Contains(e.Amount) && !documentedIds.Contains(e.Id))
                .ToListAsync(cancellationToken);
            duplicates = VoidDuplicates(db, pfaId, documented, justified, documents, userId);
        }

        Pool pool = await PoolAsync(db, pfaId, closed, documented, documents, matchDays, tracking: true, cancellationToken);
        if (pool.Documented.Count == 0)
        {
            return new DocumentPaymentResult(0, duplicates);
        }

        List<LedgerEntry> payments = await PaymentsAsync(db, pfaId, closed, pool.Documented, matchDays, tracking: true, cancellationToken);
        (List<DocumentPaymentCandidate> links, _) = Resolve(Candidates(pool, payments, matchDays));
        string? pfaCui = links.Count == 0 ? null : await PfaCuiAsync(db, pfaId, cancellationToken);
        foreach (DocumentPaymentCandidate link in links)
        {
            await ApplyAsync(db, pfaId, rules, pool, link, pfaCui, null, userId, cancellationToken);
        }

        return new DocumentPaymentResult(links.Count, duplicates);
    }

    /// <summary>Plățile din bancă cu mai multe bonuri la fel de potrivite: adminul alege (excepția „Bon de ales”).</summary>
    internal static async Task<IReadOnlyDictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>>> ChoicesAsync(
        IApplicationDbContext db, Guid pfaId, int matchDays, CancellationToken cancellationToken)
    {
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        Pool pool = await PoolAsync(db, pfaId, closed, null, null, matchDays, tracking: false, cancellationToken);
        if (pool.Documented.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<DocumentPaymentCandidate>>();
        }

        List<LedgerEntry> payments = await PaymentsAsync(db, pfaId, closed, pool.Documented, matchDays, tracking: false, cancellationToken);
        return Resolve(Candidates(pool, payments, matchDays)).Ties;
    }

    /// <summary>
    /// Documentele încărcate care, după <paramref name="unpaidDays"/> zile, n-au nicio plată în extras: întrebarea
    /// „Cum a fost plătit?”, cu plățile din bancă de aceeași sumă din jurul datei (orice comerciant).
    /// Cele cu mai multe plăți la fel de potrivite sunt deja „Bon de ales”.
    /// </summary>
    internal static async Task<IReadOnlyList<UnpaidDocument>> UnpaidAsync(
        IApplicationDbContext db, Guid pfaId, DateOnly start, DateOnly end, DateOnly today, int unpaidDays, int matchDays, CancellationToken cancellationToken)
    {
        DateOnly last = today.AddDays(-unpaidDays) < end ? today.AddDays(-unpaidDays) : end;
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];

        // Necitite (G7): nu se pot potrivi; întrebarea apare imediat, cu data și totalul de completat.
        var from0 = start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var to0 = end.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        List<UnpaidDocument> unreadable = [.. (await db.ExpenseDocuments.AsNoTracking()
                .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId == null && (d.Date == null || d.Total == null || d.Total <= 0) &&
                            (d.Date != null ? d.Date >= start && d.Date <= end : d.UploadedAtUtc >= from0 && d.UploadedAtUtc < to0))
                .InUse(db)
                .ToListAsync(cancellationToken))
            .Select(d => new UnpaidDocument(d, [], Unreadable: true))
            .Where(u => !closed.Contains(LedgerSupport.PeriodOf(u.Date)))];

        List<ExpenseDocument> waiting = [.. (await PendingAsync(db, pfaId, closed, tracking: false, cancellationToken))
            .Where(d => d.Date >= start && d.Date <= last)];
        if (waiting.Count == 0)
        {
            return unreadable;
        }

        HashSet<Guid> choosing = [.. (await ChoicesAsync(db, pfaId, matchDays, cancellationToken)).Values.SelectMany(c => c).Select(c => c.Document.Id)];
        waiting.RemoveAll(d => choosing.Contains(d.Id));
        if (waiting.Count == 0)
        {
            return unreadable;
        }

        DateOnly from = waiting.Min(d => d.Date!.Value).AddDays(-1);
        DateOnly to = waiting.Max(d => d.Date!.Value).AddDays(matchDays);
        List<decimal> amounts = [.. waiting.Select(d => -d.Total!.Value).Distinct()];
        List<LedgerEntry> payments = await db.LedgerEntries.AsNoTracking()
            .Where(OpenBankPayment(pfaId, closed))
            .Where(e => e.Date >= from && e.Date <= to && amounts.Contains(e.Amount))
            .ToListAsync(cancellationToken);
        return [.. unreadable, .. waiting
            .OrderBy(d => d.Date)
            .Select(d => new UnpaidDocument(d, [.. payments
                .Where(p => p.Amount == -d.Total!.Value && p.Date.DayNumber - d.Date!.Value.DayNumber is >= -1 && p.Date.DayNumber - d.Date!.Value.DayNumber <= matchDays)
                .OrderBy(p => Math.Abs(p.Date.DayNumber - d.Date!.Value.DayNumber))]))];
    }

    /// <summary>
    /// Răspunsul la „Bon de ales”: documentul ales devine justificativul plății. Doar o pereche care trece
    /// aceleași reguli ca potrivirea automată.
    /// </summary>
    internal static async Task<bool> LinkChosenAsync(
        IApplicationDbContext db, Guid pfaId, Guid paymentId, Guid documentEntryId, LedgerRules rules, int matchDays, Guid? userId, CancellationToken cancellationToken)
    {
        List<string> closed = [.. await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken)];
        Pool pool = await PoolAsync(db, pfaId, closed, null, null, matchDays, tracking: true, cancellationToken);
        pool.Documented.RemoveAll(e => e.Id != documentEntryId);
        if (pool.Documented.Count == 0)
        {
            return false;
        }

        List<LedgerEntry> payments = [.. (await PaymentsAsync(db, pfaId, closed, pool.Documented, matchDays, tracking: true, cancellationToken)).Where(e => e.Id == paymentId)];
        DocumentPaymentCandidate? chosen = Candidates(pool, payments, matchDays).SingleOrDefault();
        if (chosen is null)
        {
            return false;
        }

        await ApplyAsync(db, pfaId, rules, pool, chosen, await PfaCuiAsync(db, pfaId, cancellationToken), "Bonul ales de admin.", userId, cancellationToken);
        return true;
    }

    /// <summary>
    /// Ce se potrivește: plățile „numerar / card neconectat” cu document și documentele încărcate care încă
    /// își așteaptă plata (fiecare ca o plată de aceeași sumă, la data lui, la comerciantul lui).
    /// </summary>
    private sealed record Pool(List<LedgerEntry> Documented, List<ExpenseDocument> Documents, Dictionary<Guid, ExpenseDocument> Pending, ExpenseUploads.Uploads Uploads)
    {
        public string? OnReceipt(LedgerEntry document) =>
            Pending.TryGetValue(document.Id, out ExpenseDocument? pending)
                ? pending.PaymentOnReceipt
                : Documents.FirstOrDefault(d => d.LedgerEntryId == document.Id)?.PaymentOnReceipt;
    }

    private static async Task<Pool> PoolAsync(
        IApplicationDbContext db, Guid pfaId, List<string> closed, List<LedgerEntry>? documented, List<ExpenseDocument>? documents, int matchDays, bool tracking,
        CancellationToken cancellationToken)
    {
        documented ??= await DocumentedAsync(db, pfaId, closed, tracking, cancellationToken);
        documents ??= await (tracking ? db.ExpenseDocuments : db.ExpenseDocuments.AsNoTracking())
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId != null)
            .ToListAsync(cancellationToken);
        var pending = new Dictionary<Guid, ExpenseDocument>();
        List<LedgerEntry> all = [.. documented];
        ExpenseUploads.Uploads uploads = await ExpenseUploads.LoadAsync(db, pfaId, matchDays, tracking, cancellationToken);
        foreach (ExpenseDocument document in (await PendingAsync(db, pfaId, closed, tracking, cancellationToken))
                     .Concat(uploads.New.Where(d => !closed.Contains(LedgerSupport.PeriodOf(d.Date!.Value))))
                     .Where(d => !uploads.Duplicates.Contains(d.DocumentId) || !uploads.Sheets.ContainsKey(d.DocumentId)))
        {
            pending[document.Id] = document;
            all.Add(new LedgerEntry
            {
                Id = document.Id,
                PfaRegistrationId = pfaId,
                Date = document.Date!.Value,
                Amount = -document.Total!.Value,
                Counterparty = document.Merchant,
                DocumentLabel = Label(document),
                Source = LedgerSource.Upload,
                CreatedAtUtc = document.UploadedAtUtc,
            });
        }

        return new Pool(all, documents, pending, uploads);
    }

    /// <summary>Documentele încărcate, citite (dată și total), încă fără plată, din lunile deschise.</summary>
    private static async Task<List<ExpenseDocument>> PendingAsync(IApplicationDbContext db, Guid pfaId, List<string> closed, bool tracking, CancellationToken cancellationToken)
    {
        List<ExpenseDocument> pending = await (tracking ? db.ExpenseDocuments : db.ExpenseDocuments.AsNoTracking())
            .Where(d => d.PfaRegistrationId == pfaId && d.LedgerEntryId == null && d.Date != null && d.Total > 0 &&
                        !db.Documents.Any(f => f.Id == d.DocumentId && f.Status == Domain.Documents.DocumentStatus.Rejected))
            .InUse(db)
            .ToListAsync(cancellationToken);
        pending.RemoveAll(d => closed.Contains(LedgerSupport.PeriodOf(d.Date!.Value)));
        return pending;
    }

    private static string Label(ExpenseDocument document) => document.Number is { Length: > 0 } number
        ? $"Bon fiscal nr. {number}"
        : $"Bon fiscal {document.Date!.Value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}";

    private static Task<string?> PfaCuiAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken) =>
        db.PfaRegistrations.Where(p => p.Id == pfaId).Select(p => p.Cui).SingleOrDefaultAsync(cancellationToken);

    /// <summary>Plata din bancă fără document, dintr-o lună deschisă, care poate primi un bon.</summary>
    private static System.Linq.Expressions.Expression<Func<LedgerEntry, bool>> OpenBankPayment(Guid pfaId, List<string> closed) => e =>
        e.PfaRegistrationId == pfaId &&
        e.Source == LedgerSource.Bank &&
        e.BankTransactionId != null &&
        e.TransactionType == LedgerTransactionType.Expense &&
        e.SourceDocumentId == null &&
        e.EFacturaMessageId == null &&
        e.SettlementGroupId == null &&
        e.Status != LedgerEntryStatus.Locked &&
        !e.ClosedPeriodFlag &&
        e.StornoOfEntryId == null &&
        !closed.Contains(e.AccountingPeriod);

    /// <summary>Plățile „numerar” sau „card neconectat” cu document, din lunile deschise, de care nu depinde altceva.</summary>
    private static async Task<List<LedgerEntry>> DocumentedAsync(
        IApplicationDbContext db, Guid pfaId, List<string> closed, bool tracking, CancellationToken cancellationToken)
    {
        IQueryable<LedgerEntry> entries = tracking ? db.LedgerEntries : db.LedgerEntries.AsNoTracking();
        List<LedgerEntry> documented = await entries
            .Where(e => e.PfaRegistrationId == pfaId &&
                        e.Source == LedgerSource.Upload &&
                        e.BankTransactionId == null &&
                        // „Bancă” fără tranzacție (versiunea veche, G3) așteaptă și ea plata din extras.
                        (e.PaymentMethod == PaymentMethod.Manual || e.PaymentMethod == PaymentMethod.Cash || e.PaymentMethod == PaymentMethod.Bank) &&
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
        DateOnly to = documented.Max(DocumentDateOf).AddDays(Math.Max(matchDays, CardMatchDays));
        List<decimal> amounts = [.. documented.Select(e => e.Amount).Distinct()];
        IQueryable<LedgerEntry> entries = tracking ? db.LedgerEntries : db.LedgerEntries.AsNoTracking();
        return entries
            .Where(OpenBankPayment(pfaId, closed))
            .Where(e => e.Date >= from && e.Date <= to && amounts.Contains(e.Amount))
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
    private static List<DocumentPaymentCandidate> Candidates(Pool pool, IEnumerable<LedgerEntry> payments, int matchDays)
    {
        List<LedgerEntry> open = [.. payments];
        var candidates = new List<DocumentPaymentCandidate>();
        foreach (LedgerEntry document in pool.Documented)
        {
            string? onReceipt = pool.OnReceipt(document);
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
        if (days < -1 || days > (onReceipt == ExpenseUploads.Card ? Math.Max(matchDays, CardMatchDays) : matchDays))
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

    private static async Task ApplyAsync(
        IApplicationDbContext db, Guid pfaId, LedgerRules rules, Pool pool, DocumentPaymentCandidate link, string? pfaCui, string? chosenBy, Guid? userId,
        CancellationToken cancellationToken)
    {
        if (pool.Pending.TryGetValue(link.Document.Id, out ExpenseDocument? pending))
        {
            DeductibleExpense? sheet = pool.Uploads.Sheets.GetValueOrDefault(pending.DocumentId);
            string? category = sheet is null ? null : await ExpenseUploads.CategoryAsync(db, sheet, pending.Merchant, rules, cancellationToken);
            if (pool.Uploads.Explained.Contains(pending.DocumentId))
            {
                pending.PersonalAmount = 0;
            }

            if (pool.Uploads.New.Contains(pending))
            {
                db.ExpenseDocuments.Add(pending);
            }

            Confirm(db, pfaId, rules, pending, link, category, pfaCui, pool.Uploads.Approved.Contains(pending.DocumentId), chosenBy, userId);
            if (sheet is not null)
            {
                ExpenseUploads.Complete(sheet, pending, link.Payment, rules);
            }
        }
        else
        {
            Merge(db, pfaId, rules, link, pool.Documents, chosenBy, userId);
        }
    }

    /// <summary>
    /// Documentul încărcat care își aștepta plata devine justificativul plății din bancă, ca la confirmarea
    /// „din cont”: partea personală din liniile bonului, categoria comerciantului, siguranța după CUI.
    /// </summary>
    private static void Confirm(
        IApplicationDbContext db, Guid pfaId, LedgerRules rules, ExpenseDocument document, DocumentPaymentCandidate link, string? category, string? pfaCui, bool approved, string? chosenBy, Guid? userId)
    {
        LedgerEntry payment = link.Payment;
        object before = Snapshot(payment);
        decimal total = document.Total!.Value;
        IReadOnlyList<ExpenseLineDto> lines = AccountingJson.Deserialize<List<ExpenseLineDto>>(document.LinesJson, []) ?? [];
        payment.SourceDocumentId = document.DocumentId;
        payment.PersonalAmount = Math.Min(document.PersonalAmount ?? ReceiptSplit.PersonalAmount(lines, total), total);
        payment.Category = category ?? payment.Category ?? DeductibilityService.Classify(rules.Categories, document.Date!.Value, document.Merchant)?.Category;
        payment.DocumentDate = document.Date == payment.Date ? null : document.Date;
        payment.ProposedClassification = null;
        payment.ReconciliationStatus = ReceiptSplit.Confidence(document.BeneficiaryCui, pfaCui, payment.Category, document.MerchantCui, approved);
        if (payment.Status == LedgerEntryStatus.NeedsReview && payment.Category is not null)
        {
            payment.Status = LedgerEntryStatus.AutoImported;
        }

        DeductibilityService.Resolve(payment, rules);
        document.LedgerEntryId = payment.Id;
        AccountingAudit.Record(db, pfaId, nameof(LedgerEntry), payment.Id, "LINK_DOCUMENT_PAYMENT", before,
            new { paymentId = payment.Id, expenseDocumentId = document.Id, score = link.Score },
            chosenBy is null ? link.Why : $"{chosenBy} {link.Why}", userId);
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
    internal static async Task<HashSet<Guid>> ReferencedAsync(IApplicationDbContext db, List<Guid> ids, CancellationToken cancellationToken)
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
