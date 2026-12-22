using System.Text.Json;
using Application.Accounting.Figures;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.FiscalProfiles;
using Domain.FiscalEstimates;
using Domain.FiscalProfiles;
using Domain.PfaRegistrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Application.FiscalEstimates;

/// <summary>Calculează acum taxele estimate ale unui PFA pentru un an și salvează o rulare nouă.</summary>
public sealed record RecalculateEstimatedTaxesCommand(Guid PfaRegistrationId, int TaxYear) : ICommand<Guid?>;

/// <summary>Ce vede fiecare dashboard (spec §11.1).</summary>
public sealed record GetEstimatedTaxesQuery(FiscalProfileScope Scope, Guid? PfaRegistrationId, int Year) : IQuery<EstimatedTaxesResponse>;

/// <summary>„Am deja pus deoparte: X lei” — spus de PFA în card.</summary>
public sealed record SetExistingReserveCommand(int Year, decimal? Amount) : ICommand<EstimatedTaxesResponse>;

/// <summary>Butonul „Recalculează” din admin/contabilitate: pune PFA-ul în coadă imediat.</summary>
public sealed record RequestEstimateRecalculationCommand(FiscalProfileScope Scope, Guid PfaRegistrationId, int Year) : ICommand<EstimatedTaxesResponse>;

/// <summary>O trecere a jobului: recalculează ce e expirat.</summary>
public sealed record ProcessFiscalEstimateQueueCommand : ICommand<int>;

/// <summary>
/// Marcarea ca expirate a rulărilor unui PFA, la orice schimbare care intră în calcul. Nu salvează:
/// se face în aceeași tranzacție cu schimbarea care a declanșat-o.
/// </summary>
public static class FiscalEstimateInvalidation
{
    /// <summary>Cât se așteaptă după ultima schimbare înainte de recalculare (debounce).</summary>
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(30);

    public static async Task MarkStaleAsync(
        IApplicationDbContext context,
        Guid pfaRegistrationId,
        int? taxYear,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        List<FiscalEstimateRun> runs = await context.FiscalEstimateRuns
            .Where(r => r.PfaRegistrationId == pfaRegistrationId && !r.Stale && (taxYear == null || r.TaxYear == taxYear))
            .ToListAsync(cancellationToken);

        foreach (FiscalEstimateRun run in runs)
        {
            run.Stale = true;
            run.StaleSinceUtc = nowUtc;
        }
    }
}

