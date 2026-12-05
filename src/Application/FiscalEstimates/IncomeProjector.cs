using System.Globalization;

namespace Application.FiscalEstimates;

/// <summary>Venitul și cheltuielile unei luni din anul fiscal, din evidența PFA-ului.</summary>
/// <param name="Income">Brut: ce a plătit pasagerul, înainte de comision.</param>
/// <param name="Expenses">Cheltuielile deductibile, cu tot cu comisionul platformelor.</param>
/// <param name="PlatformCommission">Comisionul platformelor: baza TVA-ului intracomunitar estimat.</param>
/// <param name="BoltCommission">Partea Bolt din comision: baza impozitului pe veniturile nerezidenților.</param>
public sealed record MonthFigures(int Month, decimal Income, decimal Expenses, decimal PlatformCommission = 0, decimal BoltCommission = 0);

/// <summary>
/// Snapshotul financiar pe care rulează motorul (spec §4.1). Venitul vine din evidența lunară a
/// PFA-ului (<c>PfaMonthlyIncome</c>: Bolt din API și Uber din CSV), adus la brut, cu comisionul
/// platformelor la cheltuieli (<see cref="PlatformFees"/>); restul, din cele deductibile cu document.
/// Tranzacțiile bancare nu intră ca venit.
/// </summary>
/// <param name="RequiredFrom">De când trebuie să avem date: 1 ianuarie sau data înființării, dacă e mai târziu.</param>
/// <param name="CoveredFrom">De când avem date în RIDElance; <c>null</c> = deloc.</param>
public sealed record FinancialSnapshot(
    Guid Id,
    DateOnly AsOf,
    int TaxYear,
    DateOnly RequiredFrom,
    DateOnly? CoveredFrom,
    IReadOnlyList<MonthFigures> Months,
    decimal RecordedTaxPayments,
    decimal VatRate = TaxEngine2026.DefaultVatRate,
    decimal RecordedVatPayments = 0)
{
    public decimal GrossIncomeYtd => Months.Where(m => m.Month <= AsOf.Month).Sum(m => m.Income);
    public decimal PlatformCommissionYtd => Months.Where(m => m.Month <= AsOf.Month).Sum(m => m.PlatformCommission);
    public decimal BoltCommissionYtd => Months.Where(m => m.Month <= AsOf.Month).Sum(m => m.BoltCommission);
    /// <summary>Cheltuielile anului, niciodată negative: netul realizat nu poate depăși venitul (QA 12).</summary>
    public decimal DeductibleExpensesYtd => Months.Where(m => m.Month <= AsOf.Month).Sum(m => Math.Max(0, m.Expenses));
}

/// <summary>
/// Netul anual estimat (spec §4.3), fără anualizare ×12 și fără proratarea plafoanelor.
/// </summary>
/// <remarks>
/// Evidența e lunară (Uber livrează doar totaluri pe lună), deci săptămânile reprezentative sunt
/// zilele din ultimele luni complete cu activitate, până la 8 săptămâni: media săptămânală = netul
/// lor ÷ zile × 7. Sub 4 săptămâni complete intră și luna curentă, până azi: estimăm de la prima
/// săptămână de încasări, ca PFA-ul nou să știe din primele zile cât pune deoparte.
/// <para>
/// O perioadă fără date la începutul anului (PFA intrat mai târziu în RIDElance) nu oprește estimarea
/// și nu primește venituri inventate: intră doar ce a trecut contabilul la „Perioada dinainte de
/// RIDElance”. Extrapolată din câteva săptămâni, dădea un an de zece ori mai mare decât încasările
/// reale. Proiecția spune doar ce perioadă lipsește, pentru contabil.
/// </para>
/// </remarks>
public static class IncomeProjector
{
    public const int MinRepresentativeDays = 7;
    public const int PreferredRepresentativeDays = 28;
    public const int MaxRepresentativeDays = 56;

