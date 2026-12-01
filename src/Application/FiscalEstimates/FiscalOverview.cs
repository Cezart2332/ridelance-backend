using System.Text.Json;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Figures;
using Application.FiscalProfiles;
using Domain.FiscalProfiles;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.FiscalEstimates;

/// <summary>
/// Un rând din „Clienți PFA”, coloanele fiscale ale anului: profilul, cifrele contabile de până azi
/// (<see cref="AccountingFigures"/>) și taxele pe ele, fără proiecție și fără date din API. <c>null</c> =
/// fără date contabile (documente, registre) sau profil necompletat, niciodată 0 inventat.
/// </summary>
public sealed record FiscalOverviewRow(
    Guid PfaId,
    string ProfileStatus,
    string? ProfileLabel,
    DateOnly? AsOf,
    bool Stale,
    decimal? GrossIncome,
    decimal? Expenses,
    decimal? NetIncome,
    decimal? Cas,
    decimal? Cass,
    decimal? IncomeTax,
    decimal? TotalTaxes);

/// <summary>Plafoanele anului, pentru barele și alertele din tabel; <c>null</c> când anul nu are parametri.</summary>
public sealed record FiscalThresholds(decimal Cas12, decimal Cas24, decimal CassMin, decimal CassMax, decimal VatArt310);

public sealed record FiscalOverviewDto(int Year, FiscalThresholds? Thresholds, IReadOnlyList<FiscalOverviewRow> Rows);

/// <summary>
/// Plafonul de scutire TVA (art. 310 Cod fiscal), 395.000 lei de la 1 septembrie 2025. Nu ține de
/// anul fiscal al contribuțiilor, deci nu stă în parametrii anului.
/// </summary>
public static class VatThresholds
{
    public const decimal Art310 = 395_000m;
}

/// <summary><c>GET /accounting/fiscal-overview?year=</c> — un rând pe PFA, pentru coloanele fiscale ale tabelului.</summary>
public sealed record ListFiscalOverviewQuery(int Year) : IQuery<FiscalOverviewDto>;

internal sealed class ListFiscalOverviewQueryHandler(IApplicationDbContext context, TaxYearParametersProvider parameters, IUserContext userContext)
    : IQueryHandler<ListFiscalOverviewQuery, FiscalOverviewDto>
{
    public async Task<Result<FiscalOverviewDto>> Handle(ListFiscalOverviewQuery query, CancellationToken cancellationToken)
    {
        Guid me = userContext.UserId;
        bool accountant = await context.Users.AnyAsync(u => u.Id == me && u.Role == UserRole.Contabil, cancellationToken);
        // Același portofoliu ca lista Clienți PFA: contabilul își vede numai clienții alocați.
        List<Guid> portfolio = await context.PfaRegistrations.AsNoTracking()
            .Where(p => p.User.DeletedAtUtc == null && (!accountant || p.AssignedContabilId == me))
            .Select(p => p.Id)
            .ToListAsync(cancellationToken);
        var profiles = await context.PfaTaxProfiles.AsNoTracking()
            .Where(p => p.TaxYear == query.Year && portfolio.Contains(p.PfaRegistrationId))
            .Select(p => new { p.PfaRegistrationId, p.Status, p.AnswersJson })
            .ToListAsync(cancellationToken);

        var profileOf = profiles.ToDictionary(p => p.PfaRegistrationId);
        Dictionary<Guid, AccountingYearFigures> figures = await AccountingFigures.LoadAsync(context, portfolio, query.Year, cancellationToken);
        TaxYearParameters? yearParameters = parameters.For(query.Year);
        var today = DateOnly.FromDateTime(FiscalProfileService.ToRomania(DateTime.UtcNow));

        var rows = new List<FiscalOverviewRow>();
        foreach (Guid pfaId in portfolio)
        {
            var profile = profileOf.GetValueOrDefault(pfaId);
            AccountingYearFigures year = figures[pfaId];
            if (profile is not null || year.GrossIncome is not null)
            {
                rows.Add(Row(pfaId, profile?.Status ?? PfaTaxProfileStatus.NotStarted, profile?.AnswersJson ?? "{}", year, today, yearParameters));
            }
        }

        FiscalThresholds? thresholds = yearParameters is { } limits
            ? new FiscalThresholds(limits.CasThreshold12, limits.CasThreshold24, limits.CassMinThreshold, limits.CassMaxBase, VatThresholds.Art310)
            : null;
        return new FiscalOverviewDto(query.Year, thresholds, rows);
    }

    private static FiscalOverviewRow Row(
        Guid pfaId, PfaTaxProfileStatus status, string answersJson, AccountingYearFigures year, DateOnly today, TaxYearParameters? parameters)
    {
        string profileStatus = status switch
        {
            PfaTaxProfileStatus.Completed => "COMPLETED",
            PfaTaxProfileStatus.Draft => "DRAFT",
            _ => "NOT_STARTED",
        };
        string? label = status == PfaTaxProfileStatus.Completed ? FiscalProfileLabels.Of(answersJson) : null;
        if (year.GrossIncome is not { } gross || year.NetIncome is not { } net)
        {
            return new FiscalOverviewRow(pfaId, profileStatus, label, null, false, null, null, null, null, null, null, null);
        }

        // Taxele depind de situația PFA-ului: fără profil confirmat rămân necalculate.
        TaxResult? taxes = status == PfaTaxProfileStatus.Completed
            ? AccountingFigures.Taxes(net, ProfileFlagsMapper.Map(FiscalProfileLabels.Answers(answersJson), false), 0, parameters)
            : null;
        decimal? cas = Amount(taxes, TaxComponents.Cas);
        decimal? cass = Amount(taxes, TaxComponents.Cass);
        decimal? tax = Amount(taxes, TaxComponents.IncomeTax);
        decimal? total = cas is null && cass is null && tax is null ? null : (cas ?? 0) + (cass ?? 0) + (tax ?? 0);
        return new FiscalOverviewRow(pfaId, profileStatus, label, today, false, gross, year.Expenses, net, cas, cass, tax, total);
    }

    private static decimal? Amount(TaxResult? taxes, string component) =>
        taxes?.Components.FirstOrDefault(c => c.Component == component && c.Status == TaxStatuses.Estimated)?.Amount;
}

/// <summary>Eticheta scurtă a profilului fiscal: situația PFA-ului („Pensionar · Angajat”, „Standard”).</summary>
public static class FiscalProfileLabels
{
    public static string Of(string answersJson) => FiscalProfileSchema.Label(Answers(answersJson));

    /// <summary>Răspunsurile profilului; unele necitibile înseamnă situația standard.</summary>
    internal static FiscalProfileAnswers Answers(string answersJson)
    {
        try
        {
            return FiscalProfileService.Deserialize(answersJson);
        }
        catch (JsonException)
        {
            return FiscalProfileService.Deserialize("{}");
        }
    }
}
