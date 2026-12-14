using System.Globalization;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Application.Accounting.Registers;
using Domain.Accounting;
using Domain.Banking;
using Domain.PfaRegistrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Periods;

/// <summary>Controalele reconcilierii lunare (spec flux contabil §8).</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(UpperSnakeCaseEnumConverter<ReconciliationControl>))]
public enum ReconciliationControl
{
    OpenBanking = 0,
    EFactura = 1,
    CashRegister = 2,
    BoltDocuments = 3,
    UberDocuments = 4,
    UnreconciledPayouts = 5,
    OpenTransactions = 6,
    PlatformCashVsZ = 7,
    BankBalance = 8,

    /// <summary>Registre §7: nicio achiziție „posibil mijloc fix” nedecisă, niciun activ fără clasificare.</summary>
    FixedAssetsClassified = 9,

    /// <summary>Registre §7: amortizarea lunii calculată pentru toate mijloacele fixe active.</summary>
    Depreciation = 10,

    /// <summary>Invariantul: fiecare tranzacție și fiecare document sunt în registru exact o dată.</summary>
    Consistency = 11,
}

/// <param name="Applicable">Fals când controlul nu privește PFA-ul (fără casă de marcat, fără Uber): trece.</param>
public sealed record ReconciliationControlDto(ReconciliationControl Control, bool Passed, bool Applicable, string Detail);

/// <summary>Un payout al lunii: suma virată, venitul brut și comisionul asociate, diferența.</summary>
public sealed record PayoutReconciliationDto(
    Guid BankTransactionId,
    DateOnly Date,
    LedgerSource Platform,
    decimal Payout,
    decimal? Gross,
    decimal? Commission,
    decimal? Difference,
    ReconciliationStatus Status);

public sealed record MonthReconciliationDto(
    Guid PfaId,
    string Period,
    AccountingPeriodStatus Status,
    bool CanClose,
    IReadOnlyList<ReconciliationControlDto> Controls,
    IReadOnlyList<PayoutReconciliationDto> Payouts);

/// <summary><c>GET /accounting/pfas/{pfaId}/periods/{period}/reconciliation</c></summary>
public sealed record GetMonthReconciliationQuery(Guid PfaId, string Period) : IQuery<MonthReconciliationDto>;

internal sealed class GetMonthReconciliationQueryHandler(IApplicationDbContext db, IOptions<AccountingOptions>? options = null)
    : IQueryHandler<GetMonthReconciliationQuery, MonthReconciliationDto>
{
    public async Task<Result<MonthReconciliationDto>> Handle(GetMonthReconciliationQuery query, CancellationToken cancellationToken)
    {
        if (!Documents.PlatformDocumentSupport.IsValidPeriod(query.Period))
        {
            return Result.Failure<MonthReconciliationDto>(AccountingErrors.InvalidPeriod);
        }

        if (!await db.PfaRegistrations.AnyAsync(p => p.Id == query.PfaId, cancellationToken))
        {
            return Result.Failure<MonthReconciliationDto>(AccountingErrors.PfaNotFound);
        }

        return await MonthReconciliation.BuildAsync(db, query.PfaId, query.Period, options?.Value ?? new AccountingOptions(), DateTime.UtcNow, cancellationToken);
    }
}

/// <summary>
/// Checklist-ul unei luni (§8): fiecare sursă și control, cu ce lipsește. „Închide luna” merge doar cu
/// toate trecute; aceeași verificare o face și serverul la închidere.
/// </summary>
internal static class MonthReconciliation
{
    private static readonly CultureInfo Ro = CultureInfo.GetCultureInfo("ro-RO");

    public static async Task<MonthReconciliationDto> BuildAsync(
        IApplicationDbContext db, Guid pfaId, string period, AccountingOptions options, DateTime nowUtc, CancellationToken cancellationToken)
    {
        var start = DateOnly.ParseExact(period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
        DateOnly end = start.AddMonths(1).AddDays(-1);
        var pfa = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == pfaId)
            .Select(p => new { p.UserId })
            .SingleAsync(cancellationToken);

        List<LedgerEntry> entries = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfaId && e.Date >= start && e.Date <= end && !e.ClosedPeriodFlag)
            .ToListAsync(cancellationToken);