    public static IncomeProjection Project(FinancialSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var yearEnd = new DateOnly(snapshot.TaxYear, 12, 31);
        decimal weeksRemaining = Math.Max(0, yearEnd.DayNumber - snapshot.AsOf.DayNumber) / 7m;
        decimal netRealized = snapshot.GrossIncomeYtd - snapshot.DeductibleExpensesYtd;

        if (snapshot.CoveredFrom is not DateOnly coveredFrom)
        {
            return Unavailable(TaxReasons.CoverageGap, [Interval(snapshot.RequiredFrom, snapshot.AsOf)], netRealized, weeksRemaining);
        }

        // Lipsa datelor nu înseamnă venit zero: perioada neacoperită se estimează mai jos, din media
        // săptămânilor pe care le avem.
        string? uncoveredPeriod = null;
        decimal uncoveredWeeks = 0;
        if (coveredFrom > snapshot.RequiredFrom)
        {
            uncoveredPeriod = Interval(snapshot.RequiredFrom, coveredFrom.AddDays(-1));
            uncoveredWeeks = (coveredFrom.DayNumber - snapshot.RequiredFrom.DayNumber) / 7m;
        }

        var sample = new Sample();
        for (int month = snapshot.AsOf.Month - 1; month >= 1 && sample.Days < MaxRepresentativeDays; month--)
        {
            if (!AddMonth(snapshot, coveredFrom, month, sample))
            {
                break;
            }
        }

        // Lunile complete sunt mai sigure (Uber vine pe lună, la final): luna curentă intră doar cât
        // PFA-ul n-are încă o lună întreagă în urmă, și atunci doar zilele trecute din ea.
        if (sample.Days < PreferredRepresentativeDays)
        {
            AddMonth(snapshot, coveredFrom, snapshot.AsOf.Month, sample);
        }

        int representativeDays = sample.Days;

        if (representativeDays < MinRepresentativeDays)
        {
            return Unavailable(TaxReasons.ShortHistory, ["o săptămână de activitate"], netRealized, weeksRemaining);
        }

        decimal weeklyAverage = sample.Net / representativeDays * 7m;
        decimal netAnnual = netRealized + weeklyAverage * weeksRemaining;
        decimal commissionAnnual = snapshot.PlatformCommissionYtd + sample.Commission / representativeDays * 7m * weeksRemaining;
        decimal boltCommissionAnnual = snapshot.BoltCommissionYtd + sample.BoltCommission / representativeDays * 7m * weeksRemaining;
        decimal grossAnnual = snapshot.GrossIncomeYtd + sample.Gross / representativeDays * 7m * weeksRemaining;

        return new IncomeProjection(
            Math.Round(netAnnual, 2, MidpointRounding.AwayFromZero),
            null,
            [],
            Math.Round(netRealized, 2, MidpointRounding.AwayFromZero),
            Math.Round(weeklyAverage, 2, MidpointRounding.AwayFromZero),
            Math.Round(representativeDays / 7m, 1, MidpointRounding.AwayFromZero),
            Math.Round(weeksRemaining, 1, MidpointRounding.AwayFromZero),
            uncoveredPeriod,
            Math.Round(uncoveredWeeks, 1, MidpointRounding.AwayFromZero),
            Math.Round(commissionAnnual, 2, MidpointRounding.AwayFromZero),
            Math.Round(grossAnnual, 2, MidpointRounding.AwayFromZero),
            Math.Round(boltCommissionAnnual, 2, MidpointRounding.AwayFromZero));
    }

    /// <summary>Zilele reprezentative și ce s-a încasat în ele.</summary>
    private sealed class Sample
    {
        public decimal Net { get; set; }
        public decimal Gross { get; set; }
        public decimal Commission { get; set; }
        public decimal BoltCommission { get; set; }
        public int Days { get; set; }
    }

    /// <summary>Adaugă luna la media săptămânală; <c>false</c> când e dinainte de acoperire.</summary>
    private static bool AddMonth(FinancialSnapshot snapshot, DateOnly coveredFrom, int month, Sample sample)
    {
        var monthStart = new DateOnly(snapshot.TaxYear, month, 1);
        DateOnly monthEnd = month == snapshot.AsOf.Month ? snapshot.AsOf : monthStart.AddMonths(1).AddDays(-1);
        DateOnly from = monthStart > coveredFrom ? monthStart : coveredFrom;
        if (from > monthEnd)
        {
            return false;
        }

        MonthFigures? figures = snapshot.Months.FirstOrDefault(m => m.Month == month);
        // O lună fără nicio încasare nu e o lună de activitate (concediu, pauză).
        if (figures is null || figures.Income <= 0)
        {
            return true;
        }

        sample.Net += figures.Income - figures.Expenses;
        sample.Gross += figures.Income;
        sample.Commission += figures.PlatformCommission;
        sample.BoltCommission += figures.BoltCommission;
        sample.Days += monthEnd.DayNumber - from.DayNumber + 1;
        return true;
    }

    private static IncomeProjection Unavailable(string reason, IReadOnlyList<string> missing, decimal netRealized, decimal weeksRemaining) =>
        new(null, reason, missing, Math.Round(netRealized, 2), null, 0, Math.Round(weeksRemaining, 1));

    private static string Interval(DateOnly from, DateOnly to) =>
        $"{from.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)} – {to.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)}";
}
