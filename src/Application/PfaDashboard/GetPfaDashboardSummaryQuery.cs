using System.Globalization;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.FiscalEstimates;
using Application.FiscalProfiles;
using Application.PfaRegistrations;
using Domain.Bolt;
using Domain.Documents;
using Domain.Expenses;
using Domain.FiscalEstimates;
using Domain.FiscalProfiles;
using Domain.PfaRegistrations;
using Domain.Uber;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.PfaDashboard;

/* ── Contract de răspuns ──────────────────────────────────────────────────── */

public sealed record PfaDashboardPeriodResponse(DateOnly From, DateOnly To, string Granularity);

/// <summary><c>Previous</c> e null când nu există date în perioada de comparație — UI-ul nu afișează delta.</summary>
public sealed record PfaDashboardMetric(decimal Value, decimal? Previous);

public sealed record PfaPlatformAmounts(decimal Bolt, decimal Uber);

public sealed record PfaDashboardFeeMetric(decimal Value, decimal? Previous, PfaPlatformAmounts ByPlatform);

public sealed record PfaDashboardKpisResponse(
    PfaDashboardMetric NetEarnings,
    PfaDashboardFeeMetric PlatformFees,
    PfaDashboardMetric OnlineHours,
    PfaDashboardMetric RideKm,
    PfaDashboardMetric NetPerHour,
    PfaDashboardMetric NetPerKm);

public sealed record PfaTaxComponentResponse(
    string Key,
    string Label,
    decimal Amount,
    decimal? Rate,
    decimal? Basis,
    string? Note);

public sealed record PfaFiscalMonthReferenceResponse(string Month, decimal Total);

public sealed record PfaTaxReserveResponse(
    string Scope,
    decimal Total,
    List<PfaTaxComponentResponse> Components,
    PfaFiscalMonthReferenceResponse FiscalMonth);

/// <param name="ExpensesAwaitingReview">
/// Cât din cheltuielile perioadei a intrat în calcul, dar are documentul încă neverificat de
/// RIDElance. Zero înseamnă că totul e validat. Cifra există ca profitul să nu pară mai sigur
/// decât e: suma contează deja, dar nu a trecut încă pe la un om.
/// </param>
/// <param name="EstimatedTaxes">Toate taxele perioadei: <paramref name="AnnualTaxes"/> + <paramref name="MonthlyTaxes"/>.</param>
/// <param name="AnnualTaxes">CAS, CASS și impozitul pe venit: partea perioadei, mereu estimare.</param>
/// <param name="MonthlyTaxes">TVA pe comision și impozitul nerezidenților.</param>
/// <param name="MonthlyTaxesReal">Sumele lunare vin toate din declarații sau rapoarte, nu din estimare.</param>
public sealed record PfaRealProfitResponse(
    decimal NetEarnings,
    decimal DeductibleExpenses,
    decimal EstimatedTaxes,
    decimal Value,
    decimal? RetentionRatio,
    decimal ExpensesAwaitingReview,
    decimal? AnnualTaxes = null,
    decimal? MonthlyTaxes = null,
    bool MonthlyTaxesReal = false);

public sealed record PfaPlatformSplitResponse(
    string Platform,
    decimal Net,
    decimal Fees,
    decimal Cash,
    decimal Card,
    int Rides);

public sealed record PfaNetEarningsPointResponse(
    string Bucket,
    string Label,
    decimal Bolt,
    decimal Uber,
    decimal Total,
    int Rides);

public sealed record PfaFeesAndTaxesPointResponse(
    string Bucket,
    string Label,
    decimal BoltFee,
    decimal UberFee,
    decimal? VatIntracom,
    decimal? BoltNonResident);

/// <summary>
/// Un bucket din seria financiară. Cheltuielile și taxele nu au dată proprie, deci se
/// repartizează proporțional cu încasările — repartizarea se face aici, o singură dată, și
/// se trimite gata calculată. Frontendul nu are voie să o refacă: dacă regula se schimbă,
/// un grafic care și-o deduce singur ar diverge tăcut de linia de profit de lângă el.
/// </summary>
public sealed record PfaRealProfitPointResponse(
    string Bucket,
    string Label,
    decimal NetEarnings,
    decimal DeductibleExpenses,
    decimal EstimatedTaxes,
    decimal Value,
    decimal? AnnualTaxes = null,
    decimal? MonthlyTaxes = null,
    bool MonthlyTaxesReal = false);

public sealed record PfaDashboardSeriesResponse(
    List<PfaNetEarningsPointResponse> NetEarnings,
    List<PfaFeesAndTaxesPointResponse> FeesAndTaxes,
    List<PfaRealProfitPointResponse> RealProfit);

/// <remarks>
/// <c>OnboardingPending</c>: contul de flotă a fost configurat în onboarding, dar platforma nu
/// l-a activat încă. Dashboardul arată atunci un card informativ, nu un CTA de conectare — cine
/// tocmai a completat pasul nu trebuie trimis să-l facă din nou (spec fix-uri §12).
/// </remarks>
/// <para>
/// <c>Used</c>: PFA-ul lucrează pe platformă (a ales-o la ARR &amp; Cont Flotă sau are deja date
/// de la ea). Pentru o platformă nefolosită dashboardul nu spune „neconectat”.
/// </para>
public sealed record PfaBoltSourceResponse(
    bool Configured,
    bool Connected,
    DateTime? LastSyncAt,
    string? ErrorMessage,
    bool OnboardingPending = false,
    bool Used = true);

