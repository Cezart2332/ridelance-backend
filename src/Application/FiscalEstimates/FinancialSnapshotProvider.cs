using Application.Abstractions.Data;
using Application.Accounting.FiscalRegister;
using Application.Accounting.Ledger;
using Domain.Accounting;
using Application.FiscalProfiles;
using Domain.FiscalEstimates;
using Domain.FiscalProfiles;
using Domain.PfaRegistrations;
using Domain.Taxes;
using Microsoft.EntityFrameworkCore;

namespace Application.FiscalEstimates;

public interface IFinancialSnapshotProvider
{
    Task<FinancialSnapshot> GetAsync(PfaRegistration pfa, PfaTaxProfile profile, DateOnly asOf, CancellationToken cancellationToken);
}

/// <summary>
/// Snapshotul financiar al anului, din sursa unică de venit a PFA-ului: evidența lunară
/// (<c>PfaMonthlyIncome</c>), cu toate lunile, procesate de contabil sau nu. Cheltuielile sunt cele
/// deductibile confirmate — aceleași pe care le folosește și dashboardul.
/// </summary>
internal sealed class FinancialSnapshotProvider(IApplicationDbContext context) : IFinancialSnapshotProvider
{
    private static readonly TaxObligationType[] AnnualTaxTypes =
        [TaxObligationType.Cas, TaxObligationType.Cass, TaxObligationType.ImpozitVenit];

    public async Task<FinancialSnapshot> GetAsync(
        PfaRegistration pfa,
        PfaTaxProfile profile,
        DateOnly asOf,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pfa);
        ArgumentNullException.ThrowIfNull(profile);

        int year = profile.TaxYear;
        var yearStart = new DateOnly(year, 1, 1);
        var yearEnd = new DateOnly(year, 12, 31);
        DateOnly effectiveAsOf = asOf > yearEnd ? yearEnd : asOf;

        List<PfaMonthlyIncome> incomes = await context.PfaMonthlyIncomes
            .AsNoTracking()
            .Where(i => i.PfaRegistrationId == pfa.Id && i.Year == year)
            .ToListAsync(cancellationToken);

