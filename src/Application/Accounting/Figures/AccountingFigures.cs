using System.Globalization;
using Application.Abstractions.Data;
using Application.Accounting.Documents;
using Application.Accounting.FiscalRegister;
using Application.Accounting.Ledger;
using Application.Accounting.Registers;
using Application.FiscalEstimates;
using Domain.Accounting;
using Domain.FiscalEstimates;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Figures;

/// <summary>O lună contabilă a unui PFA. <c>null</c> = nicio dată contabilă, niciodată 0 inventat.</summary>
public sealed record AccountingMonthFigures(int Month, decimal? Income, decimal Expenses);

/// <summary>Anul contabil al unui PFA, la zi: fără proiecție și fără date din API-ul platformelor.</summary>
public sealed record AccountingYearFigures(IReadOnlyList<AccountingMonthFigures> Months)
{
    public static readonly AccountingYearFigures Empty = new([]);

    public decimal? GrossIncome => Months.Any(m => m.Income is not null) ? Months.Sum(m => m.Income ?? 0) : null;
    public decimal Expenses => Months.Sum(m => m.Expenses);

    /// <summary>Netul nu coboară sub zero, ca în D212: o pierdere nu dă taxe negative.</summary>
    public decimal? NetIncome => GrossIncome is { } gross ? Math.Max(0, gross - Expenses) : null;
}

/// <summary>
/// Cifrele contabile din fișele contabilului și adminului. Sursele sunt doar cele contabile:
/// <list type="bullet">
/// <item>rapoartele platformelor încărcate și confirmate: venitul brut al lunii, fără rambursări;</item>
/// <item>facturile de comision confirmate: comisionul, cheltuială deductibilă;</item>
/// <item>registrele: rapoartele Z, încasările din alte surse, cheltuielile justificate și amortizarea;</item>
/// <item>lunile de dinainte de RIDElance, trecute de contabil: înlocuiesc luna întreagă.</item>
/// </list>
/// Încasările citite din API (Bolt) și din CSV (Uber) nu intră: ele sunt estimarea clientului.
/// </summary>
/// <remarks>
/// Venitul platformei vine din raport, nu din payout: numerarul e deja în brutul raportului (Z-ul adaugă
/// doar ce trece de el), iar înregistrările din ledger legate de raport nu se mai adună o dată.
/// </remarks>
internal static class AccountingFigures
{
    private sealed record DocumentRow(
        Guid PfaId, int MonthNo, Platform Platform, PlatformDocumentType Type, decimal? Amount, decimal? Commission, decimal? Cash,
        string Currency, string OtherAmountsJson, DateOnly Date);

    public static async Task<AccountingYearFigures> LoadAsync(IApplicationDbContext db, Guid pfaId, int year, CancellationToken cancellationToken) =>
        (await LoadAsync(db, [pfaId], year, cancellationToken))[pfaId];

    /// <summary>Doar ce e înregistrat în RIDElance, fără lunile trecute de mână pentru perioada dinainte.</summary>
    public static async Task<AccountingYearFigures> LoadRecordedAsync(IApplicationDbContext db, Guid pfaId, int year, CancellationToken cancellationToken) =>
        (await LoadAsync(db, [pfaId], year, cancellationToken, withPrior: false))[pfaId];

    public static async Task<Dictionary<Guid, AccountingYearFigures>> LoadAsync(
        IApplicationDbContext db, IReadOnlyCollection<Guid> ids, int year, CancellationToken cancellationToken, bool withPrior = true)
    {
        Guid[] pfaIds = [.. ids.Distinct()];
        var start = new DateOnly(year, 1, 1);
        var end = new DateOnly(year, 12, 31);
        List<ExchangeRate> rates = await db.ExchangeRates.AsNoTracking()
            .Where(r => r.Date >= start.AddDays(-15) && r.Date <= end)
            .ToListAsync(cancellationToken);
        ILookup<Guid, DocumentRow> documents = (await DocumentsAsync(db, pfaIds, year, cancellationToken)).ToLookup(d => d.PfaId);
        ILookup<Guid, LedgerEntry> entries = (await db.LedgerEntries.AsNoTracking()
                .Where(e => pfaIds.Contains(e.PfaRegistrationId) && e.Date >= start && e.Date <= end && !e.ClosedPeriodFlag && e.Amount != 0)
                .ToListAsync(cancellationToken))
            .ToLookup(e => e.PfaRegistrationId);
        ILookup<Guid, DepreciationLine> depreciation = (await db.DepreciationLines.AsNoTracking()
                .Where(l => pfaIds.Contains(l.PfaRegistrationId) && l.Year == year)
                .ToListAsync(cancellationToken))
            .ToLookup(l => l.PfaRegistrationId);
        ILookup<Guid, PfaPriorPeriodMonth> prior = (await db.PfaPriorPeriodMonths.AsNoTracking()
                .Where(m => withPrior && pfaIds.Contains(m.PfaRegistrationId) && m.Year == year)
                .ToListAsync(cancellationToken))
            .ToLookup(m => m.PfaRegistrationId);

        int currentMonth = CurrentMonth(year);
        return pfaIds.ToDictionary(id => id, id => Build(
            [.. documents[id]],
            [.. entries[id].Select(e => RegisterData.Convert(e, rates))],
            // Amortizarea e calculată pe tot anul; se deduce doar până la luna curentă.
            [.. depreciation[id].Where(l => l.Month <= currentMonth)],
            prior[id].ToDictionary(m => m.Month),
            rates));
    }