public sealed record PfaUberSourceResponse(
    bool Connected,
    DateOnly? LastReportAt,
    string? DetectedRange,
    bool OnboardingPending = false,
    bool Used = true);

public sealed record PfaDashboardSourcesResponse(PfaBoltSourceResponse Bolt, PfaUberSourceResponse Uber);

/// <remarks>
/// <c>UberIsMonthlyAggregate</c> semnalează UI-ului că Uber livrează doar totaluri lunare;
/// în serii ele apar împărțite proporțional pe bucket-uri, nu măsurate zilnic.
/// </remarks>
public sealed record PfaDashboardSummaryResponse(
    PfaDashboardPeriodResponse Period,
    PfaDashboardKpisResponse Kpis,
    PfaTaxReserveResponse? TaxReserve,
    PfaRealProfitResponse? RealProfit,
    List<PfaPlatformSplitResponse> PlatformSplit,
    PfaDashboardSeriesResponse Series,
    PfaDashboardSourcesResponse Sources,
    bool UberIsMonthlyAggregate,
    PfaTaxProfileGateResponse TaxProfile);

/// <summary>
/// Poarta estimărilor de taxe: cât timp profilul fiscal al anului nu e confirmat de PFA, nu
/// pleacă din backend nicio estimare — nici rezerva, nici profitul după taxe, nici taxele din
/// grafice. Nu e o ascundere în UI: cifrele pur și simplu nu sunt în răspuns.
/// </summary>
public sealed record PfaTaxProfileGateResponse(int TaxYear, string Status, bool EstimatesLocked);

/* ── Query ────────────────────────────────────────────────────────────────── */

public sealed record GetPfaDashboardSummaryQuery(
    DateOnly From,
    DateOnly To,
    string? Platform,
    string? Payment) : IQuery<PfaDashboardSummaryResponse>;