        List<ReconciliationControlDto> controls =
        [
            await OpenBankingAsync(db, pfaId, pfa.UserId, nowUtc, cancellationToken),
            await EFacturaAsync(db, pfaId, end, cancellationToken),
            await WithFiscalMemoryAsync(db, pfaId, period, start, end, await CashRegisterAsync(db, pfaId, start, end, entries, cancellationToken), cancellationToken),
            await PlatformDocumentsAsync(db, pfaId, period, Platform.Bolt, entries, cancellationToken),
            await PlatformDocumentsAsync(db, pfaId, period, Platform.Uber, entries, cancellationToken),
            UnreconciledPayouts(entries),
            await OpenTransactionsAsync(db, pfaId, start, end, entries, cancellationToken),
            await PlatformCashAsync(db, pfaId, period, start, end, cancellationToken),
            await BankBalanceAsync(db, pfaId, pfa.UserId, start, end, entries, options, cancellationToken),
            await FixedAssetsClassifiedAsync(db, pfaId, end, cancellationToken),
            await DepreciationAsync(db, pfaId, start, cancellationToken),
            await ConsistencyAsync(db, pfaId, pfa.UserId, start, end, options, cancellationToken),
        ];
        controls = await WithExplanationsAsync(db, pfaId, period, controls, cancellationToken);

        AccountingPeriodStatus status = await db.PfaAccountingPeriods.AsNoTracking()
            .Where(p => p.PfaRegistrationId == pfaId && p.Period == period)
            .Select(p => (AccountingPeriodStatus?)p.Status)
            .SingleOrDefaultAsync(cancellationToken) ?? AccountingPeriodStatus.Open;