    /// <summary>CAS, CASS și impozitul pe netul contabil de până acum; motorul e același, fără proiecție.</summary>
    public static TaxResult Taxes(decimal netIncome, ProfileFlags flags, decimal recordedPayments, TaxYearParameters? parameters) =>
        new TaxEngine2026().Calculate(
            new TaxInput(new IncomeProjection(netIncome, null, [], netIncome, null, 0, 0), flags, recordedPayments, null, 1),
            parameters);

    private static AccountingYearFigures Build(
        IReadOnlyList<DocumentRow> documents,
        IReadOnlyList<RegisterEntry> entries,
        IReadOnlyList<DepreciationLine> depreciation,
        Dictionary<int, PfaPriorPeriodMonth> prior,
        IReadOnlyList<ExchangeRate> rates)
    {
        List<(AccountingMonthFigures Figures, decimal Protocol)> months = [.. Enumerable.Range(1, 12).Select(month => prior.TryGetValue(month, out PfaPriorPeriodMonth? entered)
            ? (new AccountingMonthFigures(month, entered.Income, entered.Expenses), 0m)
            : Month(month, documents, entries, depreciation, rates))];

        // Protocolul se deduce în limita a 2% din baza anului, nu a lunii.
        IReadOnlyList<decimal> protocol = ProtocolLimit.Split(
            [.. months.Select(m => m.Protocol)],
            ProtocolLimit.Allowed(months.Sum(m => m.Figures.Income ?? 0), months.Sum(m => m.Figures.Expenses), months.Sum(m => m.Protocol)));
        return new([.. months.Select((m, i) => m.Figures with { Expenses = m.Figures.Expenses + protocol[i] })]);
    }

    /// <summary>Luna fără protocol, plus protocolul ei înainte de plafon.</summary>
    private static (AccountingMonthFigures Figures, decimal Protocol) Month(
        int month, IReadOnlyList<DocumentRow> documents, IReadOnlyList<RegisterEntry> entries, IReadOnlyList<DepreciationLine> depreciation, IReadOnlyList<ExchangeRate> rates)
    {
        var reports = documents.Where(d => d.MonthNo == month && d.Type == PlatformDocumentType.PlatformReport && d.Amount is not null).ToList();
        var invoices = documents.Where(d => d.MonthNo == month && d.Type == PlatformDocumentType.CommissionInvoice && d.Commission is not null).ToList();
        var registers = entries.Where(e => e.Entry.Date.Month == month && e.Entry.PlatformDocumentId is null).ToList();

        // Un raport fără numerarul citit are numerarul undeva în brut: Z-ul nu se mai adaugă peste el.
        decimal platform = reports.Sum(r => Lei(r, r.Amount!.Value - Refunds(r), rates));
        decimal cashInReports = reports.Sum(r => Lei(r, r.Cash ?? r.Amount!.Value, rates));
        decimal z = registers.Where(e => e.Entry.Source == LedgerSource.CashZ).Sum(e => e.TaxableLei);
        var other = registers
            .Where(e => e.TaxableLei != 0 && e.Entry.Source != LedgerSource.CashZ && !CoveredByReport(e.Entry, documents))
            .ToList();
        bool hasIncome = reports.Count > 0 || z != 0 || other.Count > 0;

        decimal commission = invoices.Sum(i => Lei(i, Math.Abs(i.Commission!.Value), rates));
        var justified = registers
            .Where(e => e.Entry.IsCashMovement && e.Entry.TransactionType == LedgerTransactionType.Expense &&
                        e.Entry.ReconciliationStatus is ReconciliationStatus.Matched or ReconciliationStatus.Partial &&
                        // Comisionul lunii vine din factură; unul trecut de mână contează doar fără ea.
                        (e.Entry.Category != LedgerSupport.PlatformCommissionCategory || invoices.Count == 0))
            .ToList();
        decimal protocol = justified.Where(e => e.Entry.DeductibilityType == DeductibilityType.AnnualLimit).Sum(e => e.DeductibleLei ?? 0);
        decimal expenses = justified.Sum(e => e.DeductibleLei ?? 0) - protocol;

        return (new AccountingMonthFigures(
            month,
            hasIncome ? platform + Math.Max(0, z - cashInReports) + other.Sum(e => e.TaxableLei) : null,
            commission + expenses + depreciation.Where(l => l.Month == month).Sum(l => l.DeductibleAmount)), protocol);
    }