internal sealed class RecalculateEstimatedTaxesCommandHandler(
    IApplicationDbContext context,
    IFinancialSnapshotProvider snapshots,
    TaxYearParametersProvider parameters,
    ITaxEngine engine,
    IDateTimeProvider clock)
    : ICommandHandler<RecalculateEstimatedTaxesCommand, Guid?>
{
    public async Task<Result<Guid?>> Handle(RecalculateEstimatedTaxesCommand command, CancellationToken cancellationToken)
    {
        PfaTaxProfile? profile = await context.PfaTaxProfiles
            .SingleOrDefaultAsync(p => p.PfaRegistrationId == command.PfaRegistrationId && p.TaxYear == command.TaxYear, cancellationToken);

        // Motorul pornește doar pe un profil confirmat de PFA.
        if (profile is null || profile.Status != PfaTaxProfileStatus.Completed)
        {
            return Result.Success<Guid?>(null);
        }

        PfaRegistration pfa = await context.PfaRegistrations.SingleAsync(p => p.Id == command.PfaRegistrationId, cancellationToken);
        DateTime nowUtc = clock.UtcNow;
        var today = DateOnly.FromDateTime(FiscalProfileService.ToRomania(nowUtc));

        bool pendingCorrection = await context.PfaDataCorrectionRequests
            .AnyAsync(c => c.PfaRegistrationId == pfa.Id && c.State == DataCorrectionState.Open, cancellationToken);

        FinancialSnapshot snapshot = await snapshots.GetAsync(pfa, profile, today, cancellationToken);
        IncomeProjection projection = IncomeProjector.Project(snapshot);
        ProfileFlags flags = ProfileFlagsMapper.Map(FiscalProfileService.Deserialize(profile.AnswersJson), pendingCorrection);

        int weeksLeft = EstimatedTaxesMapping.WeeksLeft(profile.TaxYear, snapshot.AsOf);
        // „Am deja pus deoparte” nu mai apare în card: o sumă salvată înainte nu se mai scade pe
        // ascuns. Se scad doar plățile înregistrate de contabil.
        var input = new TaxInput(projection, flags, snapshot.RecordedTaxPayments, null, weeksLeft, snapshot.VatRate, snapshot.RecordedVatPayments, Decimals: 2);

        TaxResult result = engine.Calculate(input, parameters.For(profile.TaxYear));

        FiscalEstimateRun run = EstimatedTaxesMapping.ToRun(pfa.Id, profile, snapshot, result, nowUtc);

        // QA 16: același rezultat (stare, motiv, sume, profil, reguli) nu devine o rulare nouă la fiecare
        // marcare „stale”; ultima rulare rămâne valabilă pentru azi și jobul nu o mai reia.
        FiscalEstimateRun? latest = await context.FiscalEstimateRuns
            .Include(r => r.Calculations)
            .Where(r => r.PfaRegistrationId == pfa.Id && r.TaxYear == profile.TaxYear)
            .OrderByDescending(r => r.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (latest is not null && EstimatedTaxesMapping.Fingerprint(latest) == EstimatedTaxesMapping.Fingerprint(run))
        {
            latest.Stale = false;
            latest.StaleSinceUtc = null;
            latest.AsOf = run.AsOf;
            await context.SaveChangesAsync(cancellationToken);
            return latest.Id;
        }

        await FiscalEstimateInvalidation.MarkStaleAsync(context, pfa.Id, profile.TaxYear, nowUtc, cancellationToken);
        context.FiscalEstimateRuns.Add(run);
        await context.SaveChangesAsync(cancellationToken);

        return run.Id;
    }
}

internal sealed class ProcessFiscalEstimateQueueCommandHandler(
    IApplicationDbContext context,
    ICommandHandler<RecalculateEstimatedTaxesCommand, Guid?> recalculate,
    TaxYearParametersProvider parameters,
    IDateTimeProvider clock,
    ILogger<ProcessFiscalEstimateQueueCommandHandler> logger)
    : ICommandHandler<ProcessFiscalEstimateQueueCommand, int>
{
    private const int BatchSize = 25;

    public async Task<Result<int>> Handle(ProcessFiscalEstimateQueueCommand command, CancellationToken cancellationToken)
    {
        DateTime nowUtc = clock.UtcNow;
        var today = DateOnly.FromDateTime(FiscalProfileService.ToRomania(nowUtc));
        int year = today.Year;
        DateTime debounced = nowUtc - FiscalEstimateInvalidation.Debounce;

        var candidates = await context.PfaTaxProfiles
            .AsNoTracking()
            .Where(p => p.Status == PfaTaxProfileStatus.Completed && p.TaxYear == year)
            .Select(p => new
            {
                p.PfaRegistrationId,
                Latest = context.FiscalEstimateRuns
                    .Where(r => r.PfaRegistrationId == p.PfaRegistrationId && r.TaxYear == year)
                    .OrderByDescending(r => r.CreatedAtUtc)
                    .ThenBy(r => r.Stale)
                    .Select(r => new { r.Stale, r.StaleSinceUtc, r.AsOf, r.Status, r.RuleVersion })
                    .FirstOrDefault(),
            })
            .ToListAsync(cancellationToken);

        // Versiunea parametrilor cu care s-ar calcula acum. O rulare făcută cu alta — sau fără
        // parametri deloc (`RULE_UNAVAILABLE`, deci `RuleVersion` gol) — e depășită: altfel un
        // deploy cu parametrii anului lăsa „Estimările nu sunt încă disponibile" până a doua zi.
        string? currentRuleVersion = parameters.For(year)?.RuleVersion;

        // Fără rulare, expirată de peste 30 de secunde, din altă zi (proiecția depinde de săptămânile
        // rămase), sau calculată cu alți parametri. Rulările eșuate nu intră pe ultima regulă: n-au
        // versiune, iar reîncercarea lor la fiecare trecere ar umple logurile.
        var due = candidates
            .Where(c => c.Latest is null
                || c.Latest.Stale && (c.Latest.StaleSinceUtc ?? DateTime.MinValue) <= debounced
                || c.Latest.AsOf < today
                || c.Latest.Status != TaxStatuses.Error && c.Latest.RuleVersion != currentRuleVersion)
            .Select(c => c.PfaRegistrationId)
            .Take(BatchSize)
            .ToList();

        int done = 0;
        foreach (Guid pfaId in due)
        {
            try
            {
                await recalculate.Handle(new RecalculateEstimatedTaxesCommand(pfaId, year), cancellationToken);
                done++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Calculul taxelor estimate a eșuat pentru PFA {PfaId}.", pfaId);
                await SaveErrorRunAsync(pfaId, year, today, nowUtc, cancellationToken);
            }
        }

        return done;
    }

    /// <summary>O rulare eșuată rămâne vizibilă ca „Nu am putut calcula”, nu ca cifrele vechi.</summary>
    private async Task SaveErrorRunAsync(Guid pfaId, int year, DateOnly today, DateTime nowUtc, CancellationToken cancellationToken)
    {
        try
        {
            PfaTaxProfile? profile = await context.PfaTaxProfiles
                .AsNoTracking()
                .SingleOrDefaultAsync(p => p.PfaRegistrationId == pfaId && p.TaxYear == year, cancellationToken);
            await FiscalEstimateInvalidation.MarkStaleAsync(context, pfaId, year, nowUtc, cancellationToken);
            var run = new FiscalEstimateRun
            {
                Id = Guid.NewGuid(),
                PfaRegistrationId = pfaId,
                TaxYear = year,
                ProfileRevision = profile?.Revision ?? 0,
                AsOf = today,
                Status = TaxStatuses.Error,
                CreatedAtUtc = nowUtc,
            };
            foreach (string component in new[] { TaxComponents.Cas, TaxComponents.Cass, TaxComponents.IncomeTax, TaxComponents.Reserve })
            {
                run.Calculations.Add(new FiscalCalculation { Id = Guid.NewGuid(), RunId = run.Id, Component = component, Status = TaxStatuses.Error });
            }

            context.FiscalEstimateRuns.Add(run);
            await context.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Nu am putut salva rularea eșuată pentru PFA {PfaId}.", pfaId);
        }
    }
}

internal sealed class GetEstimatedTaxesQueryHandler(IApplicationDbContext context, FiscalProfileService profiles, TaxYearParametersProvider? parameters = null)
    : IQueryHandler<GetEstimatedTaxesQuery, EstimatedTaxesResponse>
{
    public async Task<Result<EstimatedTaxesResponse>> Handle(GetEstimatedTaxesQuery query, CancellationToken cancellationToken)
    {
        if (!FiscalProfileService.IsValidYear(query.Year))
        {
            return Result.Failure<EstimatedTaxesResponse>(FiscalProfileService.InvalidYear);
        }

        Result<PfaRegistration> pfa = await profiles.ResolveAsync(query.Scope, query.PfaRegistrationId, cancellationToken);
        if (pfa.IsFailure)
        {
            return Result.Failure<EstimatedTaxesResponse>(pfa.Error);
        }

        return await EstimatedTaxesMapping.BuildAsync(context, pfa.Value.Id, query.Year, query.Scope != FiscalProfileScope.Pfa, cancellationToken, parameters);
    }
}

internal sealed class SetExistingReserveCommandHandler(IApplicationDbContext context, FiscalProfileService profiles, TaxYearParametersProvider? parameters = null)
    : ICommandHandler<SetExistingReserveCommand, EstimatedTaxesResponse>
{
    public async Task<Result<EstimatedTaxesResponse>> Handle(SetExistingReserveCommand command, CancellationToken cancellationToken)
    {
        if (command.Amount is < 0 or > 10_000_000)
        {
            return Result.Failure<EstimatedTaxesResponse>(Error.Problem("EstimatedTaxes.InvalidReserve", "Suma pusă deoparte nu e validă."));
        }

        Result<PfaRegistration> pfa = await profiles.ResolveAsync(FiscalProfileScope.Pfa, null, cancellationToken);
        if (pfa.IsFailure)
        {
            return Result.Failure<EstimatedTaxesResponse>(pfa.Error);
        }

        PfaTaxProfile profile = await profiles.GetOrCreateAsync(pfa.Value, command.Year, cancellationToken);
        profile.ExistingReserve = command.Amount is decimal amount ? Math.Round(amount, 2) : null;
        await FiscalEstimateInvalidation.MarkStaleAsync(context, pfa.Value.Id, command.Year, profiles.UtcNow, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return await EstimatedTaxesMapping.BuildAsync(context, pfa.Value.Id, command.Year, false, cancellationToken, parameters);
    }
}

internal sealed class RequestEstimateRecalculationCommandHandler(IApplicationDbContext context, FiscalProfileService profiles, TaxYearParametersProvider? parameters = null)
    : ICommandHandler<RequestEstimateRecalculationCommand, EstimatedTaxesResponse>
{
    public async Task<Result<EstimatedTaxesResponse>> Handle(RequestEstimateRecalculationCommand command, CancellationToken cancellationToken)
    {
        Result<PfaRegistration> pfa = await profiles.ResolveAsync(command.Scope, command.PfaRegistrationId, cancellationToken);
        if (pfa.IsFailure)
        {
            return Result.Failure<EstimatedTaxesResponse>(pfa.Error);
        }

        // Expirată „de mult”, ca jobul s-o ia la următoarea trecere, fără debounce.
        await FiscalEstimateInvalidation.MarkStaleAsync(
            context, pfa.Value.Id, command.Year, profiles.UtcNow - FiscalEstimateInvalidation.Debounce, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);

        return await EstimatedTaxesMapping.BuildAsync(
            context, pfa.Value.Id, command.Year, command.Scope != FiscalProfileScope.Pfa, cancellationToken, parameters);
    }
}

internal static class EstimatedTaxesMapping
{
    /// <summary>Ce face două rulări identice: starea, regulile, profilul, lipsurile și fiecare componentă (QA 16).</summary>
    public static string Fingerprint(FiscalEstimateRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        IEnumerable<string> components = run.Calculations
            .OrderBy(c => c.Component, StringComparer.Ordinal)
            .Select(c => $"{c.Component}:{c.Status}:{c.Amount?.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{c.ReasonCode}:{c.MissingInputsJson}");
        return $"{run.Status}|{run.RuleVersion}|{run.ProfileRevision}|{run.MissingInputsJson}|{run.AssumptionsJson}|{string.Join(";", components)}";
    }

    private static readonly string[] Order =
        [TaxComponents.Cas, TaxComponents.Cass, TaxComponents.IncomeTax, TaxComponents.PlatformTaxes, TaxComponents.NonResidentTax];

    private sealed record ReserveExtras(
        decimal? Weekly,
        decimal? AnnualEstimated,
        IReadOnlyList<string> Missing,
        bool ExistingReserveAssumedZero,
        decimal RecordedTaxPayments);

    private sealed record Assumptions(IncomeProjection Projection, IReadOnlyList<string> Warnings);

    public static FiscalEstimateRun ToRun(Guid pfaId, PfaTaxProfile profile, FinancialSnapshot snapshot, TaxResult result, DateTime nowUtc)
    {
        var run = new FiscalEstimateRun
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfaId,
            TaxYear = profile.TaxYear,
            ProfileRevision = profile.Revision,
            RuleVersion = result.RuleVersion,
            FinancialSnapshotId = snapshot.Id,
            AsOf = snapshot.AsOf,
            SnapshotJson = JsonSerializer.Serialize(snapshot, FiscalProfileService.Json),
            AssumptionsJson = JsonSerializer.Serialize(new Assumptions(result.Projection, result.Warnings), FiscalProfileService.Json),
            MissingInputsJson = JsonSerializer.Serialize(
                result.Components.SelectMany(c => c.MissingInputs).Distinct().ToList(), FiscalProfileService.Json),
            Status = result.Reserve.Status,
            CreatedAtUtc = nowUtc,
        };

        foreach (ComponentResult component in result.Components)
        {
            run.Calculations.Add(new FiscalCalculation
            {
                Id = Guid.NewGuid(),
                RunId = run.Id,
                Component = component.Component,
                Status = component.Status,
                Amount = component.Amount,
                ReasonCode = component.ReasonCode,
                MissingInputsJson = JsonSerializer.Serialize(component.MissingInputs, FiscalProfileService.Json),
                BreakdownJson = JsonSerializer.Serialize(component.Breakdown, FiscalProfileService.Json),
            });
        }

        ReserveResult reserve = result.Reserve;
        run.Calculations.Add(new FiscalCalculation
        {
            Id = Guid.NewGuid(),
            RunId = run.Id,
            Component = TaxComponents.Reserve,
            Status = reserve.Status,
            Amount = reserve.Total,
            ReasonCode = reserve.ReasonCode,
            MissingInputsJson = JsonSerializer.Serialize(reserve.Missing, FiscalProfileService.Json),
            BreakdownJson = JsonSerializer.Serialize(
                new ReserveExtras(reserve.Weekly, reserve.AnnualEstimated, reserve.Missing, reserve.ExistingReserveAssumedZero, snapshot.RecordedTaxPayments),
                FiscalProfileService.Json),
        });

        return run;
    }

    public static async Task<EstimatedTaxesResponse> BuildAsync(
        IApplicationDbContext context,
        Guid pfaId,
        int year,
        bool staff,
        CancellationToken cancellationToken,
        TaxYearParametersProvider? parameters = null,
        DateOnly? today = null)
    {
        var profile = await context.PfaTaxProfiles
            .AsNoTracking()
            .Where(p => p.PfaRegistrationId == pfaId && p.TaxYear == year)
            .Select(p => new { p.Status, p.ExistingReserve, p.AnswersJson, p.Revision })
            .SingleOrDefaultAsync(cancellationToken);

        PfaTaxProfileStatus status = profile?.Status ?? PfaTaxProfileStatus.NotStarted;
        if (status != PfaTaxProfileStatus.Completed)
        {
            return new EstimatedTaxesResponse(year, true, FiscalProfileService.StatusCode(status));
        }

        // Contabilul și adminul lucrează pe date contabile; rulările de mai jos sunt estimarea clientului.
        if (staff)
        {
            return await BuildAccountingAsync(context, pfaId, year, profile!.AnswersJson, profile.Revision, parameters?.For(year), cancellationToken);
        }

        List<FiscalEstimateRun> runs = await context.FiscalEstimateRuns
            .AsNoTracking()
            .Include(r => r.Calculations)
            .Where(r => r.PfaRegistrationId == pfaId && r.TaxYear == year)
            .OrderByDescending(r => r.CreatedAtUtc)
            .ThenBy(r => r.Stale)
            .Take(1)
            .ToListAsync(cancellationToken);

        FiscalEstimateRun? latest = runs.FirstOrDefault();

        // Nicio rulare sau una expirată: „se calculează”, fără cifrele vechi.
        if (latest is null || latest.Stale)
        {
            return new EstimatedTaxesResponse(
                year,
                false,
                "COMPLETED",
                latest?.AsOf,
                TaxStatuses.Calculating,
                true,
                new EstimatedReserveResponse(TaxStatuses.Calculating, null, null, null, [], null, profile!.ExistingReserve, profile.ExistingReserve is null, 0),
                Order.Select(c => new EstimatedTaxComponentResponse(c, TaxStatuses.Calculating, null, null, [], null)).ToList(),
                [],
                null);
        }

        FiscalCalculation? reserveRow = latest.Calculations.FirstOrDefault(c => c.Component == TaxComponents.Reserve);
        ReserveExtras extras = reserveRow is null
            ? new ReserveExtras(null, null, [], true, 0)
            : JsonSerializer.Deserialize<ReserveExtras>(reserveRow.BreakdownJson, FiscalProfileService.Json) ?? new ReserveExtras(null, null, [], true, 0);
        Assumptions? assumptions = JsonSerializer.Deserialize<Assumptions>(latest.AssumptionsJson, FiscalProfileService.Json);

        // Sumele reale se citesc acum, nu din rulare: o declarație generată azi se vede imediat.
        MonthlyTaxesResponse? monthly = await MonthlyAsync(context, latest, today ?? Today(), cancellationToken);
        (decimal vatCorrection, decimal nonResidentCorrection) = monthly is not null && ReadSnapshot(latest) is { } snapshot
            ? MonthlyPlatformTaxes.Correction(snapshot, monthly)
            : (0, 0);
        decimal? CorrectedAmount(FiscalCalculation row) => row.Component switch
        {
            TaxComponents.PlatformTaxes => row.Amount + vatCorrection,
            TaxComponents.NonResidentTax => row.Amount + nonResidentCorrection,
            _ => row.Amount,
        };
        decimal? reserveTotal = reserveRow?.Amount is { } total ? Math.Max(0, total + vatCorrection + nonResidentCorrection) : null;
        decimal? reserveWeekly = reserveTotal is { } left && extras.Weekly is not null && (vatCorrection, nonResidentCorrection) != (0, 0)
            ? TaxEngine2026.Round(left / WeeksLeft(year, latest.AsOf), 2)
            : extras.Weekly;

        var components = Order
            // Rulările de dinainte de impozitul nerezidenților nu-l au: lipsa lui nu e o eroare.
            .Where(name => name != TaxComponents.NonResidentTax || latest.Calculations.Any(c => c.Component == name))
            .Select(name =>
            {
                FiscalCalculation? row = latest.Calculations.FirstOrDefault(c => c.Component == name);
                if (row is null)
                {
                    return new EstimatedTaxComponentResponse(name, TaxStatuses.Error, null, null, [], null);
                }

                return new EstimatedTaxComponentResponse(
                    row.Component,
                    row.Status,
                    CorrectedAmount(row),
                    row.ReasonCode,
                    JsonSerializer.Deserialize<List<string>>(row.MissingInputsJson, FiscalProfileService.Json) ?? [],
                    null);
            })
            .ToList();

        IncomeProjection? projection = assumptions?.Projection;
        EstimatedThresholdsResponse thresholds = Thresholds(latest, projection, parameters?.For(year));

        return new EstimatedTaxesResponse(
            year,
            false,
            "COMPLETED",
            latest.AsOf,
            latest.Status,
            false,
            new EstimatedReserveResponse(
                reserveRow?.Status ?? TaxStatuses.Error,
                reserveTotal,
                reserveWeekly,
                extras.AnnualEstimated + vatCorrection + nonResidentCorrection,
                extras.Missing,
                reserveRow?.ReasonCode,
                profile!.ExistingReserve,
                extras.ExistingReserveAssumedZero,
                extras.RecordedTaxPayments),
            components,
            assumptions?.Warnings ?? [],
            projection is null
                ? null
                : new EstimatedProjectionResponse(
                    projection.NetRealized,
                    projection.NetAnnualEstimated,
                    projection.WeeklyAverage,
                    projection.WeeksUsed,
                    projection.WeeksRemaining,
                    projection.UncoveredPeriod,
                    projection.UncoveredWeeks),
            Thresholds: thresholds,
            ToDate: ToDate(latest, profile!.AnswersJson, parameters?.For(year), monthly),
            FullYear: FullYear(latest, projection, CorrectedAmount),
            Monthly: monthly);
    }

    /// <summary>Săptămânile rămase până la 31 decembrie, cel puțin una.</summary>
    internal static int WeeksLeft(int year, DateOnly asOf) =>
        Math.Max(1, (int)Math.Ceiling(Math.Max(0, new DateOnly(year, 12, 31).DayNumber - asOf.DayNumber) / 7m));

    internal static DateOnly Today() => DateOnly.FromDateTime(FiscalProfileService.ToRomania(DateTime.UtcNow));

    /// <summary>Taxele lunare ale rulării; <c>null</c> doar la o rulare fără snapshot lizibil.</summary>
    internal static async Task<MonthlyTaxesResponse?> MonthlyAsync(
        IApplicationDbContext context, FiscalEstimateRun run, DateOnly today, CancellationToken cancellationToken) =>
        ReadSnapshot(run) is { } snapshot
            ? await MonthlyPlatformTaxes.LoadAsync(context, run.PfaRegistrationId, snapshot, today, cancellationToken)
            : null;

    /// <summary>
    /// Taxele dacă anul s-ar încheia azi: aceeași regulă, pe netul realizat, fără proiecție. TVA-ul și impozitul
    /// nerezidenților sunt cumulatul lunilor, cu sumele reale pe cele declarate.
    /// </summary>
    internal static EstimatedTaxesColumnResponse? ToDate(
        FiscalEstimateRun run, string answersJson, TaxYearParameters? parameters, MonthlyTaxesResponse? monthly)
    {
        if (run.Status is not (TaxStatuses.Estimated or TaxStatuses.Partial) || parameters is null || ReadSnapshot(run) is not { } snapshot)
        {
            return null;
        }

        decimal net = snapshot.GrossIncomeYtd - snapshot.DeductibleExpensesYtd;
        TaxResult result = new TaxEngine2026().Calculate(
            new TaxInput(
                new IncomeProjection(net, null, [], net, null, 0, 0, CommissionAnnualEstimated: snapshot.PlatformCommissionYtd, BoltCommissionAnnualEstimated: snapshot.BoltCommissionYtd),
                ProfileFlagsMapper.Map(FiscalProfileLabels.Answers(answersJson), false),
                0,
                null,
                1,
                snapshot.VatRate,
                Decimals: 2),
            parameters);
        return Column(
            snapshot.GrossIncomeYtd,
            net,
            name => (name, monthly) switch
            {
                (TaxComponents.PlatformTaxes, not null) => monthly.Vat.Amount,
                (TaxComponents.NonResidentTax, not null) => monthly.NonResidentTax.Amount,
                _ => result.Components.Single(c => c.Component == name) is { Status: TaxStatuses.Estimated } c ? c.Amount : null,
            },
            result.Components.Single(c => c.Component == TaxComponents.Cass).Breakdown.GetValueOrDefault("minimumBase") as decimal?);
    }

    /// <summary>Taxele pe anul întreg, din rulare: ritmul de până acum dus până la 31 decembrie.</summary>
    private static EstimatedTaxesColumnResponse? FullYear(
        FiscalEstimateRun run, IncomeProjection? projection, Func<FiscalCalculation, decimal?> amountOf)
    {
        if (projection is not { NetAnnualEstimated: { } net, GrossAnnualEstimated: { } gross })
        {
            return null;
        }

        decimal? minimum = null;
        if (run.Calculations.FirstOrDefault(c => c.Component == TaxComponents.Cass) is { } cass)
        {
            using var breakdown = JsonDocument.Parse(cass.BreakdownJson);
            minimum = breakdown.RootElement.TryGetProperty("minimumBase", out JsonElement value) && value.ValueKind == JsonValueKind.Number
                ? value.GetDecimal()
                : null;
        }

        return Column(
            gross,
            net,
            name => run.Calculations.FirstOrDefault(c => c.Component == name) is { Status: TaxStatuses.Estimated } c ? amountOf(c) : null,
            minimum);
    }

    private static EstimatedTaxesColumnResponse Column(decimal gross, decimal net, Func<string, decimal?> amount, decimal? cassMinimumBase)
    {
        decimal? cas = amount(TaxComponents.Cas);
        decimal? cass = amount(TaxComponents.Cass);
        decimal? tax = amount(TaxComponents.IncomeTax);
        decimal? vat = amount(TaxComponents.PlatformTaxes);
        decimal? nonResident = amount(TaxComponents.NonResidentTax);
        // Un total cu o componentă lipsă ar părea complet. Rulările vechi n-au impozitul nerezidenților: acolo e 0.
        decimal? total = cas + cass + tax + vat + (nonResident ?? 0);
        return new EstimatedTaxesColumnResponse(gross, gross - net, net, cas, cass, tax, vat, total, cassMinimumBase, nonResident);
    }

    private static FinancialSnapshot? ReadSnapshot(FiscalEstimateRun run)
    {
        try
        {
            FinancialSnapshot? snapshot = string.IsNullOrEmpty(run.SnapshotJson)
                ? null
                : JsonSerializer.Deserialize<FinancialSnapshot>(run.SnapshotJson, FiscalProfileService.Json);
            return snapshot?.Months is null ? null : snapshot;
        }
        catch (JsonException)
        {
            // Un snapshot vechi, în alt format: plafoanele apar cu zero încasări, nu cad.
            return null;
        }
    }

    /// <summary>
    /// Taxele din fișa contabilă: pe venitul și cheltuielile din documente și registre, la zi. Nimic din
    /// API-ul platformelor și nicio proiecție până la sfârșitul anului.
    /// </summary>
    private static async Task<EstimatedTaxesResponse> BuildAccountingAsync(
        IApplicationDbContext context,
        Guid pfaId,
        int year,
        string answersJson,
        int profileRevision,
        TaxYearParameters? parameters,
        CancellationToken cancellationToken)
    {
        AccountingYearFigures figures = await AccountingFigures.LoadAsync(context, pfaId, year, cancellationToken);
        var today = DateOnly.FromDateTime(FiscalProfileService.ToRomania(DateTime.UtcNow));
        var accounting = new AccountingFiguresResponse(figures.GrossIncome, figures.Expenses, figures.NetIncome);
        var thresholds = new EstimatedThresholdsResponse(
            figures.GrossIncome ?? 0, figures.NetIncome, VatThresholds.Art310, parameters?.CasThreshold12, parameters?.CasThreshold24);
        string[] three = [TaxComponents.Cas, TaxComponents.Cass, TaxComponents.IncomeTax];

        if (figures.NetIncome is not { } net)
        {
            string[] missing = ["rapoartele platformelor sau încasările din registre"];
            return new EstimatedTaxesResponse(
                year,
                false,
                "COMPLETED",
                today,
                TaxStatuses.InsufficientData,
                false,
                new EstimatedReserveResponse(TaxStatuses.InsufficientData, null, null, null, three, TaxReasons.NoAccountingData, null, true, 0),
                [.. three.Select(c => new EstimatedTaxComponentResponse(c, TaxStatuses.InsufficientData, null, TaxReasons.NoAccountingData, missing, null))],
                [],
                ProfileRevision: profileRevision,
                RuleVersion: parameters?.RuleVersion,
                Thresholds: thresholds,
                Accounting: accounting);
        }

        bool pendingCorrection = await context.PfaDataCorrectionRequests
            .AnyAsync(c => c.PfaRegistrationId == pfaId && c.State == DataCorrectionState.Open, cancellationToken);
        decimal paid = await FinancialSnapshotProvider.AnnualTaxPaymentsAsync(context, pfaId, year, cancellationToken);
        TaxResult result = AccountingFigures.Taxes(
            net, ProfileFlagsMapper.Map(FiscalProfileLabels.Answers(answersJson), pendingCorrection), paid, parameters);
        ComponentResult[] components = [.. three.Select(c => result.Components.Single(r => r.Component == c))];
        ComponentResult[] known = [.. components.Where(c => c.Status == TaxStatuses.Estimated)];
        decimal? annual = known.Length == 0 ? null : known.Sum(c => c.Amount ?? 0);

        return new EstimatedTaxesResponse(
            year,
            false,
            "COMPLETED",
            today,
            result.Reserve.Status,
            false,
            new EstimatedReserveResponse(
                result.Reserve.Status,
                annual is { } due ? Math.Max(0, due - paid) : null,
                null,
                annual,
                result.Reserve.Missing,
                result.Reserve.ReasonCode,
                null,
                true,
                paid),
            [.. components.Select(c => new EstimatedTaxComponentResponse(c.Component, c.Status, c.Amount, c.ReasonCode, c.MissingInputs, c.Breakdown))],
            result.Warnings,
            ProfileRevision: profileRevision,
            RuleVersion: result.RuleVersion,
            Thresholds: thresholds,
            Accounting: accounting);
    }

    /// <summary>Încasările anului din snapshotul rulării, față de plafoanele TVA și CAS.</summary>
    private static EstimatedThresholdsResponse Thresholds(FiscalEstimateRun run, IncomeProjection? projection, TaxYearParameters? year)
    {
        decimal incomeYtd = ReadSnapshot(run)?.GrossIncomeYtd ?? 0;
        return new EstimatedThresholdsResponse(
            Math.Round(incomeYtd, 2, MidpointRounding.AwayFromZero),
            projection?.NetAnnualEstimated,
            VatThresholds.Art310,
            year?.CasThreshold12,
            year?.CasThreshold24);
    }
}
