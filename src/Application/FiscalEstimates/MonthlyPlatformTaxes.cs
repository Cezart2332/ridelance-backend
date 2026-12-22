using System.Globalization;
using System.Text.Json.Serialization;
using Application.Abstractions.Data;
using Application.Accounting.Declarations;
using Application.Accounting.Documents;
using Application.Accounting.Months;
using Application.Accounting.Pfas;
using Application.Accounting.Tax;
using Domain.Accounting;
using Domain.Taxes;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.FiscalEstimates;

/// <summary>De unde vine suma unei taxe lunare.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<MonthlyTaxSource>))]
public enum MonthlyTaxSource
{
    /// <summary>Nimic pe lună: nici comision, nici declarație.</summary>
    None = 0,

    /// <summary>Comisionul din curse, înmulțit cu cota. Luna curentă e mereu așa.</summary>
    Estimate = 1,

    /// <summary>Calculul lunii din rapoartele și facturile de comision confirmate; declarația nu e generată încă.</summary>
    Report = 2,

    /// <summary>Suma din declarația lunii (D301, D100) sau din obligația trecută de contabil.</summary>
    Declaration = 3,
}

/// <param name="State">Starea declarației, doar la <see cref="MonthlyTaxSource.Declaration"/>.</param>
public sealed record MonthlyTaxAmount(decimal? Amount, MonthlyTaxSource Source, ClientDeclarationState? State = null)
{
    public static readonly MonthlyTaxAmount Nothing = new(null, MonthlyTaxSource.None);

    [JsonIgnore]
    public bool IsReal => Source is MonthlyTaxSource.Report or MonthlyTaxSource.Declaration;
}

/// <summary>O lună din taxele lunare: TVA-ul pe comisioane (D301) și impozitul nerezidenților (D100).</summary>
public sealed record MonthlyTaxesRow(int Month, MonthlyTaxAmount Vat, MonthlyTaxAmount NonResidentTax);

/// <summary>Cumulatul unei taxe de la începutul anului și partea lui care e încă estimare.</summary>
public sealed record MonthlyTaxTotal(decimal Amount, decimal Estimated);

/// <summary>Taxele lunare ale anului, lunile în ordine, și cumulatul lor.</summary>
public sealed record MonthlyTaxesResponse(IReadOnlyList<MonthlyTaxesRow> Months, MonthlyTaxTotal Vat, MonthlyTaxTotal NonResidentTax);

/// <summary>
/// Taxele lunare ale PFA-ului: pe o lună încheiată suma reală (declarația, altfel rapoartele confirmate),
/// pe luna curentă și unde nu există încă nimic real, estimarea din comisioane.
/// </summary>
internal static class MonthlyPlatformTaxes
{
    /// <summary>Ce știm sigur despre o lună; <c>null</c> = nu există încă sumă reală.</summary>
    internal sealed record RealMonth(MonthlyTaxAmount? Vat, MonthlyTaxAmount? NonResidentTax);

    private static readonly RealMonth Unknown = new(null, null);

    /// <summary>Tabelul anului, din snapshotul rulării și din sumele reale de acum.</summary>
    public static async Task<MonthlyTaxesResponse> LoadAsync(
        IApplicationDbContext db, Guid pfaId, FinancialSnapshot snapshot, DateOnly today, CancellationToken cancellationToken) =>
        Build(snapshot, await RealAsync(db, pfaId, snapshot.TaxYear, today, cancellationToken), today);

    /// <summary>Alegerea dintre real și estimat, fără bază de date.</summary>
    internal static MonthlyTaxesResponse Build(FinancialSnapshot snapshot, IReadOnlyDictionary<int, RealMonth> real, DateOnly today)
    {
        int last = LastMonth(snapshot.TaxYear, today);
        var months = Enumerable.Range(1, last)
            .Select(month =>
            {
                MonthFigures? figures = snapshot.Months.FirstOrDefault(m => m.Month == month);
                // Luna în curs rămâne estimare, orice ar fi înregistrat pe ea.
                RealMonth known = IsPast(snapshot.TaxYear, month, today) ? real.GetValueOrDefault(month, Unknown) : Unknown;
                return new MonthlyTaxesRow(
                    month,
                    known.Vat ?? Estimate(figures?.PlatformCommission ?? 0, snapshot.VatRate),
                    known.NonResidentTax ?? Estimate(figures?.BoltCommission ?? 0, TaxEngine2026.NonResidentRate));
            })
            // Lunile de dinaintea primei activități nu apar; o lună goală între ele, da.
            .SkipWhile(row => row.Vat.Source == MonthlyTaxSource.None && row.NonResidentTax.Source == MonthlyTaxSource.None)
            .ToList();
        return new MonthlyTaxesResponse(months, Total(months, row => row.Vat), Total(months, row => row.NonResidentTax));
    }