    /// <summary>Banii unei platforme al cărei raport (din luna încasării sau cea dinainte) e deja în venit.</summary>
    private static bool CoveredByReport(LedgerEntry entry, IReadOnlyList<DocumentRow> documents)
    {
        Platform? platform = entry.Source switch
        {
            LedgerSource.Bolt => Platform.Bolt,
            LedgerSource.Uber => Platform.Uber,
            _ => null,
        };
        return platform is { } known && documents.Any(d =>
            d.Type == PlatformDocumentType.PlatformReport && d.Platform == known && (d.MonthNo == entry.Date.Month || d.MonthNo == entry.Date.Month - 1));
    }

    private static decimal Refunds(DocumentRow report) =>
        Math.Abs(AccountingJson.Deserialize<List<Contracts.OtherAmount>>(report.OtherAmountsJson, [])
            .FirstOrDefault(a => a.Label.Equals(ReportComponents.CustomerRefunds, StringComparison.OrdinalIgnoreCase))?.Amount ?? 0);

    /// <summary>Suma în lei, la cursul BNR dinaintea documentului; fără curs, suma nu se poate folosi.</summary>
    private static decimal Lei(DocumentRow document, decimal amount, IReadOnlyList<ExchangeRate> rates)
    {
        if (string.Equals(document.Currency, "RON", StringComparison.OrdinalIgnoreCase))
        {
            return amount;
        }

        ExchangeRate? rate = rates
            .Where(r => string.Equals(r.Currency, document.Currency, StringComparison.OrdinalIgnoreCase) && r.Date < document.Date)
            .MaxBy(r => r.Date);
        return rate is null ? 0 : LedgerInvariants.Round(amount * rate.Rate);
    }

    private static async Task<List<DocumentRow>> DocumentsAsync(
        IApplicationDbContext db, Guid[] pfaIds, int year, CancellationToken cancellationToken)
    {
        string prefix = $"{year:D4}-";
        var rows = await db.DocumentExtractions.AsNoTracking()
            .Where(e => e.IsCurrent && pfaIds.Contains(e.PlatformDocument.PfaRegistrationId) && e.PlatformDocument.DeletedAtUtc == null &&
                        e.PlatformDocument.Platform != null && e.PlatformDocument.Period.StartsWith(prefix) &&
                        (e.PlatformDocument.DocumentType == PlatformDocumentType.PlatformReport ||
                         e.PlatformDocument.DocumentType == PlatformDocumentType.CommissionInvoice) &&
                        (e.PlatformDocument.Status == PlatformDocumentStatus.Confirmed || e.PlatformDocument.Status == PlatformDocumentStatus.Locked))
            .Select(e => new
            {
                e.PlatformDocument.PfaRegistrationId,
                e.PlatformDocument.Period,
                e.PlatformDocument.Platform,
                e.PlatformDocument.DocumentType,
                e.Amount,
                e.CommissionAmount,
                e.CashAmount,
                e.Currency,
                e.OtherAmountsJson,
                Date = e.TaxPointDate ?? e.InvoiceDate ?? e.PeriodTo,
            })
            .ToListAsync(cancellationToken);
        return [.. rows.Select(r =>
        {
            var month = DateOnly.ParseExact($"{r.Period}-01", "yyyy-MM-dd", CultureInfo.InvariantCulture);
            return new DocumentRow(
                r.PfaRegistrationId, month.Month, r.Platform!.Value, r.DocumentType, r.Amount, r.CommissionAmount, r.CashAmount,
                string.IsNullOrWhiteSpace(r.Currency) ? "RON" : r.Currency, r.OtherAmountsJson, r.Date ?? month.AddMonths(1).AddDays(-1));
        })];
    }

    private static int CurrentMonth(int year)
    {
        DateTime today = AccountingPeriod.ToRomania(DateTime.UtcNow);
        if (today.Year == year)
        {
            return today.Month;
        }

        return today.Year > year ? 12 : 0;
    }
}