internal sealed class GetPfaDashboardSummaryQueryHandler(
    IApplicationDbContext context,
    IUserContext userContext,
    IOptions<FiscalPolicyOptions> fiscalOptions,
    FiscalEstimates.TaxYearParametersProvider taxParameters)
    : IQueryHandler<GetPfaDashboardSummaryQuery, PfaDashboardSummaryResponse>
{
    /// <summary>
    /// Granularitatea graficelor după lungimea perioadei: o săptămână pe zile (Lun–Dum), până la
    /// două luni pe săptămâni, peste pe luni (Ian–Dec). Cu o bară pe zi, o lună dădea 31 de bare
    /// subțiri, ilizibile pe telefon.
    /// </summary>
    private const int MaxDaysForDailyBuckets = 7;
    private const int MaxDaysForWeeklyBuckets = 62;

    private static readonly string[] WeekdayLabels = ["Lun", "Mar", "Mie", "Joi", "Vin", "Sâm", "Dum"];
    private static readonly string[] MonthLabels = ["Ian", "Feb", "Mar", "Apr", "Mai", "Iun", "Iul", "Aug", "Sep", "Oct", "Noi", "Dec"];
    private static readonly string[] ShortMonths = ["ian", "feb", "mar", "apr", "mai", "iun", "iul", "aug", "sep", "oct", "noi", "dec"];

    internal static string GranularityFor(int dayCount) => dayCount switch
    {
        <= MaxDaysForDailyBuckets => "day",
        <= MaxDaysForWeeklyBuckets => "week",
        _ => "month",
    };

    /// <summary>Săptămânile calendaristice (luni–duminică) atinse de interval, tăiate la margini.</summary>
    internal static List<PfaDashboardPeriod> WeekBuckets(PfaDashboardPeriod period)
    {
        var buckets = new List<PfaDashboardPeriod>();
        DateOnly cursor = period.From;
        while (cursor <= period.To)
        {
            int daysToSunday = (7 - (int)cursor.DayOfWeek) % 7;
            DateOnly end = cursor.AddDays(daysToSunday);
            buckets.Add(new PfaDashboardPeriod(cursor, end > period.To ? period.To : end));
            cursor = end.AddDays(1);
        }

        return buckets;
    }

    /// <summary>Eticheta de pe axă: „Lun”, „1–7 sep” / „29 sep–5 oct”, „Ian”.</summary>
    internal static string BucketLabel(string granularity, PfaDashboardPeriod bucket) => granularity switch
    {
        "day" => WeekdayLabels[((int)bucket.From.DayOfWeek + 6) % 7],
        "week" => bucket.From.Month == bucket.To.Month
            ? $"{bucket.From.Day.ToString(CultureInfo.InvariantCulture)}–{bucket.To.Day.ToString(CultureInfo.InvariantCulture)} {ShortMonths[bucket.To.Month - 1]}"
            : $"{bucket.From.Day.ToString(CultureInfo.InvariantCulture)} {ShortMonths[bucket.From.Month - 1]}–{bucket.To.Day.ToString(CultureInfo.InvariantCulture)} {ShortMonths[bucket.To.Month - 1]}",
        _ => MonthLabels[bucket.From.Month - 1],
    };

    private readonly FiscalPolicyOptions _fiscal = fiscalOptions.Value;

    public async Task<Result<PfaDashboardSummaryResponse>> Handle(
        GetPfaDashboardSummaryQuery query,
        CancellationToken cancellationToken)
    {
        if (query.To < query.From)
        {
            return Result.Failure<PfaDashboardSummaryResponse>(
                Error.Problem("PfaDashboard.InvalidRange", "Sfârșitul perioadei nu poate fi înaintea începutului."));
        }

        string platform = NormalizePlatform(query.Platform);
        string payment = NormalizePayment(query.Payment);
        var period = new PfaDashboardPeriod(query.From, query.To);
        Guid userId = userContext.UserId;
        TimeZoneInfo timeZone = PfaDashboardPeriod.RomaniaTimeZone();

        PfaRegistration? pfa = await context.PfaRegistrations
            .AsNoTracking()
            .Where(p => p.UserId == userId)
            .OrderByDescending(p => p.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        BoltIntegration? integration = await context.BoltIntegrations
            .AsNoTracking()
            .FirstOrDefaultAsync(bi => bi.UserId == userId, cancellationToken);

        // Ce s-a configurat în onboarding pentru fiecare platformă. Fără asta, dashboardul unui
        // cont proaspăt înrolat îi cerea utilizatorului să conecteze exact ce tocmai completase.
        List<PfaPlatformAccount> platformAccounts = pfa is null
            ? []
            : await context.PfaPlatformAccounts
                .AsNoTracking()
                .Where(a => a.PfaRegistrationId == pfa.Id && a.IsSelectedByUser)
                .ToListAsync(cancellationToken);

        bool BoltOnboarded() => IsAwaitingActivation(platformAccounts, PfaPlatformProvider.Bolt);
        bool UberOnboarded() => IsAwaitingActivation(platformAccounts, PfaPlatformProvider.Uber);
        bool BoltActive() => IsActive(platformAccounts, PfaPlatformProvider.Bolt);
        bool UberActive() => IsActive(platformAccounts, PfaPlatformProvider.Uber);
        bool Uses(PfaPlatformProvider provider) => platformAccounts.Count == 0 || platformAccounts.Exists(a =>
            a.Provider == provider && a.OnboardingStatus is not (PfaPlatformOnboardingStatus.NotStarted or PfaPlatformOnboardingStatus.Skipped));

        // Un singur tur la bază pentru ambele perioade: se citește intervalul lărgit,
        // apoi se filtrează în memorie pe perioada curentă și pe cea de comparație.
        PfaDashboardPeriod previousPeriod = period.Previous();
        (DateTime windowStartUtc, _) = previousPeriod.ToUtcBounds(timeZone);
        PfaDashboardPeriod fiscalMonth = period.FiscalMonth();
        DateOnly windowEnd = fiscalMonth.To > period.To ? fiscalMonth.To : period.To;
        (_, DateTime windowEndUtc) = new PfaDashboardPeriod(period.From, windowEnd).ToUtcBounds(timeZone);

        List<BoltOrder> boltOrders = platform == "uber"
            ? []
            : await context.BoltOrders
                .AsNoTracking()
                .Where(o => o.UserId == userId
                    && o.OrderStatus == "finished"
                    && o.OrderCreatedTime >= windowStartUtc
                    && o.OrderCreatedTime < windowEndUtc)
                .ToListAsync(cancellationToken);

        // Se citesc și cu filtrul Bolt: din ele vine starea sursei Uber, iar cu ele lipsă dashboardul
        // spunea „Uber neconectat” oricui filtra pe Bolt. Agregarea ține cont oricum de filtru.
        List<UberCsvImport> uberImports = pfa is null
            ? []
            : await context.UberCsvImports
                .AsNoTracking()
                .Where(i => i.PfaRegistrationId == pfa.Id)
                .ToListAsync(cancellationToken);

        // Confirmarea utilizatorului decide ce intră în calcul: cheltuiala are efect imediat,
        // cum cere spec-ul §7.2. Verificarea documentului de către admin rămâne un semnal
        // separat — se numără mai jos și se afișează ca „în verificare", ca userul să vadă și
        // efectul, și faptul că suma nu e încă validată.
        var confirmedExpenses = pfa is null
            ? []
            : await context.DeductibleExpenses
                .AsNoTracking()
                .Where(e => e.PfaRegistrationId == pfa.Id && e.Status == ExpenseStatus.Confirmed)
                .Join(
                    context.Documents.AsNoTracking(),
                    e => e.DocumentId,
                    d => d.Id,
                    (e, d) => new { e.Year, e.Month, e.AmountRon, DocumentStatus = d.Status })
                .ToListAsync(cancellationToken);

        List<(int Year, int Month, decimal Amount)> verifiedExpenses = confirmedExpenses
            .Select(e => (e.Year, e.Month, e.AmountRon ?? 0m))
            .ToList();

        int fiscalYear = period.To.Year;
        List<PfaMonthlyIncome> yearIncomes = pfa is null
            ? []
            : await context.PfaMonthlyIncomes
                .AsNoTracking()
                .Where(i => i.PfaRegistrationId == pfa.Id && i.Year == fiscalYear)
                .ToListAsync(cancellationToken);

        decimal annualIncome = yearIncomes.Sum(i => i.ComputePlatformIncome());
        decimal annualExpenses = verifiedExpenses.Where(e => e.Year == fiscalYear).Sum(e => e.Amount);
        PfaTaxCalculator.TaxResult annualTaxes = PfaTaxCalculator.Compute(annualIncome, annualExpenses, fiscalYear, taxParameters.For(fiscalYear));

        // Aceleași luni ca intervalul afișat, dar doar partea cu documentul încă neverificat.
        List<(int Year, int Month, decimal Amount)> awaitingReview = confirmedExpenses
            .Where(e => e.DocumentStatus != DocumentStatus.Verified)
            .Select(e => (e.Year, e.Month, e.AmountRon ?? 0m))
            .ToList();

        UberDays uberDays = UberDays.Empty;
        if (platform != "bolt" && pfa is not null && uberImports.Count > 0)
        {
            List<UberDays.Trip> uberTrips = await context.UberTrips
                .AsNoTracking()
                .Where(t => t.PfaRegistrationId == pfa.Id)
                .Select(t => new UberDays.Trip(t.TripUuid, t.RequestedAtUtc, t.DroppedOffAtUtc, t.DistanceKm, t.Status))
                .ToListAsync(cancellationToken);
            List<UberDays.Payment> uberPayments = await context.UberPayments
                .AsNoTracking()
                .Where(p => p.PfaRegistrationId == pfa.Id)
                .Select(p => new UberDays.Payment(p.UberCsvImportId, p.TripUuid, p.Description, p.ProcessedAtUtc, p.Earnings, p.CashCollected))
                .ToListAsync(cancellationToken);
            uberDays = UberDays.Build(uberImports, uberTrips, uberPayments, timeZone);
        }

        var aggregation = new AggregationContext(boltOrders, uberDays, verifiedExpenses, timeZone, platform, payment);
        var awaitingAggregation = new AggregationContext(boltOrders, uberDays, awaitingReview, timeZone, platform, payment);

        PeriodTotals current = Aggregate(aggregation, period);
        PeriodTotals previous = Aggregate(aggregation, previousPeriod);
        PeriodTotals fiscalMonthTotals = period.IsWholeCalendarMonth()
            ? current
            : Aggregate(aggregation, fiscalMonth);

        TaxReserveResult currentReserve = BuildReserve(current, annualIncome, annualTaxes);
        TaxReserveResult fiscalMonthReserve = period.IsWholeCalendarMonth()
            ? currentReserve
            : BuildReserve(fiscalMonthTotals, annualIncome, annualTaxes);

        string granularity = GranularityFor(period.DayCount);
        PfaDashboardSeriesResponse series = BuildSeries(aggregation, period, granularity, current, currentReserve);

        decimal realProfit = TaxReserveCalculator.RealProfit(
            current.Net,
            current.DeductibleExpenses,
            currentReserve.Total);

        PfaTaxProfileStatus profileStatus = pfa is null
            ? PfaTaxProfileStatus.NotStarted
            : await context.PfaTaxProfiles
                .AsNoTracking()
                .Where(p => p.PfaRegistrationId == pfa.Id && p.TaxYear == fiscalYear)
                .Select(p => (PfaTaxProfileStatus?)p.Status)
                .FirstOrDefaultAsync(cancellationToken) ?? PfaTaxProfileStatus.NotStarted;
        bool estimatesLocked = profileStatus != PfaTaxProfileStatus.Completed;

        PfaUberSourceResponse uberSource = BuildUberSource(uberImports);
        PfaDashboardSummaryResponse response = new(
            new PfaDashboardPeriodResponse(period.From, period.To, granularity),
            BuildKpis(current, previous),
            new PfaTaxReserveResponse(
                period.IsWholeCalendarMonth() ? "fiscalMonth" : "period",
                Round(currentReserve.Total),
                currentReserve.Components,
                new PfaFiscalMonthReferenceResponse(
                    $"{fiscalMonth.From.Year:D4}-{fiscalMonth.From.Month:D2}",
                    Round(fiscalMonthReserve.Total))),
            new PfaRealProfitResponse(
                Round(current.Net),
                Round(current.DeductibleExpenses),
                Round(currentReserve.Total),
                Round(realProfit),
                current.Net > 0 ? Math.Round(realProfit / current.Net, 4) : null,
                Round(Aggregate(awaitingAggregation, period).DeductibleExpenses)),
            BuildPlatformSplit(current, platform),
            series,
            new PfaDashboardSourcesResponse(
                new PfaBoltSourceResponse(
                    integration is not null || BoltActive(),
                    integration?.IsConnected ?? BoltActive(),
                    integration?.LastFetchedAtUtc,
                    integration?.ErrorMessage,
                    BoltOnboarded(),
                    integration is not null || Uses(PfaPlatformProvider.Bolt)),
                uberSource with
                {
                    // Uber vine lunar, prin raport: un cont de flotă activ e conectat și înainte de primul raport.
                    Connected = uberSource.Connected || UberActive(),
                    OnboardingPending = UberOnboarded(),
                    Used = uberSource.Connected || Uses(PfaPlatformProvider.Uber),
                }),
            uberDays.Days.Any(d => d.Key >= period.From && d.Key <= period.To && d.Value.Spread),
            new PfaTaxProfileGateResponse(fiscalYear, FiscalProfileService.StatusCode(profileStatus), estimatesLocked));

        if (estimatesLocked)
        {
            return WithoutEstimates(response);
        }

        // Profil confirmat: taxele vin din motorul de taxe estimate, nu din procente generice.
        DateOnly today = FiscalEstimates.EstimatedTaxesMapping.Today();
        EngineTaxes? taxes = await TaxesToDateAsync(pfa!.Id, fiscalYear, today, cancellationToken);
        return WithEngineTaxes(response, taxes, platform == "all" && payment == "all" && IsWholeMonths(period, today));
    }

    /// <summary>Taxele anului până azi: anualele și lunarele pe leu de net, plus tabelul lunilor.</summary>
    private sealed record EngineTaxes(decimal AnnualRate, decimal MonthlyRate, FiscalEstimates.MonthlyTaxesResponse? Monthly);

    /// <summary>Luni întregi din același an, sau până în ziua de azi: taxele lunare se citesc din luni, nu se alocă.</summary>
    internal static bool IsWholeMonths(PfaDashboardPeriod period, DateOnly today) =>
        period.From.Day == 1 && period.From.Year == period.To.Year &&
        (period.To >= today || period.To.Day == DateTime.DaysInMonth(period.To.Year, period.To.Month));

    /// <summary>
    /// Taxele la ce s-a încasat până azi (coloana „Până azi” din „Cât să pui deoparte”, doar componentele
    /// calculate). Fără rulare curentă: <c>null</c>.
    /// </summary>
    private async Task<EngineTaxes?> TaxesToDateAsync(Guid pfaId, int year, DateOnly today, CancellationToken cancellationToken)
    {
        FiscalEstimateRun? run = await context.FiscalEstimateRuns
            .AsNoTracking()
            .Where(r => r.PfaRegistrationId == pfaId && r.TaxYear == year)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenBy(r => r.Stale)
            .FirstOrDefaultAsync(cancellationToken);
        if (run is null || run.Stale)
        {
            return null;
        }

        string answers = await context.PfaTaxProfiles
            .AsNoTracking()
            .Where(p => p.PfaRegistrationId == pfaId && p.TaxYear == year)
            .Select(p => p.AnswersJson)
            .FirstAsync(cancellationToken);
        FiscalEstimates.MonthlyTaxesResponse? monthly = await FiscalEstimates.EstimatedTaxesMapping.MonthlyAsync(context, run, today, cancellationToken);
        FiscalEstimates.EstimatedTaxesColumnResponse? toDate = FiscalEstimates.EstimatedTaxesMapping.ToDate(run, answers, taxParameters.For(year), monthly);
        if (toDate is null || (toDate.Cas ?? toDate.Cass ?? toDate.IncomeTax) is null)
        {
            return null;
        }

        decimal annual = (toDate.Cas ?? 0) + (toDate.Cass ?? 0) + (toDate.IncomeTax ?? 0);
        decimal perMonth = (toDate.Vat ?? 0) + (toDate.NonResidentTax ?? 0);
        return toDate.Net > 0 ? new EngineTaxes(annual / toDate.Net, perMonth / toDate.Net, monthly) : new EngineTaxes(0, 0, monthly);
    }

    /// <summary>
    /// Profitul real al perioadei cu taxele motorului. Anualele se alocă proporțional cu profitul perioadei;
    /// lunarele sunt cele ale lunilor (<paramref name="wholeMonths"/>), aceleași ca în „Cât să pui deoparte”,
    /// și doar pe o bucată de lună sau pe o singură platformă se alocă și ele.
    /// Fără taxe (motor în calcul sau fără date): profitul după taxe nu se arată deloc.
    /// </summary>
    private static PfaDashboardSummaryResponse WithEngineTaxes(PfaDashboardSummaryResponse response, EngineTaxes? taxes, bool wholeMonths)
    {
        var fees = response.Series.FeesAndTaxes
            .Select(point => point with { VatIntracom = null, BoltNonResident = null })
            .ToList();

        if (taxes is null || response.RealProfit is null)
        {
            return response with
            {
                TaxReserve = null,
                RealProfit = null,
                Series = response.Series with { FeesAndTaxes = fees, RealProfit = [] },
            };
        }

        PfaRealProfitResponse profit = response.RealProfit;
        bool exact = wholeMonths && taxes.Monthly is not null;
        (decimal Amount, bool Real) MonthsOf(DateOnly from, DateOnly to) => (
            FiscalEstimates.MonthlyPlatformTaxes.SumOf(taxes.Monthly!, from.Month, to.Month),
            FiscalEstimates.MonthlyPlatformTaxes.AllReal(taxes.Monthly!, from.Month, to.Month));
        decimal Share(decimal rate, decimal net, decimal expenses) => Round(rate * Math.Max(0, net - expenses));

        decimal annual = Share(taxes.AnnualRate, profit.NetEarnings, profit.DeductibleExpenses);
        (decimal monthly, bool real) = exact
            ? MonthsOf(response.Period.From, response.Period.To)
            : (Share(taxes.MonthlyRate, profit.NetEarnings, profit.DeductibleExpenses), false);
        decimal value = profit.NetEarnings - profit.DeductibleExpenses - annual - monthly;

        PfaRealProfitPointResponse WithTaxes(PfaRealProfitPointResponse point)
        {
            decimal pointAnnual = Share(taxes.AnnualRate, point.NetEarnings, point.DeductibleExpenses);
            decimal pointMonthly = Share(taxes.MonthlyRate, point.NetEarnings, point.DeductibleExpenses);
            bool pointReal = false;
            if (exact && response.Period.Granularity == "month")
            {
                var month = DateOnly.ParseExact(point.Bucket, "yyyy-MM-dd", CultureInfo.InvariantCulture);
                (pointMonthly, pointReal) = MonthsOf(month, month);
            }
            else if (exact)
            {
                // Săptămânile lunii își împart suma ei după încasări.
                pointMonthly = profit.NetEarnings > 0 ? Round(monthly * point.NetEarnings / profit.NetEarnings) : 0;
            }

            return point with
            {
                EstimatedTaxes = pointAnnual + pointMonthly,
                Value = point.NetEarnings - point.DeductibleExpenses - pointAnnual - pointMonthly,
                AnnualTaxes = pointAnnual,
                MonthlyTaxes = pointMonthly,
                MonthlyTaxesReal = pointReal,
            };
        }

        return response with
        {
            TaxReserve = null,
            RealProfit = profit with
            {
                EstimatedTaxes = annual + monthly,
                AnnualTaxes = annual,
                MonthlyTaxes = monthly,
                MonthlyTaxesReal = real,
                Value = value,
                RetentionRatio = profit.NetEarnings > 0 ? Math.Round(value / profit.NetEarnings, 4) : null,
            },
            Series = response.Series with
            {
                FeesAndTaxes = fees,
                RealProfit = response.Series.RealProfit.Select(WithTaxes).ToList(),
            },
        };
    }

    /// <summary>Răspunsul fără nicio estimare de taxe. Comisioanele platformelor rămân: nu sunt taxe.</summary>
    private static PfaDashboardSummaryResponse WithoutEstimates(PfaDashboardSummaryResponse response) => response with
    {
        TaxReserve = null,
        RealProfit = null,
        Series = response.Series with
        {
            FeesAndTaxes = response.Series.FeesAndTaxes
                .Select(point => point with { VatIntracom = null, BoltNonResident = null })
                .ToList(),
            RealProfit = [],
        },
    };

    /* ── Agregare ─────────────────────────────────────────────────────────── */

    private sealed record AggregationContext(
        List<BoltOrder> BoltOrders,
        UberDays Uber,
        List<(int Year, int Month, decimal Amount)> VerifiedExpenses,
        TimeZoneInfo TimeZone,
        string Platform,
        string Payment);

    private sealed class PlatformTotals
    {
        public decimal Net { get; set; }
        public decimal Fees { get; set; }
        public decimal Cash { get; set; }
        public decimal Card { get; set; }
        public double Hours { get; set; }
        public double Km { get; set; }
        public int Rides { get; set; }
    }

    private sealed record PeriodTotals(
        PlatformTotals Bolt,
        PlatformTotals Uber,
        decimal DeductibleExpenses,
        bool HasAnyActivity)
    {
        public decimal Net => Bolt.Net + Uber.Net;
        public decimal Fees => Bolt.Fees + Uber.Fees;
        public double Hours => Bolt.Hours + Uber.Hours;
        public double Km => Bolt.Km + Uber.Km;
        public int Rides => Bolt.Rides + Uber.Rides;
    }

    private static PeriodTotals Aggregate(AggregationContext ctx, PfaDashboardPeriod period)
    {
        (DateTime startUtc, DateTime endUtc) = period.ToUtcBounds(ctx.TimeZone);

        var bolt = new PlatformTotals();
        var orders = ctx.BoltOrders
            .Where(o => o.OrderCreatedTime >= startUtc && o.OrderCreatedTime < endUtc)
            .Where(o => MatchesPayment(o, ctx.Payment))
            .ToList();

        // „Încasări nete” e după comision. Comisionul e cel real (V1) sau calculat la import (Fleet API 2.0
        // nu-l mai trimite pe cursă: 25% din brut fără bacșiș).
        foreach (BoltOrder order in orders)
        {
            decimal fee = order.Commission ?? BoltCommission.Of(order.RidePrice, order.Tip);
            bolt.Net += order.RidePrice - fee;
            bolt.Fees += fee;
            if (IsCash(order))
            {
                bolt.Cash += order.RidePrice;
            }

            bolt.Km += order.RideDistance / 1000.0;
            bolt.Hours += RideHours(order);
            bolt.Rides++;
        }

        // Numerarul rămâne întreg la șofer; tot comisionul se reține din ce ajunge în cont, ca la Uber.
        bolt.Card = ctx.Payment == "cash" ? 0m : Math.Max(0m, bolt.Net - bolt.Cash);

        PlatformTotals uber = UberTotals(ctx, period);

        decimal expenses = 0m;
        foreach (PfaDashboardPeriod.MonthSlice slice in period.SliceMonths())
        {
            expenses += slice.Weight * ctx.VerifiedExpenses
                .Where(e => e.Year == slice.Year && e.Month == slice.Month)
                .Sum(e => e.Amount);
        }

        bool hasActivity = orders.Count > 0 || uber.Net != 0m || uber.Rides > 0;

        return new PeriodTotals(bolt, uber, expenses, hasActivity);
    }

    /// <summary>
    /// Zilele Uber ale perioadei (vezi <see cref="UberDays"/>). Filtrul de plată se aplică pe ponderea
    /// numerarului în încasările perioadei: Uber nu spune care parte din comision e pe numerar.
    /// </summary>
    private static PlatformTotals UberTotals(AggregationContext ctx, PfaDashboardPeriod period)
    {
        var uber = new PlatformTotals();
        decimal net = 0m;
        decimal fees = 0m;
        decimal cash = 0m;
        double hours = 0;
        double km = 0;
        double rides = 0;
        for (DateOnly day = period.From; day <= period.To; day = day.AddDays(1))
        {
            if (ctx.Uber.Days.TryGetValue(day, out UberDays.Day? value))
            {
                net += value.Net;
                fees += value.Fees;
                cash += value.Cash;
                hours += value.Hours;
                km += value.Km;
                rides += value.Rides;
            }
        }

        decimal share = ctx.Payment switch
        {
            "cash" => net > 0 ? Math.Min(1m, cash / net) : 0m,
            "card" => net > 0 ? Math.Max(0m, net - cash) / net : 0m,
            _ => 1m
        };

        if (share <= 0m)
        {
            return uber;
        }

        uber.Net = share * net;
        uber.Fees = share * fees;
        uber.Cash = ctx.Payment == "card" ? 0m : cash;
        uber.Card = ctx.Payment == "cash" ? 0m : Math.Max(0m, net - cash);
        uber.Hours = (double)share * hours;
        uber.Km = (double)share * km;
        uber.Rides = (int)Math.Round((decimal)((double)share * rides), MidpointRounding.AwayFromZero);
        return uber;
    }

    /* ── Taxe ─────────────────────────────────────────────────────────────── */

    /// <summary>
    /// Rezerva fiscală a perioadei. Aritmetica trăiește în <see cref="TaxReserveCalculator"/>,
    /// unde poate fi testată fără bază de date; aici rămâne doar despachetarea totalurilor.
    /// </summary>
    private TaxReserveResult BuildReserve(
        PeriodTotals totals,
        decimal annualIncome,
        PfaTaxCalculator.TaxResult annualTaxes) =>
        TaxReserveCalculator.Compute(
            totals.Fees,
            totals.Bolt.Fees,
            totals.Net,
            annualIncome,
            annualTaxes,
            _fiscal);

    /* ── KPI ──────────────────────────────────────────────────────────────── */

    private static PfaDashboardKpisResponse BuildKpis(PeriodTotals current, PeriodTotals previous)
    {
        decimal? PreviousOf(Func<PeriodTotals, decimal> selector) =>
            previous.HasAnyActivity ? Round(selector(previous)) : null;

        decimal netPerHour = current.Hours > 0 ? current.Net / (decimal)current.Hours : 0m;
        decimal netPerKm = current.Km > 0 ? current.Net / (decimal)current.Km : 0m;
        decimal previousNetPerHour = previous.Hours > 0 ? previous.Net / (decimal)previous.Hours : 0m;
        decimal previousNetPerKm = previous.Km > 0 ? previous.Net / (decimal)previous.Km : 0m;

        return new PfaDashboardKpisResponse(
            new PfaDashboardMetric(Round(current.Net), PreviousOf(t => t.Net)),
            new PfaDashboardFeeMetric(
                Round(current.Fees),
                PreviousOf(t => t.Fees),
                new PfaPlatformAmounts(Round(current.Bolt.Fees), Round(current.Uber.Fees))),
            new PfaDashboardMetric(
                Math.Round((decimal)current.Hours, 1),
                previous.HasAnyActivity ? Math.Round((decimal)previous.Hours, 1) : null),
            new PfaDashboardMetric(
                Math.Round((decimal)current.Km, 1),
                previous.HasAnyActivity ? Math.Round((decimal)previous.Km, 1) : null),
            new PfaDashboardMetric(Round(netPerHour), previous.HasAnyActivity ? Round(previousNetPerHour) : null),
            new PfaDashboardMetric(Round(netPerKm), previous.HasAnyActivity ? Round(previousNetPerKm) : null));
    }

    private static List<PfaPlatformSplitResponse> BuildPlatformSplit(PeriodTotals totals, string platform)
    {
        List<PfaPlatformSplitResponse> split = [];

        if (platform != "uber")
        {
            split.Add(new PfaPlatformSplitResponse(
                "bolt",
                Round(totals.Bolt.Net),
                Round(totals.Bolt.Fees),
                Round(totals.Bolt.Cash),
                Round(totals.Bolt.Card),
                totals.Bolt.Rides));
        }

        if (platform != "bolt")
        {
            split.Add(new PfaPlatformSplitResponse(
                "uber",
                Round(totals.Uber.Net),
                Round(totals.Uber.Fees),
                Round(totals.Uber.Cash),
                Round(totals.Uber.Card),
                totals.Uber.Rides));
        }

        return split;
    }

    /* ── Serii ────────────────────────────────────────────────────────────── */

    private PfaDashboardSeriesResponse BuildSeries(
        AggregationContext ctx,
        PfaDashboardPeriod period,
        string granularity,
        PeriodTotals totals,
        TaxReserveResult reserve)
    {
        List<PfaDashboardPeriod> buckets = granularity switch
        {
            "day" => Enumerable.Range(0, period.DayCount)
                .Select(offset =>
                {
                    DateOnly day = period.From.AddDays(offset);
                    return new PfaDashboardPeriod(day, day);
                })
                .ToList(),
            "week" => WeekBuckets(period),
            _ => period.SliceMonths()
                .Select(slice =>
                {
                    var start = new DateOnly(slice.Year, slice.Month, 1);
                    DateOnly monthEnd = start.AddMonths(1).AddDays(-1);
                    return new PfaDashboardPeriod(
                        start < period.From ? period.From : start,
                        monthEnd > period.To ? period.To : monthEnd);
                })
                .ToList(),
        };

        List<PfaNetEarningsPointResponse> netSeries = [];
        List<PfaFeesAndTaxesPointResponse> feeSeries = [];
        List<PfaRealProfitPointResponse> profitSeries = [];

        // Cheltuielile și taxele nu au dată zilnică; se împart pe bucket-uri proporțional
        // cu încasările, ca linia de profit să urmeze forma reală a activității.
        foreach (PfaDashboardPeriod bucket in buckets)
        {
            PeriodTotals bucketTotals = Aggregate(ctx, bucket);
            string key = bucket.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            string label = BucketLabel(granularity, bucket);

            decimal vat = _fiscal.VatIntracomRate * bucketTotals.Fees;
            decimal nonResident = _fiscal.BoltNonResidentRate * bucketTotals.Bolt.Fees;
            decimal share = totals.Net > 0 ? bucketTotals.Net / totals.Net : 0m;

            netSeries.Add(new PfaNetEarningsPointResponse(
                key,
                label,
                Round(bucketTotals.Bolt.Net),
                Round(bucketTotals.Uber.Net),
                Round(bucketTotals.Net),
                bucketTotals.Rides));

            feeSeries.Add(new PfaFeesAndTaxesPointResponse(
                key,
                label,
                Round(bucketTotals.Bolt.Fees),
                Round(bucketTotals.Uber.Fees),
                Round(vat),
                Round(nonResident)));

            decimal bucketExpenses = totals.DeductibleExpenses * share;
            decimal bucketTaxes = reserve.Total * share;

            profitSeries.Add(new PfaRealProfitPointResponse(
                key,
                label,
                Round(bucketTotals.Net),
                Round(bucketExpenses),
                Round(bucketTaxes),
                Round(bucketTotals.Net - bucketExpenses - bucketTaxes)));
        }

        return new PfaDashboardSeriesResponse(netSeries, feeSeries, profitSeries);
    }

    /// <summary>
    /// Contul de flotă a fost configurat în onboarding, dar platforma nu l-a activat încă. Nu e
    /// nici „conectat", nici „lipsă" — e în procesare, iar UI-ul trebuie să spună asta.
    /// </summary>
    private static bool IsAwaitingActivation(
        List<PfaPlatformAccount> accounts,
        PfaPlatformProvider provider)
    {
        PfaPlatformAccount? account = accounts.FirstOrDefault(a => a.Provider == provider);

        // Activ nu mai e „în curs de activare”: pastila rămânea aprinsă și după ce flota mergea.
        return account is not null
            && account.OnboardingStatus is not (PfaPlatformOnboardingStatus.NotStarted
                or PfaPlatformOnboardingStatus.Skipped
                or PfaPlatformOnboardingStatus.Active);
    }

    private static bool IsActive(List<PfaPlatformAccount> accounts, PfaPlatformProvider provider) =>
        accounts.Exists(a => a.Provider == provider && a.OnboardingStatus == PfaPlatformOnboardingStatus.Active);

    private static PfaUberSourceResponse BuildUberSource(List<UberCsvImport> imports)
    {
        if (imports.Count == 0)
        {
            return new PfaUberSourceResponse(false, null, null);
        }

        UberCsvImport last = imports.MaxBy(i => i.ImportedAtUtc)!;
        var lastPeriodImports = imports
            .Where(i => i.Year == last.Year && i.Month == last.Month)
            .ToList();

        var rangeStart = new DateOnly(last.Year, last.Month, 1);
        DateOnly rangeEnd = rangeStart.AddMonths(1).AddDays(-1);

        return new PfaUberSourceResponse(
            true,
            DateOnly.FromDateTime(PfaDashboardPeriod.NormalizeUtc(last.ImportedAtUtc)),
            lastPeriodImports.Count > 0
                ? $"{rangeStart:yyyy-MM-dd}/{rangeEnd:yyyy-MM-dd}"
                : null);
    }

    /* ── Helpers ──────────────────────────────────────────────────────────── */

    private static bool IsCash(BoltOrder order) =>
        order.PaymentMethod.Contains("cash", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesPayment(BoltOrder order, string payment) => payment switch
    {
        "cash" => IsCash(order),
        "card" => !IsCash(order),
        _ => true
    };

    private static double RideHours(BoltOrder order)
    {
        if (!order.OrderFinishedTime.HasValue)
        {
            return 0;
        }

        TimeSpan duration = PfaDashboardPeriod.NormalizeUtc(order.OrderFinishedTime.Value)
            - PfaDashboardPeriod.NormalizeUtc(order.OrderCreatedTime);

        return duration.TotalHours > 0 ? duration.TotalHours : 0;
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    internal static string NormalizePlatform(string? platform) =>
        platform?.Trim().ToUpperInvariant() switch
        {
            "BOLT" => "bolt",
            "UBER" => "uber",
            _ => "all"
        };

    internal static string NormalizePayment(string? payment) =>
        payment?.Trim().ToUpperInvariant() switch
        {
            "CASH" => "cash",
            "CARD" => "card",
            _ => "all"
        };
}
