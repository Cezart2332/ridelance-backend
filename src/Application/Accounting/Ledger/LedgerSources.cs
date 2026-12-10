using System.Globalization;
using System.Text.RegularExpressions;
using Application.Abstractions.Data;
using Application.Accounting.Contracts;
using Application.Accounting.Documents;
using Application.Abstractions.Services;
using Domain.Accounting;
using Domain.Banking;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>Ce știe un importator despre PFA-ul pe care îl importă.</summary>
/// <param name="From">De la ce dată se importă (începutul colaborării contabile), sau fără limită.</param>
/// <param name="To">Data încetării colaborării: operațiunile de după ea se ignoră (B8).</param>
public sealed record LedgerImportContext(
    Guid PfaId,
    Guid UserId,
    DateOnly? From,
    LedgerRules Rules,
    IReadOnlySet<string> ClosedPeriods,
    AccountingOptions Options,
    DateOnly? To = null);

/// <summary>Rezultatul unui importator: înregistrări noi, înregistrări completate, observații.</summary>
public sealed record LedgerImportResult(LedgerSource Source, int Created, int Updated, IReadOnlyList<string> Notes);

/// <summary>
/// O sursă a ledger-ului (spec contabilitate B6). Idempotentă: a doua rulare nu creează nimic nou.
/// Nu salvează; rulatorul salvează după fiecare sursă, ca următoarea să vadă ce a creat aceasta.
/// </summary>
public interface ILedgerSource
{
    /// <summary>Ordinea rulării: banca întâi, apoi platformele și Oblio, care se leagă de ea.</summary>
    int Order { get; }

    Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken);
}

/// <summary>Platforma (Bolt, Uber) recunoscută după contrapartida sau detaliile unei plăți.</summary>
internal static class PlatformPayouts
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(200);

    public static LedgerSource? PlatformOf(AccountingOptions options, params string?[] texts)
    {
        string haystack = string.Join(' ', texts.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (haystack.Length == 0)
        {
            return null;
        }

        foreach ((string platform, string pattern) in options.PlatformCounterpartyPatterns)
        {
            if (!string.IsNullOrWhiteSpace(pattern) &&
                Regex.IsMatch(haystack, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout))
            {
                return platform.ToUpperInvariant() switch
                {
                    "BOLT" => LedgerSource.Bolt,
                    "UBER" => LedgerSource.Uber,
                    _ => null,
                };
            }
        }

        return null;
    }

    public static string Name(LedgerSource platform) => platform == LedgerSource.Bolt ? "Bolt" : "Uber";

    /// <summary>Explicația din RJIP pentru banii intrați de la platformă.</summary>
    public static string IncomeDescription(LedgerSource platform, string? details) =>
        LedgerSupport.Cut($"Încasare {Name(platform)} din curse{(string.IsNullOrWhiteSpace(details) ? string.Empty : $": {details.Trim()}")}", LedgerSupport.DescriptionLength);
}

/// <summary>
/// Open Banking: fiecare tranzacție rezervată a conturilor PFA-ului devine o înregistrare. Întâi
/// contrapartida (spec flux contabil §6): încasarea de la platformă (venit, la data din extras),
/// titularul (R40, R41), ANAF/Trezoreria (R42), alt cont al PFA-ului (R43). Restul: plățile se
/// clasifică după <see cref="ExpenseCategoryRule"/> și rămân fără document (R01), încasările
/// neidentificate intră la verificare.
/// </summary>
internal sealed class BankLedgerSource(IApplicationDbContext db) : ILedgerSource
{
    public int Order => 0;

    public async Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        // Conturile PFA-ului: aceeași definiție ca în controlul de sold (QA 3).
        IQueryable<BankTransaction> transactions = await PfaBankTransactions.QueryAsync(db, context.PfaId, context.UserId, cancellationToken);
        if (context.From is { } from)
        {
            transactions = transactions.Where(t => (t.BookingDate ?? t.ValueDate) >= from);
        }

        if (context.To is { } to)
        {
            transactions = transactions.Where(t => (t.BookingDate ?? t.ValueDate) <= to);
        }