    /// <summary>Cât diferă sumele reale de estimarea acelorași luni: corecția coloanelor și a rezervei.</summary>
    internal static (decimal Vat, decimal NonResidentTax) Correction(FinancialSnapshot snapshot, MonthlyTaxesResponse monthly)
    {
        decimal Difference(Func<MonthlyTaxesRow, MonthlyTaxAmount> tax, Func<MonthFigures, decimal> commission, decimal rate) =>
            monthly.Months.Where(row => tax(row).IsReal).Sum(row =>
                (tax(row).Amount ?? 0) -
                (Estimate(snapshot.Months.Where(m => m.Month == row.Month).Sum(commission), rate).Amount ?? 0));

        return (Difference(row => row.Vat, m => m.PlatformCommission, snapshot.VatRate),
            Difference(row => row.NonResidentTax, m => m.BoltCommission, TaxEngine2026.NonResidentRate));
    }

    /// <summary>Taxele lunare ale unui interval de luni din an.</summary>
    internal static decimal SumOf(MonthlyTaxesResponse monthly, int fromMonth, int toMonth) =>
        monthly.Months.Where(row => row.Month >= fromMonth && row.Month <= toMonth)
            .Sum(row => (row.Vat.Amount ?? 0) + (row.NonResidentTax.Amount ?? 0));

    /// <summary>Nicio sumă a intervalului nu mai e estimare (și există cel puțin una reală).</summary>
    internal static bool AllReal(MonthlyTaxesResponse monthly, int fromMonth, int toMonth)
    {
        List<MonthlyTaxAmount> amounts = [.. monthly.Months
            .Where(row => row.Month >= fromMonth && row.Month <= toMonth)
            .SelectMany(row => new[] { row.Vat, row.NonResidentTax })];
        return amounts.Exists(a => a.IsReal) && !amounts.Exists(a => a.Source == MonthlyTaxSource.Estimate);
    }

    internal static bool IsPast(int year, int month, DateOnly today) => year < today.Year || year == today.Year && month < today.Month;

    private static int LastMonth(int year, DateOnly today)
    {
        if (year == today.Year)
        {
            return today.Month;
        }

        return year < today.Year ? 12 : 0;
    }

    private static MonthlyTaxAmount Estimate(decimal commission, decimal rate) =>
        commission > 0 ? new MonthlyTaxAmount(TaxEngine2026.Round(commission * rate, 2), MonthlyTaxSource.Estimate) : MonthlyTaxAmount.Nothing;

    private static MonthlyTaxTotal Total(List<MonthlyTaxesRow> months, Func<MonthlyTaxesRow, MonthlyTaxAmount> tax) =>
        new(months.Sum(row => tax(row).Amount ?? 0), months.Where(row => !tax(row).IsReal).Sum(row => tax(row).Amount ?? 0));

