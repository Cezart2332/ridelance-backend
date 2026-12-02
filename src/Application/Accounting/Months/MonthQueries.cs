using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Application.Accounting.Tax;
using Domain.Accounting;
using Application.Accounting.Pfas;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Months;

/// <summary><c>GET /accounting/periods/{period}/overview</c></summary>
public sealed record GetPeriodOverviewQuery(string Period) : IQuery<PeriodOverview>;

/// <summary>
/// Privirea de ansamblu a lunii (spec B3): toate PFA-urile, dintr-un număr fix de interogări —
/// PFA-urile, documentele, setările și regulile, pre-check-urile, declarațiile — nu câte una pe PFA.
/// </summary>
internal sealed class GetPeriodOverviewQueryHandler(IApplicationDbContext db)
    : IQueryHandler<GetPeriodOverviewQuery, PeriodOverview>
{
    public async Task<Result<PeriodOverview>> Handle(GetPeriodOverviewQuery query, CancellationToken cancellationToken)
    {
        if (!Documents.PlatformDocumentSupport.IsValidPeriod(query.Period))
        {
            return Result.Failure<PeriodOverview>(AccountingErrors.InvalidPeriod);
        }

        // QA 15: fără CIF, PFA-ul nu e un rând de lot, ci o alertă de profil.
        List<ScopePfa> scope = await AccountingScope.InPeriodAsync(db, query.Period, cancellationToken);
        List<ScopePfa> pfas = [.. scope.Where(p => p.HasCui)];
        List<ProfileAlertDto> alerts = [.. scope.Where(p => !p.HasCui).Select(p => new ProfileAlertDto(p.Id, p.Name, "CIF-ul PFA-ului lipsește."))];
        List<Guid> ids = [.. pfas.Select(p => p.Id)];
        MonthData data = await MonthData.LoadAsync(db, query.Period, ids, cancellationToken);
        Dictionary<Guid, PfaMonthCheck> checks = await db.PfaMonthChecks.AsNoTracking()
            .Where(c => c.Period == query.Period && ids.Contains(c.PfaRegistrationId))
            .ToDictionaryAsync(c => c.PfaRegistrationId, cancellationToken);
        List<DeclarationSummaries.CurrentVersion> versions = await DeclarationSummaries.CurrentVersionsAsync(db, query.Period, ids, cancellationToken);
        var settings = TaxEngineSettings.ForPeriod(await TaxRuleSet.LoadAsync(db, cancellationToken), query.Period);

        // QA 15: starea lunii e cea de acum (documentele se pot fi schimbat de la ultima procesare).
        var live = pfas.ToDictionary(pfa => pfa.Id, pfa => PreCheck.Evaluate(pfa, data, settings));
        List<OverviewRow> rows = [.. pfas.Select(pfa =>
        {
            PfaMonthCheck? check = checks.GetValueOrDefault(pfa.Id);
            PreCheckResult now = live[pfa.Id];
            IReadOnlyList<DeclarationSummary> summaries = DeclarationSummaries.For(
                pfa, query.Period, check, versions, () => MonthlyTaxEngine.Calculate(data.TaxInput(pfa.Id, settings)));
            return new OverviewRow(
                pfa.Id,
                pfa.Name,
                pfa.Cui,
                check is null ? PfaMonthStatus.NotProcessed : now.Status,
                check is null ? [] : [.. now.Reasons],
                Figures(data, pfa.Id, Platform.Bolt),
                Figures(data, pfa.Id, Platform.Uber),
                summaries.ToDictionary(
                    summary => summary.Type,
                    summary => new DeclarationCell(summary.DeclarationId, summary.CurrentVersionId, summary.Status, summary.Amount)));
        })];

        int Count(PfaMonthStatus status) => rows.Count(row => row.Status == status);
        return new PeriodOverview(
            query.Period,
            new PeriodStats(
                rows.Count,
                Count(PfaMonthStatus.Ready),
                Count(PfaMonthStatus.NeedsReview),
                // Documentele lipsă se numără și la lunile neprocesate încă.
                live.Values.Count(result => result.Status == PfaMonthStatus.MissingDocuments),
                Count(PfaMonthStatus.NotProcessed)),
            rows,
            alerts);
    }

    /// <summary>Venitul din raport și comisionul din factură (sau din raport), dacă PFA-ul lucrează cu platforma.</summary>
    private static PlatformMonthFigures? Figures(MonthData data, Guid pfaId, Platform platform)
    {
        if (data.PlatformsOf(pfaId) is { } platforms && !platforms.Contains(platform))
        {
            return null;
        }

        List<MonthDocument> documents = [.. data.DocumentsOf(pfaId).Where(d => d.Document.Platform == platform)];
        DocumentExtraction? report = documents.FirstOrDefault(d => d.Document.DocumentType == PlatformDocumentType.PlatformReport)?.Extraction;
        DocumentExtraction? invoice = documents.FirstOrDefault(d => d.Document.DocumentType == PlatformDocumentType.CommissionInvoice)?.Extraction;
        return new PlatformMonthFigures(report?.Amount, invoice?.CommissionAmount ?? report?.CommissionAmount);
    }
}