        // O tranzacție cu propunerea de asociere în așteptare nu devine încă înregistrare (R36).
        List<BankTransaction> fresh = await transactions
            .Where(t => !db.LedgerEntries.Any(e => e.PfaRegistrationId == context.PfaId && e.BankTransactionId == t.Id) &&
                        !db.LedgerMatchProposals.Any(p => p.PfaRegistrationId == context.PfaId && p.BankTransactionId == t.Id && p.Accepted != false))
            .OrderBy(t => t.BookingDate ?? t.ValueDate)
            .ToListAsync(cancellationToken);
        PfaIdentity identity = await IdentityAsync(context, cancellationToken);
        List<CounterpartyClassificationRule> learned = await db.CounterpartyClassificationRules.AsNoTracking()
            .Where(r => r.PfaRegistrationId == context.PfaId)
            .ToListAsync(cancellationToken);
        int updated = await ProposeForOpenAsync(context, identity, learned, cancellationToken);
        if (fresh.Count == 0)
        {
            return new LedgerImportResult(LedgerSource.Bank, 0, updated, []);
        }

        List<Guid> rejected = await db.LedgerMatchProposals
            .Where(p => p.PfaRegistrationId == context.PfaId && p.Accepted == false)
            .Select(p => p.BankTransactionId)
            .ToListAsync(cancellationToken);
        Dictionary<BankTransaction, LedgerEntry> proposals = await ReceiptPaymentsAsync(context, identity, fresh, rejected, cancellationToken);
        foreach ((BankTransaction transaction, LedgerEntry receipt) in proposals)
        {
            db.LedgerMatchProposals.Add(new LedgerMatchProposal
            {
                Id = Guid.NewGuid(),
                PfaRegistrationId = context.PfaId,
                BankTransactionId = transaction.Id,
                LedgerEntryId = receipt.Id,
                CreatedAtUtc = DateTime.UtcNow,
            });
        }

        int created = 0;
        foreach (BankTransaction transaction in fresh.Where(t => !proposals.ContainsKey(t)))
        {
            LedgerEntry entry = Entry(context, identity, transaction, learned);
            DeductibilityService.Resolve(entry, context.Rules);
            db.LedgerEntries.Add(entry);
            created++;
        }