        List<LedgerEntry> paidExpenses = await context.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfa.Id && e.Date >= yearStart && e.Date <= effectiveAsOf &&
                e.TransactionType == LedgerTransactionType.Expense && e.Category != LedgerSupport.PlatformCommissionCategory)
            .ToListAsync(cancellationToken);
        // Comisionul platformelor e estimat mai jos, din curse. Other expenses use the same
        // justified, actually paid deductible portion as REF, never the uploaded invoice total.
        ILookup<int, LedgerEntry> protocol = paidExpenses.Where(e => e.DeductibilityType == DeductibilityType.AnnualLimit).ToLookup(e => e.Date.Month);
        var expenses = paidExpenses.Where(e => e.DeductibilityType != DeductibilityType.AnnualLimit).GroupBy(e => e.Date.Month)
            .Select(g => new { Month = g.Key, Amount = g.Sum(e => LedgerSupport.RefDeductible(e) ?? 0m) }).ToList();
        var depreciation = await context.DepreciationLines.AsNoTracking()
            .Where(l => l.PfaRegistrationId == pfa.Id && l.Year == year && l.Month <= effectiveAsOf.Month)
            .GroupBy(l => l.Month).Select(g => new { Month = g.Key, Amount = g.Sum(l => l.DeductibleAmount) }).ToListAsync(cancellationToken);

        Dictionary<int, PfaPriorPeriodMonth> prior = await context.PfaPriorPeriodMonths
            .AsNoTracking()
            .Where(m => m.PfaRegistrationId == pfa.Id && m.Year == year)
            .ToDictionaryAsync(m => m.Month, cancellationToken);

        Dictionary<int, PlatformMonthFees> fees = await PlatformFees.MonthlyAsync(context, pfa.Id, pfa.UserId, year, incomes, cancellationToken);
        var platformMonths = Enumerable.Range(1, 12)
            .Select(month => new MonthFigures(
                month,
                // O singură înregistrare pe lună: venitul din platforme sau, dacă contabilul a trecut altfel
                // împărțirea cash/card, totalul acela — niciodată amândouă. Brut: Uber primește comisionul înapoi.
                incomes.Where(i => i.Month == month).Sum(i => i.ComputeVenitTotal()) + fees[month].UberFees,
                expenses.Where(e => e.Month == month).Sum(e => e.Amount) + depreciation.Where(e => e.Month == month).Sum(e => e.Amount) + fees[month].Fees,
                fees[month].VatBase,
                fees[month].BoltFees))
            .ToList();

        // Luna trecută de contabil pentru perioada de dinainte de RIDElance e totalul ei: înlocuiește
        // ce avem din platforme, nu se adună peste. TVA-ul acelor luni l-a declarat contabilul de
        // atunci: baza TVA-ului estimat rămâne doar ce s-a încasat prin RIDElance.
        var months = platformMonths
            .Select(m => prior.TryGetValue(m.Month, out PfaPriorPeriodMonth? p) ? new MonthFigures(m.Month, p.Income, p.Expenses, m.PlatformCommission, m.BoltCommission) : m)
            .ToList();

        // Protocolul: cel mult 2% din baza de până acum; lunile trecute de mână îl au deja în totalul lor.
        List<decimal> protocolMonths = [.. months.Select(m => prior.ContainsKey(m.Month) ? 0 : protocol[m.Month].Sum(e => LedgerSupport.RefDeductible(e) ?? 0m))];
        IReadOnlyList<decimal> deductibleProtocol = ProtocolLimit.Split(
            protocolMonths, ProtocolLimit.Allowed(months.Sum(m => m.Income), months.Sum(m => m.Expenses), protocolMonths.Sum()));
        months = [.. months.Select((m, i) => m with { Expenses = m.Expenses + deductibleProtocol[i] })];

        decimal recordedPayments = await AnnualTaxPaymentsAsync(context, pfa.Id, year, cancellationToken);

        decimal recordedVat = await context.TaxObligations
            .AsNoTracking()
            .Where(o => o.PfaRegistrationId == pfa.Id
                && o.PeriodYear == year
                && o.Status == TaxObligationStatus.Platita
                && o.Type == TaxObligationType.TvaIntracomunitar)
            .SumAsync(o => o.AmountDue, cancellationToken);

        // Cota din tabelul de cote (21 = 21%), valabilă la data calculului.
        decimal? vatPercent = await context.VatRates.AsNoTracking()
            .Where(r => r.ValidFrom <= effectiveAsOf && (r.ValidTo == null || r.ValidTo >= effectiveAsOf))
            .OrderByDescending(r => r.ValidFrom)
            .Select(r => (decimal?)r.Rate)
            .FirstOrDefaultAsync(cancellationToken);
        decimal vatRate = vatPercent is decimal percent ? percent / 100m : TaxEngine2026.DefaultVatRate;

        DateOnly? accessOn = AccessOn(pfa, profile);
        DateOnly requiredFrom = RequiredFrom(pfa, profile, accessOn);

        // De când avem date: accesul în RIDElance sau prima lună cu încasări, oricare e mai devreme.
        int? firstMonthWithData = platformMonths.Where(m => m.Income > 0).Select(m => (int?)m.Month).FirstOrDefault();
        DateOnly? coveredFrom = (accessOn, firstMonthWithData) switch
        {
            (DateOnly acc, int m) => Min(acc, new DateOnly(year, m, 1)),
            (DateOnly acc, null) => acc,
            (null, int m) => new DateOnly(year, m, 1),
            _ => null,
        };
        if (coveredFrom < yearStart)
        {
            coveredFrom = yearStart;
        }

        // Lunile trecute de contabil acoperă anul înapoi, cât sunt una după alta: o lună sărită
        // rămâne neacoperită și se estimează din medie.
        if (coveredFrom is null && prior.Count > 0)
        {
            coveredFrom = new DateOnly(year, prior.Keys.Max(), 1).AddMonths(1);
        }

        if (coveredFrom is DateOnly c)
        {
            if (c.Day > 1 && prior.ContainsKey(c.Month))
            {
                c = new DateOnly(year, c.Month, 1);
            }

            while (c > requiredFrom && c.Month > 1 && c.Day == 1 && prior.ContainsKey(c.Month - 1))
            {
                c = c.AddMonths(-1);
            }

            coveredFrom = c;
        }

        return new FinancialSnapshot(Guid.NewGuid(), effectiveAsOf, year, requiredFrom, coveredFrom, months, recordedPayments, vatRate, recordedVat);
    }

    /// <summary>CAS, CASS și impozitul anului, plătite și înregistrate de contabil.</summary>
    internal static Task<decimal> AnnualTaxPaymentsAsync(IApplicationDbContext context, Guid pfaId, int year, CancellationToken cancellationToken) =>
        context.TaxObligations
            .AsNoTracking()
            .Where(o => o.PfaRegistrationId == pfaId
                && o.PeriodYear == year
                && o.Status == TaxObligationStatus.Platita
                && AnnualTaxTypes.Contains(o.Type))
            .SumAsync(o => o.AmountDue, cancellationToken);

    /// <summary>Ziua în care PFA-ul a intrat în RIDElance (după ora României); <c>null</c> = necunoscută.</summary>
    internal static DateOnly? AccessOn(PfaRegistration pfa, PfaTaxProfile profile)
    {
        DateTime? accessUtc = profile.AccessGrantedAtUtc ?? pfa.OnboardingCompletedAtUtc;
        return accessUtc is DateTime at ? DateOnly.FromDateTime(FiscalProfileService.ToRomania(at)) : null;
    }

    /// <summary>
    /// De când trebuie acoperit anul: 1 ianuarie sau înființarea, dacă e mai târziu. Un PFA
    /// înființat prin noi, fără dată cunoscută, n-are activitate înainte de acces.
    /// </summary>
    internal static DateOnly RequiredFrom(PfaRegistration pfa, PfaTaxProfile profile, DateOnly? accessOn)
    {
        var yearStart = new DateOnly(profile.TaxYear, 1, 1);
        if (profile.PfaRegisteredOn is DateOnly registered && registered > yearStart)
        {
            return registered;
        }

        if (profile.PfaRegisteredOn is null && pfa.PfaSource != PfaSource.Existing && accessOn is DateOnly a && a > yearStart)
        {
            return a;
        }

        return yearStart;
    }

    private static DateOnly Min(DateOnly a, DateOnly b) => a < b ? a : b;
}