/// <summary><c>GET /accounting/pfas/{pfaId}/declarations?period=</c> — D100, D301, D390.</summary>
public sealed record ListDeclarationsQuery(Guid PfaId, string Period) : IQuery<IReadOnlyList<DeclarationSummary>>;

internal sealed class ListDeclarationsQueryHandler(IApplicationDbContext db)
    : IQueryHandler<ListDeclarationsQuery, IReadOnlyList<DeclarationSummary>>
{
    public async Task<Result<IReadOnlyList<DeclarationSummary>>> Handle(ListDeclarationsQuery query, CancellationToken cancellationToken)
    {
        if (!Documents.PlatformDocumentSupport.IsValidPeriod(query.Period))
        {
            return Result.Failure<IReadOnlyList<DeclarationSummary>>(AccountingErrors.InvalidPeriod);
        }

        var registration = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == query.PfaId)
            .Select(p => new { p.Id, p.LegalName, p.HolderName, p.FullName, p.Cui, p.User.FirstName, p.User.LastName })
            .SingleOrDefaultAsync(cancellationToken);
        if (registration is null)
        {
            return Result.Failure<IReadOnlyList<DeclarationSummary>>(AccountingErrors.PfaNotFound);
        }

        var pfa = new ScopePfa(registration.Id, PfaNames.Of(registration.LegalName, registration.HolderName, registration.FullName, registration.FirstName, registration.LastName), registration.Cui ?? string.Empty);
        PfaMonthCheck? check = await db.PfaMonthChecks.AsNoTracking()
            .SingleOrDefaultAsync(c => c.PfaRegistrationId == pfa.Id && c.Period == query.Period, cancellationToken);
        List<DeclarationSummaries.CurrentVersion> versions = await DeclarationSummaries.CurrentVersionsAsync(db, query.Period, [pfa.Id], cancellationToken);
        MonthData? data = null;
        if (check?.Status == PfaMonthStatus.Ready)
        {
            // Previzualizarea D100 folosește deciziile de acum: un certificat de rezidență pus între timp contează imediat.
            await NonResident.NonResidentSync.SyncAsync(db, pfa.Id, cancellationToken);
            data = await MonthData.LoadAsync(db, query.Period, [pfa.Id], cancellationToken);
        }

        var settings = TaxEngineSettings.ForPeriod(await TaxRuleSet.LoadAsync(db, cancellationToken), query.Period);

        return Result.Success(DeclarationSummaries.For(pfa, query.Period, check, versions, () => MonthlyTaxEngine.Calculate(data!.TaxInput(pfa.Id, settings))));
    }
}