        IReadOnlyList<string> notes = proposals.Count == 0
            ? []
            : [$"{proposals.Count} plăți din bancă par să fie ale unor bonuri deja înregistrate; confirmă asocierea."];
        return new LedgerImportResult(LedgerSource.Bank, created, updated, notes);
    }

    /// <summary>
    /// Excepțiile deja importate din lunile deschise, încă fără propunere: primesc regula învățată sau
    /// propunerea din contrapartidă (aceleași reguli ca la import). Lunile închise nu se ating.
    /// </summary>
    private async Task<int> ProposeForOpenAsync(
        LedgerImportContext context, PfaIdentity identity, IReadOnlyList<CounterpartyClassificationRule> learned, CancellationToken cancellationToken)
    {
        List<string> closed = [.. context.ClosedPeriods];
        List<LedgerEntry> open = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == context.PfaId && e.Source == LedgerSource.Bank && e.BankTransactionId != null &&
                        e.StornoOfEntryId == null && !e.ClosedPeriodFlag && e.Status != LedgerEntryStatus.Locked && !closed.Contains(e.AccountingPeriod) &&
                        e.ProposedClassification == null && e.SourceDocumentId == null && e.EFacturaMessageId == null &&
                        (e.ReconciliationStatus == ReconciliationStatus.NeedsReview ||
                         e.ReconciliationStatus == ReconciliationStatus.Unmatched && e.Category == null))
            .ToListAsync(cancellationToken);
        if (open.Count == 0)
        {
            return 0;
        }

        List<Guid> ids = [.. open.Select(e => e.BankTransactionId!.Value)];
        Dictionary<Guid, BankTransaction> transactions = await db.BankTransactions.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, cancellationToken);

        int updated = 0;
        foreach (LedgerEntry entry in open)
        {
            if (!transactions.TryGetValue(entry.BankTransactionId!.Value, out BankTransaction? transaction))
            {
                continue;
            }

            string? details = string.IsNullOrWhiteSpace(transaction.RemittanceInfo) ? null : transaction.RemittanceInfo.Trim();
            if (BankClassifications.Match(learned, transaction.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, details) is { } rule)
            {
                BankClassifications.Apply(entry, rule.Classification, context.Rules, verified: false);
                updated++;
                continue;
            }

            CounterpartyKind kind = CounterpartyRules.Classify(
                transaction.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, details, identity, context.Options);
            if (kind != CounterpartyKind.PlatformSettlement && BankClassifications.FromKind(kind) is { } proposal)
            {
                BankClassifications.Propose(entry, proposal);
                updated++;
            }
        }

        return updated;
    }

    /// <summary>
    /// R36: bonurile plătite cu card neconectat (canal <c>MANUAL</c>, fără tranzacție) și plățile noi din bancă
    /// cu aceeași sumă, același comerciant și data în ± N zile. Doar perechile unice, în ambele sensuri.
    /// </summary>
    private async Task<Dictionary<BankTransaction, LedgerEntry>> ReceiptPaymentsAsync(
        LedgerImportContext context, PfaIdentity identity, List<BankTransaction> fresh, List<Guid> rejected, CancellationToken cancellationToken)
    {
        List<LedgerEntry> receipts = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == context.PfaId &&
                        e.PaymentMethod == PaymentMethod.Manual &&
                        e.BankTransactionId == null &&
                        e.Amount < 0 &&
                        e.Status != LedgerEntryStatus.Locked &&
                        !db.LedgerMatchProposals.Any(p => p.LedgerEntryId == e.Id && p.Accepted != false))
            .ToListAsync(cancellationToken);
        if (receipts.Count == 0)
        {
            return [];
        }

        int days = context.Options.ExpenseMatchDays;
        List<(BankTransaction Transaction, LedgerEntry Receipt)> pairs = [.. fresh
            .Where(t => t.Amount < 0 && !rejected.Contains(t.Id) &&
                        CounterpartyRules.Classify(t.Amount, t.CounterpartyName, t.CounterpartyIban, t.RemittanceInfo, identity, context.Options) == CounterpartyKind.None)
            .SelectMany(t => receipts
                .Where(r => r.Amount == t.Amount &&
                            Math.Abs(r.Date.DayNumber - (t.BookingDate ?? t.ValueDate)!.Value.DayNumber) <= days &&
                            (CounterpartyRules.SimilarMerchant(r.Counterparty, t.CounterpartyName) ||
                             CounterpartyRules.SimilarMerchant(r.Counterparty, t.RemittanceInfo)))
                .Select(r => (t, r)))];

        return pairs
            .Where(pair => pairs.Count(p => p.Transaction == pair.Transaction) == 1 && pairs.Count(p => p.Receipt.Id == pair.Receipt.Id) == 1)
            .ToDictionary(pair => pair.Transaction, pair => pair.Receipt);
    }

    /// <summary>Numele titularului și conturile proprii, pentru R40–R43.</summary>
    private async Task<PfaIdentity> IdentityAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        var pfa = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == context.PfaId)
            .Select(p => new { p.HolderName, p.FullName, p.User.FirstName, p.User.LastName })
            .SingleOrDefaultAsync(cancellationToken);
        List<string> names = [.. new[] { pfa?.HolderName, pfa?.FullName, $"{pfa?.FirstName} {pfa?.LastName}" }
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)];

        List<string?> ibans = await db.BankAccounts.AsNoTracking()
            .Where(a => a.UserId == context.UserId && a.Iban != null)
            .Select(a => a.Iban)
            .ToListAsync(cancellationToken);
        return new PfaIdentity(names, ibans.Where(i => i is not null).Select(i => i!.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Înregistrarea unei tranzacții (spec flux contabil §6): payout-ul platformei, transferul între
    /// conturile proprii și plata la un IBAN de Trezorerie sunt sigure; o regulă învățată pe contrapartidă
    /// se aplică direct; titularul, ANAF după nume și comisionul bancar rămân propuneri de confirmat.
    /// </summary>
    private static LedgerEntry Entry(
        LedgerImportContext context, PfaIdentity identity, BankTransaction transaction, IReadOnlyList<CounterpartyClassificationRule> learned)
    {
        DateOnly date = (transaction.BookingDate ?? transaction.ValueDate)!.Value;
        string label = $"Extras {date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}";
        string? details = string.IsNullOrWhiteSpace(transaction.RemittanceInfo) ? null : transaction.RemittanceInfo.Trim();
        CounterpartyKind kind = CounterpartyRules.Classify(
            transaction.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, details, identity, context.Options);

        if (kind == CounterpartyKind.PlatformSettlement)
        {
            // Banii intrați de la platformă sunt venitul, la data din extras: plățile vin săptămânal și nu
            // se pupă cu raportul lunar, deci nu se mai asociază cu el.
            LedgerSource platform = PlatformPayouts.PlatformOf(context.Options, transaction.CounterpartyName, details)!.Value;
            LedgerEntry payout = LedgerSupport.New(
                context.PfaId, date, platform, transaction.Id.ToString("N"), label, transaction.CounterpartyName,
                PlatformPayouts.IncomeDescription(platform, details),
                LedgerTransactionType.Income, PaymentMethod.Bank, transaction.Amount, transaction.Currency, LedgerEntryStatus.AutoImported, context.ClosedPeriods);
            payout.BankTransactionId = transaction.Id;
            payout.ReconciliationStatus = ReconciliationStatus.Matched;
            return payout;
        }

        LedgerEntry entry = LedgerSupport.New(
            context.PfaId, date, LedgerSource.Bank, transaction.Id.ToString("N"), label, transaction.CounterpartyName,
            (details ?? transaction.CounterpartyName ?? (transaction.Amount > 0 ? "Încasare bancară" : "Plată bancară")).Trim(),
            transaction.Amount > 0 ? LedgerTransactionType.Other : LedgerTransactionType.Expense,
            PaymentMethod.Bank, transaction.Amount, transaction.Currency, LedgerEntryStatus.AutoImported, context.ClosedPeriods);
        entry.BankTransactionId = transaction.Id;

        bool certain = kind == CounterpartyKind.InternalTransfer ||
                       kind == CounterpartyKind.Tax && CounterpartyRules.IsTaxAuthority(transaction.CounterpartyName, transaction.CounterpartyIban, context.Options);
        BankClassification? proposal = BankClassifications.FromKind(kind);
        if (certain)
        {
            BankClassifications.Apply(entry, proposal!.Value, context.Rules, verified: false);
        }
        else if (BankClassifications.Match(learned, transaction.Amount, transaction.CounterpartyName, transaction.CounterpartyIban, details) is { } rule)
        {
            BankClassifications.Apply(entry, rule.Classification, context.Rules, verified: false);
        }
        else if (proposal is { } proposed)
        {
            BankClassifications.Propose(entry, proposed);
        }
        else if (transaction.Amount > 0)
        {
            // Încasare neidentificată: în RJIP (mișcare efectivă), dar nu venit până la clasificare.
            entry.ReconciliationStatus = ReconciliationStatus.NeedsReview;
            if (!entry.ClosedPeriodFlag)
            {
                entry.Status = LedgerEntryStatus.NeedsReview;
            }
        }
        else
        {
            ExpenseCategoryRule? category = DeductibilityService.Classify(context.Rules.Categories, date, transaction.CounterpartyName, details);
            entry.Category = category?.Category;
            entry.ReconciliationStatus = ReconciliationStatus.Unmatched;
            if (category is null && !entry.ClosedPeriodFlag)
            {
                entry.Status = LedgerEntryStatus.NeedsReview;
            }
        }

        entry.Description = LedgerSupport.Cut(entry.Description, LedgerSupport.DescriptionLength);
        return entry;
    }
}

/// <summary>
/// Uber / Bolt pentru PFA Full: banii intrați de la platformă sunt venitul, la data din extras, fără
/// asociere cu raportul lunar. Plățile vin săptămânal și nu se pupă cu raportul; venitul din REF e suma
/// netă intrată (comisionul e deja scăzut, deci factura de comision rămâne doar la dosar), iar suma
/// returnată de Bolt pentru impozitul de 2% rămâne și ea în venit.
/// </summary>
/// <remarks>
/// Importul băncii creează deja încasarea ca venit. Aici se aduc la aceeași regulă înregistrările făcute
/// de versiunea veche în lunile deschise: payout-urile „de reconciliat” devin venit, iar cele descompuse
/// după raport (venit brut + comision + suma returnată) revin la suma din bancă; comisionul și suma
/// returnată se anulează (rămân în același grup, ca urmă). Lunile închise și înregistrările blocate nu se ating.
/// </remarks>
internal sealed class PlatformLedgerSource(IApplicationDbContext db) : ILedgerSource
{
    public int Order => 1;

    public async Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        List<string> closed = [.. context.ClosedPeriods];
        List<LedgerEntry> legacy = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == context.PfaId &&
                        (e.Source == LedgerSource.Bolt || e.Source == LedgerSource.Uber) &&
                        e.BankTransactionId != null &&
                        e.StornoOfEntryId == null &&
                        (e.TransactionType == LedgerTransactionType.PlatformSettlement || e.SettlementGroupId != null))
            .ToListAsync(cancellationToken);
        if (legacy.Count == 0)
        {
            return new LedgerImportResult(LedgerSource.Bolt, 0, 0, []);
        }

        List<Guid> ids = [.. legacy.Select(e => e.BankTransactionId!.Value).Distinct()];
        Dictionary<Guid, BankTransaction> transactions = await db.BankTransactions.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, cancellationToken);

        int updated = 0;
        foreach (IGrouping<Guid, LedgerEntry> group in legacy.GroupBy(e => e.BankTransactionId!.Value))
        {
            // Tot grupul sau nimic: o lună închisă sau un rând blocat oprește conversia întregii plăți.
            if (group.Any(e => e.ClosedPeriodFlag || e.Status == LedgerEntryStatus.Locked || closed.Contains(e.AccountingPeriod)) ||
                !transactions.TryGetValue(group.Key, out BankTransaction? transaction))
            {
                continue;
            }

            string key = transaction.Id.ToString("N");
            LedgerEntry? payout = group.FirstOrDefault(e => e.ExternalId == key);
            // Deja adusă la regula nouă: venitul e suma din bancă, restul grupului e anulat.
            if (payout is null ||
                payout.TransactionType == LedgerTransactionType.Income && payout.Amount == transaction.Amount &&
                group.All(e => e.Id == payout.Id || e.Amount == 0))
            {
                continue;
            }

            var before = new { payout.Amount, payout.TransactionType, payout.ReconciliationStatus, payout.Description };
            string? details = string.IsNullOrWhiteSpace(transaction.RemittanceInfo) ? null : transaction.RemittanceInfo.Trim();
            payout.Amount = transaction.Amount;
            payout.TransactionType = LedgerTransactionType.Income;
            payout.ReconciliationStatus = ReconciliationStatus.Matched;
            payout.PlatformDocumentId = null;
            payout.Description = PlatformPayouts.IncomeDescription(payout.Source, details);
            AccountingAudit.Record(
                db, context.PfaId, nameof(LedgerEntry), payout.Id, "PLATFORM_INCOME_FROM_BANK",
                before,
                new { payout.Amount, payout.TransactionType, payout.ReconciliationStatus, payout.Description },
                "Venitul din platformă e suma intrată în bancă, fără asociere cu raportul lunar.",
                null);

            foreach (LedgerEntry part in group.Where(e => e.Id != payout.Id && e.Amount != 0))
            {
                var partBefore = new { part.Amount, part.TransactionType, part.Description };
                part.Amount = 0;
                part.DeductibleAmount = null;
                part.TransactionType = LedgerTransactionType.Other;
                part.Status = LedgerEntryStatus.Verified;
                part.ReconciliationStatus = ReconciliationStatus.Matched;
                part.Description = LedgerSupport.Cut(
                    $"Anulată: {part.Description} — inclusă deja în suma intrată în bancă.", LedgerSupport.DescriptionLength);
                AccountingAudit.Record(
                    db, context.PfaId, nameof(LedgerEntry), part.Id, "PLATFORM_INCOME_FROM_BANK",
                    partBefore,
                    new { part.Amount, part.TransactionType, part.Description },
                    "Descompunerea după raport nu se mai face: suma din bancă e venitul.",
                    null);
            }

            updated++;
        }

        IReadOnlyList<string> notes = updated == 0
            ? []
            : [$"{updated} încasări de la platforme trecute ca venit direct din bancă, fără raportul lunar."];
        return new LedgerImportResult(LedgerSource.Bolt, 0, updated, notes);
    }
}