        return new MonthReconciliationDto(pfaId, period, status, controls.All(c => c.Passed), controls, Payouts(entries));
    }

    private static string Lei(decimal value) => value.ToString("#,##0.00", Ro) + " lei";

    /// <summary>Fiecare tranzacție și fiecare document exact o dată în registru (tieout).</summary>
    private static async Task<ReconciliationControlDto> ConsistencyAsync(
        IApplicationDbContext db, Guid pfaId, Guid userId, DateOnly start, DateOnly end, AccountingOptions options, CancellationToken cancellationToken)
    {
        Ledger.LedgerImportContext? context = await Ledger.RunLedgerImportCommandHandler.ContextAsync(db, pfaId, userId, options, cancellationToken);
        if (context is null)
        {
            return new ReconciliationControlDto(ReconciliationControl.Consistency, true, false, "Registrele le ține titularul.");
        }

        IReadOnlyList<string> violations = await Ledger.LedgerConsistency.ViolationsAsync(db, context, start, end, cancellationToken);
        if (violations.Count == 0)
        {
            return new ReconciliationControlDto(ReconciliationControl.Consistency, true, true, "Fiecare tranzacție și fiecare document sunt în registru o singură dată.");
        }

        string more = violations.Count > 5 ? $" Încă {violations.Count - 5}." : string.Empty;
        return new ReconciliationControlDto(ReconciliationControl.Consistency, false, true, string.Join(" ", violations.Take(5)) + more);
    }

    /// <summary>Controalele pe care Adminul le poate explica, în loc să le anuleze (registre §7).</summary>
    public static readonly IReadOnlySet<ReconciliationControl> Explainable =
        new HashSet<ReconciliationControl> { ReconciliationControl.PlatformCashVsZ, ReconciliationControl.UnreconciledPayouts };

    /// <summary>Diferența Z vs cash platformă și payout-urile nereconciliate trec cu explicația salvată de Admin.</summary>
    private static async Task<List<ReconciliationControlDto>> WithExplanationsAsync(
        IApplicationDbContext db, Guid pfaId, string period, List<ReconciliationControlDto> controls, CancellationToken cancellationToken)
    {
        List<ReconciliationExplanation> explanations = await db.ReconciliationExplanations.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfaId && e.Period == period)
            .ToListAsync(cancellationToken);
        return [.. controls.Select(control =>
            !control.Passed && Explainable.Contains(control.Control) &&
            explanations.Where(e => e.Control == control.Control.ToString()).MaxBy(e => e.CreatedAtUtc) is { } explanation
                ? control with { Passed = true, Detail = $"{control.Detail} Explicat: {explanation.Note}" }
                : control)];
    }

    /// <summary>Registre §7: achizițiile propuse ca mijloace fixe au decizie, iar activele decise sunt complete.</summary>
    private static async Task<ReconciliationControlDto> FixedAssetsClassifiedAsync(IApplicationDbContext db, Guid pfaId, DateOnly end, CancellationToken cancellationToken)
    {
        int pending = await db.LedgerEntries.AsNoTracking()
            .CountAsync(e => e.PfaRegistrationId == pfaId && e.Date <= end && e.FixedAssetReview == FixedAssetReview.Pending, cancellationToken);
        int incomplete = await db.PfaAssets.AsNoTracking()
            .CountAsync(a => a.PfaRegistrationId == pfaId && a.EntryDate <= end && a.Status == AssetStatus.PendingClassification, cancellationToken);
        if (pending + incomplete == 0)
        {
            return new ReconciliationControlDto(ReconciliationControl.FixedAssetsClassified, true, true, "Nicio achiziție de clasificat.");
        }

        List<string> parts = [];
        if (pending > 0)
        {
            parts.Add($"{pending} posibile mijloace fixe fără decizie");
        }

        if (incomplete > 0)
        {
            parts.Add($"{incomplete} active fără clasă, durată sau punere în funcțiune");
        }

        return new ReconciliationControlDto(ReconciliationControl.FixedAssetsClassified, false, true, string.Join(", ", parts) + ".");
    }

    /// <summary>
    /// Registre §7: fiecare mijloc fix activ care se amortizează în lună are linia lunii. Luna de start
    /// e cea din planul existent; un activ fără plan, dar cu punerea în funcțiune înaintea lunii, lipsește.
    /// </summary>
    private static async Task<ReconciliationControlDto> DepreciationAsync(IApplicationDbContext db, Guid pfaId, DateOnly start, CancellationToken cancellationToken)
    {
        List<PfaAsset> assets = await db.PfaAssets.AsNoTracking()
            .Where(a => a.PfaRegistrationId == pfaId && a.Kind == AssetKind.FixedAsset && a.Status == AssetStatus.Active &&
                        a.InServiceDate != null && a.InServiceDate < start && (a.DisposalDate == null || a.DisposalDate >= start))
            .ToListAsync(cancellationToken);
        if (assets.Count == 0)
        {
            return new ReconciliationControlDto(ReconciliationControl.Depreciation, true, false, "Fără mijloace fixe de amortizat.");
        }

        List<Guid> ids = [.. assets.Select(a => a.Id)];
        HashSet<(Guid, int, int)> lines = [.. (await db.DepreciationLines.AsNoTracking()
                .Where(l => ids.Contains(l.AssetId) && l.Year == start.Year && l.Month == start.Month)
                .Select(l => new { l.AssetId, l.Year, l.Month })
                .ToListAsync(cancellationToken))
            .Select(l => (l.AssetId, l.Year, l.Month))];
        List<FixedAssetRule> rules = await db.FixedAssetRules.AsNoTracking().ToListAsync(cancellationToken);

        // Luna e datorată dacă planul întreg al activului o conține (lunile nu se schimbă la o recalculare).
        List<string> missing = [.. assets
            .Where(a =>
            {
                DepreciationStart rule = rules.Where(r => r.ValidFrom <= a.InServiceDate).MaxBy(r => r.ValidFrom)?.DepreciationStart ?? DepreciationStart.NextMonth;
                bool due = Assets.Depreciation.Plan(a, rule, []).Any(l => l.Year == start.Year && l.Month == start.Month);
                return due && !lines.Contains((a.Id, start.Year, start.Month));
            })
            .Select(a => a.InventoryNumber)];
        return missing.Count == 0
            ? new ReconciliationControlDto(ReconciliationControl.Depreciation, true, true, $"Amortizarea lunii e calculată pentru {assets.Count} mijloace fixe.")
            : new ReconciliationControlDto(ReconciliationControl.Depreciation, false, true, $"Lipsește amortizarea lunii pentru {string.Join(", ", missing)}.");
    }

    /// <summary>Open Banking: sincronizare reușită în ultimele 24 de ore, cu consimțământul valabil.</summary>
    private static async Task<ReconciliationControlDto> OpenBankingAsync(IApplicationDbContext db, Guid pfaId, Guid userId, DateTime nowUtc, CancellationToken cancellationToken)
    {
        Guid? declared = await db.PfaBankAccountDeclarations.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfaId)
            .Select(d => d.BankConnectionId)
            .FirstOrDefaultAsync(cancellationToken);
        BankConnection? connection = await db.BankConnections.AsNoTracking()
            .Where(c => declared != null ? c.Id == declared : c.UserId == userId)
            .OrderByDescending(c => c.Status == BankConnectionStatus.Linked)
            .ThenByDescending(c => c.LastSyncedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        (bool passed, string detail) = connection switch
        {
            null => (false, "Banca nu e conectată."),
            { Status: not BankConnectionStatus.Linked } => (false, "Conexiunea bancară nu e activă."),
            { ConsentExpiresAtUtc: { } expires } when expires <= nowUtc => (false, "Consimțământul bancar a expirat."),
            { LastSyncedAtUtc: null } => (false, "Contul n-a fost sincronizat încă."),
            { LastSyncedAtUtc: { } synced } when synced < nowUtc.AddHours(-24) => (false, $"Ultima sincronizare: {synced:dd.MM.yyyy HH:mm} UTC, acum mai mult de 24 de ore."),
            _ => (true, $"Sincronizat {connection.LastSyncedAtUtc:dd.MM.yyyy HH:mm} UTC."),
        };
        return new ReconciliationControlDto(ReconciliationControl.OpenBanking, passed, true, detail);
    }

    /// <summary>e-Factura: importul SPV a rulat după sfârșitul lunii, deci o acoperă întreagă.</summary>
    private static async Task<ReconciliationControlDto> EFacturaAsync(IApplicationDbContext db, Guid pfaId, DateOnly end, CancellationToken cancellationToken)
    {
        AnafPfaLink? link = await db.AnafPfaLinks.AsNoTracking().SingleOrDefaultAsync(l => l.PfaRegistrationId == pfaId, cancellationToken);
        var covered = end.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        (bool passed, string detail) = link switch
        {
            null => (false, "e-Factura nu e conectată pentru acest PFA."),
            { Status: not AnafPfaLinkStatus.Active } => (false, "Conexiunea e-Factura nu e activă."),
            { LastSyncAtUtc: { } synced } when synced >= covered => (true, $"Import SPV la {synced:dd.MM.yyyy HH:mm} UTC."),
            _ => (false, "Importul SPV n-a rulat după sfârșitul lunii."),
        };
        return new ReconciliationControlDto(ReconciliationControl.EFactura, passed, true, detail);
    }

    /// <summary>
    /// Numerarul din raportul MF, declarat de PFA, lângă suma rapoartelor Z. Informativ: nu blochează luna,
    /// fiindcă doar PFA-ul îl poate corecta.
    /// </summary>
    private static async Task<ReconciliationControlDto> WithFiscalMemoryAsync(
        IApplicationDbContext db, Guid pfaId, string period, DateOnly start, DateOnly end, ReconciliationControlDto control, CancellationToken cancellationToken)
    {
        decimal? declared = await db.CashRegisterMonths.AsNoTracking()
            .Where(m => m.PfaRegistrationId == pfaId && m.Period == period)
            .Select(m => (decimal?)m.Cash)
            .SingleOrDefaultAsync(cancellationToken);
        if (declared is not { } cash)
        {
            return control;
        }

        decimal z = await db.ZReports.AsNoTracking()
            .Where(r => r.PfaRegistrationId == pfaId && r.Date >= start && r.Date <= end)
            .SumAsync(r => r.TotalCash ?? r.Total, cancellationToken);
        return control with
        {
            Detail = cash == z
                ? $"{control.Detail} MF {Lei(cash)} = Z."
                : $"{control.Detail} MF {Lei(cash)}, Z {Lei(z)}: diferență {Lei(cash - z)}.",
        };
    }

    /// <summary>Casa de marcat: un Z pentru fiecare zi cu bonuri, iar bonurile dau totalul Z-ului (R12).</summary>
    private static async Task<ReconciliationControlDto> CashRegisterAsync(
        IApplicationDbContext db, Guid pfaId, DateOnly start, DateOnly end, List<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        CashRegisterState? cash = await db.CashRegisterStates.AsNoTracking().FirstOrDefaultAsync(c => c.PfaRegistrationId == pfaId, cancellationToken);
        if (cash is not { Status: CashRegisterStatus.Active, ActivationDate: { } activated } || activated > end)
        {
            // QA 13: venit cash fără casă de marcat activă și fără rapoarte Z nu trece.
            decimal cashIncome = await CashIncomeAsync(db, pfaId, start, entries, cancellationToken);
            if (cashIncome <= 0)
            {
                return new ReconciliationControlDto(ReconciliationControl.CashRegister, true, false, "Fără casă de marcat și fără venit cash în lună.");
            }

            bool hasZ = await db.ZReports.AnyAsync(z => z.PfaRegistrationId == pfaId && z.Date >= start && z.Date <= end, cancellationToken);
            return hasZ
                ? new ReconciliationControlDto(ReconciliationControl.CashRegister, true, true, "Rapoarte Z încărcate.")
                : new ReconciliationControlDto(ReconciliationControl.CashRegister, false, true, $"Venit cash {Lei(cashIncome)} fără rapoarte Z.");
        }

        var receiptDays = await db.FiscalReceipts.AsNoTracking()
            .Where(r => r.PfaRegistrationId == pfaId && r.Date >= start && r.Date <= end)
            .Select(r => new { r.Date, Serial = r.RegisterSerial }).Distinct().ToListAsync(cancellationToken);
        var zDays = await db.ZReports.AsNoTracking()
            .Where(z => z.PfaRegistrationId == pfaId && z.Date >= start && z.Date <= end)
            .Select(z => new { z.Date, Serial = z.RegisterSerial }).Distinct().ToListAsync(cancellationToken);
        var missing = receiptDays.Where(r => !zDays.Any(z => z.Date == r.Date &&
            (z.Serial == r.Serial || z.Serial == null && receiptDays.Count(day => day.Date == r.Date) == 1))).ToList();
        int mismatched = entries.Count(e => e.Source == LedgerSource.CashZ && e.ReconciliationStatus == ReconciliationStatus.NeedsReview);

        if (missing.Count > 0)
        {
            return new ReconciliationControlDto(ReconciliationControl.CashRegister, false, true,
                $"Lipsește raportul Z pentru {string.Join(", ", missing.Select(d => $"{d.Date:dd.MM} ({d.Serial})"))}.");
        }

        return mismatched > 0
            ? new ReconciliationControlDto(ReconciliationControl.CashRegister, false, true, $"{mismatched} rapoarte Z nu corespund bonurilor.")
            : new ReconciliationControlDto(ReconciliationControl.CashRegister, true, true, $"{zDays.Count} rapoarte Z.");
    }

    /// <summary>Venitul cash al lunii, din date contabile: încasări cash în ledger sau numerarul din rapoartele platformelor.</summary>
    private static async Task<decimal> CashIncomeAsync(
        IApplicationDbContext db, Guid pfaId, DateOnly start, List<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        decimal ledger = entries.Where(e => e.PaymentMethod == PaymentMethod.Cash && e.Amount > 0 && e.StornoOfEntryId is null).Sum(e => e.Amount);
        string period = start.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        decimal reports = (await db.DocumentExtractions.AsNoTracking()
            .Where(e => e.IsCurrent && e.PlatformDocument.PfaRegistrationId == pfaId && e.PlatformDocument.Period == period &&
                        e.PlatformDocument.DeletedAtUtc == null && e.PlatformDocument.DocumentType == PlatformDocumentType.PlatformReport)
            .Select(e => e.CashAmount)
            .ToListAsync(cancellationToken)).Sum(amount => amount ?? 0);
        return Math.Max(ledger, reports);
    }

    /// <summary>
    /// Raportul fiscal și factura de comision ale platformei: doar la dosar. Venitul e suma intrată în bancă,
    /// deci lipsa lor nu mai blochează luna; controlul spune doar ce e încărcat.
    /// </summary>
    private static async Task<ReconciliationControlDto> PlatformDocumentsAsync(
        IApplicationDbContext db, Guid pfaId, string period, Platform platform, List<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        ReconciliationControl control = platform == Platform.Bolt ? ReconciliationControl.BoltDocuments : ReconciliationControl.UberDocuments;
        LedgerSource source = platform == Platform.Bolt ? LedgerSource.Bolt : LedgerSource.Uber;
        PfaPlatformProvider provider = platform == Platform.Bolt ? PfaPlatformProvider.Bolt : PfaPlatformProvider.Uber;
        var documents = await db.PlatformDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfaId && d.Platform == platform && d.Period == period && d.DeletedAtUtc == null)
            .Select(d => new { d.DocumentType, d.Status })
            .ToListAsync(cancellationToken);

        bool used = entries.Any(e => e.Source == source) || documents.Count > 0 ||
                    await db.PfaPlatformAccounts.AnyAsync(a => a.PfaRegistrationId == pfaId && a.Provider == provider && a.IsSelectedByUser, cancellationToken);
        if (!used)
        {
            return new ReconciliationControlDto(control, true, false, "Fără activitate pe platformă.");
        }

        bool Confirmed(PlatformDocumentType type) => documents.Any(d => d.DocumentType == type && d.Status is PlatformDocumentStatus.Confirmed or PlatformDocumentStatus.Locked);
        List<string> present = [];
        if (Confirmed(PlatformDocumentType.PlatformReport))
        {
            present.Add("raportul fiscal");
        }

        if (Confirmed(PlatformDocumentType.CommissionInvoice))
        {
            present.Add("factura de comision");
        }

        return new ReconciliationControlDto(control, true, true, present.Count == 0
            ? "Venitul e suma intrată în bancă; raportul și factura de comision nu sunt la dosar."
            : $"Venitul e suma intrată în bancă; la dosar: {string.Join(" și ", present)}.");
    }

    /// <summary>
    /// Încasările de la platforme intră ca venit direct din bancă. Rămân de rezolvat doar payout-urile
    /// vechi, încă „de reconciliat”, pe care importul nu le-a putut converti (rând blocat).
    /// </summary>
    private static ReconciliationControlDto UnreconciledPayouts(List<LedgerEntry> entries)
    {
        List<LedgerEntry> open = [.. entries.Where(e => e.TransactionType == LedgerTransactionType.PlatformSettlement)];
        if (open.Count > 0)
        {
            return new ReconciliationControlDto(
                ReconciliationControl.UnreconciledPayouts, false, true, $"{open.Count} payout-uri nereconciliate ({Lei(open.Sum(e => e.Amount))}).");
        }

        bool any = entries.Any(e => e.Source is LedgerSource.Bolt or LedgerSource.Uber && e.BankTransactionId != null);
        return any
            ? new ReconciliationControlDto(ReconciliationControl.UnreconciledPayouts, true, true, "Încasările de la platforme sunt în registre, din bancă.")
            : new ReconciliationControlDto(ReconciliationControl.UnreconciledPayouts, true, false, "Fără încasări de la platforme în lună.");
    }

    /// <summary>Tranzacțiile fără document sau de verificat, plus propunerile de asociere fără răspuns.</summary>
    private static async Task<ReconciliationControlDto> OpenTransactionsAsync(
        IApplicationDbContext db, Guid pfaId, DateOnly start, DateOnly end, List<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        // Stornarea poartă starea originalului (pentru REF), dar nu e o tranzacție de lucrat.
        List<LedgerEntry> own = [.. entries.Where(e => e.StornoOfEntryId is null)];
        int unmatched = own.Count(e => e.ReconciliationStatus == ReconciliationStatus.Unmatched);
        int review = own.Count(e => e.ReconciliationStatus == ReconciliationStatus.NeedsReview);
        int proposals = await db.LedgerMatchProposals.AsNoTracking()
            .Where(p => p.PfaRegistrationId == pfaId && p.Accepted == null)
            .Join(db.BankTransactions, p => p.BankTransactionId, t => t.Id, (p, t) => t.BookingDate ?? t.ValueDate)
            .CountAsync(date => date >= start && date <= end, cancellationToken);

        List<string> parts = [];
        if (unmatched > 0)
        {
            parts.Add($"{unmatched} fără document");
        }

        if (review > 0)
        {
            parts.Add($"{review} de verificat");
        }

        if (proposals > 0)
        {
            parts.Add($"{proposals} asocieri de confirmat");
        }

        return parts.Count == 0
            ? new ReconciliationControlDto(ReconciliationControl.OpenTransactions, true, true, "Nicio tranzacție deschisă.")
            : new ReconciliationControlDto(ReconciliationControl.OpenTransactions, false, true, string.Join(", ", parts) + ".");
    }

    /// <summary>R24/R25: cash-ul raportat de platforme = suma rapoartelor Z din lună. Nu se adună.</summary>
    private static async Task<ReconciliationControlDto> PlatformCashAsync(
        IApplicationDbContext db, Guid pfaId, string period, DateOnly start, DateOnly end, CancellationToken cancellationToken)
    {
        List<decimal?> reported = await db.DocumentExtractions.AsNoTracking()
            .Where(e => e.IsCurrent && e.PlatformDocument.PfaRegistrationId == pfaId && e.PlatformDocument.Period == period &&
                        e.PlatformDocument.DeletedAtUtc == null && e.PlatformDocument.DocumentType == PlatformDocumentType.PlatformReport &&
                        (e.PlatformDocument.Status == PlatformDocumentStatus.Confirmed || e.PlatformDocument.Status == PlatformDocumentStatus.Locked))
            .Select(e => e.CashAmount)
            .ToListAsync(cancellationToken);
        decimal cash = reported.Sum(amount => amount ?? 0);
        decimal z = await db.ZReports.AsNoTracking()
            .Where(r => r.PfaRegistrationId == pfaId && r.Date >= start && r.Date <= end)
            .SumAsync(r => r.Total, cancellationToken);

        if (cash == 0 && z == 0)
        {
            return new ReconciliationControlDto(ReconciliationControl.PlatformCashVsZ, true, false, "Fără încasări numerar.");
        }

        decimal difference = cash - z;
        return difference == 0
            ? new ReconciliationControlDto(ReconciliationControl.PlatformCashVsZ, true, true, $"Cash raportat {Lei(cash)} = Z {Lei(z)}.")
            : new ReconciliationControlDto(ReconciliationControl.PlatformCashVsZ, false, true, $"Cash raportat {Lei(cash)}, Z {Lei(z)}: diferență {Lei(difference)}.");
    }

    /// <summary>
    /// §7: încasările minus plățile din coloana bancă a RJIP = variația contului conectat în lună (suma
    /// tranzacțiilor lui). Doar în lei.
    /// </summary>
    private static async Task<ReconciliationControlDto> BankBalanceAsync(
        IApplicationDbContext db, Guid pfaId, Guid userId, DateOnly start, DateOnly end, List<LedgerEntry> entries, AccountingOptions options, CancellationToken cancellationToken)
    {
        // Aceleași tranzacții pe care le importă ledger-ul (QA 3).
        IQueryable<BankTransaction> transactions = await Ledger.PfaBankTransactions.QueryAsync(db, pfaId, userId, cancellationToken);
        decimal account = await transactions
            .Where(t => t.Currency == "RON" && (t.BookingDate ?? t.ValueDate) >= start && (t.BookingDate ?? t.ValueDate) <= end)
            .SumAsync(t => t.Amount, cancellationToken);

        RjipView rjip = GetRjipQueryHandler.Build(
            pfaId, start, end,
            entries.Where(e => e.Currency == "RON").Select(e => new RegisterEntry(e, e.Amount, e.DeductibleAmount, null)),
            options.ManualChannelMapping);
        decimal register = rjip.MonthTotals.Sum(t => t.BankIn - t.BankOut);
        decimal difference = account - register;
        return difference == 0
            ? new ReconciliationControlDto(ReconciliationControl.BankBalance, true, true, $"Variația contului {Lei(account)} = RJIP bancă.")
            : new ReconciliationControlDto(ReconciliationControl.BankBalance, false, true, $"Contul {Lei(account)}, RJIP bancă {Lei(register)}: diferență {Lei(difference)}.");
    }

    /// <summary>Payout-urile lunii, cu descompunerea lor (R21) sau fără (R22, R23).</summary>
    private static List<PayoutReconciliationDto> Payouts(List<LedgerEntry> entries) =>
        [.. entries
            .Where(e => e.Source is LedgerSource.Bolt or LedgerSource.Uber && e.BankTransactionId != null)
            .GroupBy(e => e.BankTransactionId!.Value)
            .Select(group =>
            {
                LedgerEntry first = group.OrderByDescending(e => e.Amount).First();
                decimal payout = group.Sum(e => e.Amount);
                if (first.TransactionType == LedgerTransactionType.PlatformSettlement)
                {
                    return new PayoutReconciliationDto(group.Key, first.Date, first.Source, payout, null, null, null, first.ReconciliationStatus);
                }

                decimal gross = group.Where(e => e.TransactionType == LedgerTransactionType.Income).Sum(e => e.Amount);
                decimal commission = group.Where(e => e.TransactionType == LedgerTransactionType.Expense).Sum(e => -e.Amount);
                return new PayoutReconciliationDto(group.Key, first.Date, first.Source, payout, gross, commission, payout - (gross - commission), first.ReconciliationStatus);
            })
            .OrderBy(p => p.Date)];
}