    /// <summary>
    /// Sumele reale ale lunilor încheiate, în ordinea încrederii: versiunea curentă a declarației (aceeași ca în
    /// „Declarații”), obligația trecută de contabil, apoi calculul lunii din documentele ei confirmate.
    /// </summary>
    private static async Task<Dictionary<int, RealMonth>> RealAsync(
        IApplicationDbContext db, Guid pfaId, int year, DateOnly today, CancellationToken cancellationToken)
    {
        string prefix = $"{year:D4}-";
        var declared = await db.DeclarationVersions.AsNoTracking()
            .Where(v => v.Declaration.PfaRegistrationId == pfaId && v.Declaration.Period.StartsWith(prefix) &&
                        (v.Declaration.Type == DeclarationType.D301 || v.Declaration.Type == DeclarationType.D100) &&
                        v.VersionNo == v.Declaration.Versions.Max(other => other.VersionNo) &&
                        v.Status != DeclarationStatus.Draft)
            .Select(v => new { v.Declaration.Type, v.Declaration.Period, v.Amount, v.Status, v.ReceiptDocumentId })
            .ToListAsync(cancellationToken);
        List<TaxObligation> obligations = await db.TaxObligations.AsNoTracking()
            .Where(o => o.PfaRegistrationId == pfaId && o.PeriodYear == year &&
                        (o.Type == TaxObligationType.TvaIntracomunitar || o.Type == TaxObligationType.TaxaNerezident))
            .ToListAsync(cancellationToken);

        MonthlyTaxAmount? Declared(int month, DeclarationType type, TaxObligationType obligation)
        {
            if (declared.Find(d => d.Type == type && d.Period == Period(year, month)) is { } version)
            {
                return new MonthlyTaxAmount(
                    version.Amount, MonthlyTaxSource.Declaration, GetClientDeclarationsQueryHandler.StateOf(version.Status, version.ReceiptDocumentId));
            }

            List<TaxObligation> entered = [.. obligations.Where(o => o.Type == obligation && o.PeriodMonth == month)];
            if (entered.Count == 0)
            {
                return null;
            }

            ClientDeclarationState state = entered.Exists(o => o.Status == TaxObligationStatus.InPregatire)
                ? ClientDeclarationState.InPreparation
                : ClientDeclarationState.Submitted;
            return new MonthlyTaxAmount(entered.Sum(o => o.AmountDue), MonthlyTaxSource.Declaration, state);
        }

        var real = Enumerable.Range(1, 12)
            .Where(month => IsPast(year, month, today))
            .ToDictionary(month => month, month => new RealMonth(
                Declared(month, DeclarationType.D301, TaxObligationType.TvaIntracomunitar),
                Declared(month, DeclarationType.D100, TaxObligationType.TaxaNerezident)));

        await FromReportsAsync(db, pfaId, year, real, cancellationToken);
        return real;
    }

    /// <summary>
    /// Lunile fără declarație, dar cu toate documentele confirmate: același calcul ca previzualizarea contabilului.
    /// O lună incompletă sau blocată de o regulă neconfirmată rămâne estimare.
    /// </summary>
    private static async Task FromReportsAsync(
        IApplicationDbContext db, Guid pfaId, int year, Dictionary<int, RealMonth> real, CancellationToken cancellationToken)
    {
        string prefix = $"{year:D4}-";
        List<string> reported = await db.PlatformDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfaId && d.Period.StartsWith(prefix) && d.DocumentType == PlatformDocumentType.PlatformReport &&
                        (d.Status == PlatformDocumentStatus.Confirmed || d.Status == PlatformDocumentStatus.Locked))
            .Select(d => d.Period)
            .Distinct()
            .ToListAsync(cancellationToken);
        List<int> open = [.. real
            .Where(pair => (pair.Value.Vat is null || pair.Value.NonResidentTax is null) && reported.Contains(Period(year, pair.Key)))
            .Select(pair => pair.Key)];
        if (open.Count == 0)
        {
            return;
        }

        var row = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == pfaId)
            .Select(p => new { p.LegalName, p.HolderName, p.FullName, p.Cui, p.User.FirstName, p.User.LastName })
            .SingleAsync(cancellationToken);
        var pfa = new ScopePfa(pfaId, PfaNames.Of(row.LegalName, row.HolderName, row.FullName, row.FirstName, row.LastName), row.Cui ?? string.Empty);
        TaxRuleSet rules = await TaxRuleSet.LoadAsync(db, cancellationToken);

        foreach (int month in open)
        {
            string period = Period(year, month);
            var settings = TaxEngineSettings.ForPeriod(rules, period);
            MonthData data = await MonthData.LoadAsync(db, period, [pfaId], cancellationToken);
            if (!PreCheck.Evaluate(pfa, data, settings).IsReady)
            {
                continue;
            }

            PfaTaxInput input = data.TaxInput(pfaId, settings);
            Accounting.Tax.TaxResult result = MonthlyTaxEngine.Calculate(input);
            DeclarationCalculation d100 = result.Declarations[DeclarationType.D100];
            // Deciziile pe nerezidenți se fac la procesarea lunii: o factură fără decizie ar da un impozit prea mic.
            bool decided = input.Invoices.All(invoice => input.NonResident?.Any(line => line.SourceDocumentId == invoice.DocumentId) == true);
            real[month] = new RealMonth(
                real[month].Vat ?? new MonthlyTaxAmount(result.Declarations[DeclarationType.D301].Total, MonthlyTaxSource.Report),
                real[month].NonResidentTax ?? (decided && !d100.IsBlocked ? new MonthlyTaxAmount(d100.Total, MonthlyTaxSource.Report) : null));
        }
    }

    private static string Period(int year, int month) => string.Create(CultureInfo.InvariantCulture, $"{year:D4}-{month:D2}");
}