/// <summary>
/// Oblio: nu mai importă nimic. Facturarea prin Oblio a fost scoasă — facturile curselor le emite
/// Fonoa și vin din SPV, iar RJIP-ul arată oricum doar banii intrați, nu facturile.
///
/// Rămâne curățenia de după versiunea veche: „încasările în numerar” de câte un leu, create din
/// fiecare factură Oblio fără plată în bancă, se anulează la importul următor.
/// </summary>
internal sealed class OblioLedgerSource(IApplicationDbContext db) : ILedgerSource
{
    public int Order => 2;

    /// <summary>Descrierea rândurilor create de versiunea veche din facturi fără plată bancară.</summary>
    internal const string LegacyReceiptMarker = "fără plată bancară găsită";

    public async Task<LedgerImportResult> ImportAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        int removed = await VoidLegacyReceiptsAsync(context, cancellationToken);
        IReadOnlyList<string> notes = removed > 0
            ? [$"Am anulat în RJIP {removed} încasări create din facturi Oblio fără bani intrați."]
            : [];
        return new LedgerImportResult(LedgerSource.Oblio, 0, removed, notes);
    }

    /// <summary>
    /// Anulează „încasările în numerar” pe care versiunea veche le crea din fiecare factură Oblio fără
    /// plată în bancă — câte un leu, din indicatorul „încasată” citit ca sumă.
    ///
    /// Nu le șterge: înregistrările contabile nu se șterg fizic (spec contabilitate §0 pct. 7). Suma
    /// devine 0, deci rândul iese din RJIP (care arată doar sumele nenule) și din venitul impozabil,
    /// dar rămâne în ledger, iar valorile de dinainte stau în jurnalul de audit.
    ///
    /// Doar ce a creat importul și n-a atins nimeni: sursă Oblio, fără tranzacție bancară, încă „de
    /// verificat”, într-o lună deschisă, nereferit de altceva (corecturi, documente, Z, active, storno).
    /// </summary>
    private async Task<int> VoidLegacyReceiptsAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        List<LedgerEntry> candidates = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == context.PfaId &&
                        e.Source == LedgerSource.Oblio &&
                        e.BankTransactionId == null &&
                        e.Status == LedgerEntryStatus.NeedsReview &&
                        e.TransactionType == LedgerTransactionType.Income &&
                        e.PaymentMethod == PaymentMethod.Cash &&
                        e.Amount != 0 &&
                        !e.ClosedPeriodFlag &&
                        e.Description.Contains(LegacyReceiptMarker))
            .ToListAsync(cancellationToken);
        candidates.RemoveAll(e => context.ClosedPeriods.Contains(e.AccountingPeriod));
        if (candidates.Count == 0)
        {
            return 0;
        }

        List<Guid> ids = [.. candidates.Select(e => e.Id)];
        var referenced = new HashSet<Guid>();
        referenced.UnionWith(await db.LedgerEntries.Where(e => e.StornoOfEntryId != null && ids.Contains(e.StornoOfEntryId.Value)).Select(e => e.StornoOfEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.LedgerEntries.Where(e => e.CorrectsEntryId != null && ids.Contains(e.CorrectsEntryId.Value)).Select(e => e.CorrectsEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.PeriodCorrections.Where(c => c.LedgerEntryId != null && ids.Contains(c.LedgerEntryId.Value)).Select(c => c.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.ExpenseDocuments.Where(d => d.LedgerEntryId != null && ids.Contains(d.LedgerEntryId.Value)).Select(d => d.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.ZReports.Where(z => z.LedgerEntryId != null && ids.Contains(z.LedgerEntryId.Value)).Select(z => z.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.PfaAssets.Where(a => a.AcquisitionEntryId != null && ids.Contains(a.AcquisitionEntryId.Value)).Select(a => a.AcquisitionEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.NonResidentPayments.Where(p => p.LedgerEntryId != null && ids.Contains(p.LedgerEntryId.Value)).Select(p => p.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.RentPayments.Where(p => p.LedgerEntryId != null && ids.Contains(p.LedgerEntryId.Value)).Select(p => p.LedgerEntryId!.Value).ToListAsync(cancellationToken));
        referenced.UnionWith(await db.LedgerMatchProposals.Where(p => ids.Contains(p.LedgerEntryId)).Select(p => p.LedgerEntryId).ToListAsync(cancellationToken));

        int voided = 0;
        foreach (LedgerEntry entry in candidates.Where(e => !referenced.Contains(e.Id)))
        {
            var before = new { entry.Amount, entry.TransactionType, entry.Status, entry.ReconciliationStatus, entry.Description };
            entry.Amount = 0;
            entry.DeductibleAmount = null;
            entry.TransactionType = LedgerTransactionType.Other;
            entry.Status = LedgerEntryStatus.Verified;
            entry.ReconciliationStatus = ReconciliationStatus.Matched;
            entry.Description = LedgerSupport.Cut($"Anulată: {entry.DocumentLabel} nu a adus bani în PFA (sumă citită greșit din Oblio).", LedgerSupport.DescriptionLength);
            AccountingAudit.Record(
                db, context.PfaId, nameof(LedgerEntry), entry.Id, "VOID_IMPORT",
                before,
                new { entry.Amount, entry.TransactionType, entry.Status, entry.ReconciliationStatus, entry.Description },
                "Încasare creată din factura Oblio, fără bani intrați: suma era indicatorul „încasată” citit greșit.",
                null);
            voided++;
        }

        return voided;
    }
}
