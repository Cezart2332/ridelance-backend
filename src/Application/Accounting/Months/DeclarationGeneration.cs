using Application.Abstractions.Anaf;
using Application.Abstractions.Data;
using Application.Accounting.Contracts;
using Application.Accounting.Declarations;
using Application.Accounting.Tax;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Months;

/// <summary>O intrare din istoricul de status al unei versiuni (coloana <c>status_history_json</c>).</summary>
internal sealed record StatusHistoryRecord(DeclarationStatus? From, DeclarationStatus To, DateTime At, Guid? ByUserId, string? Note);

/// <summary>
/// Generarea declarațiilor unei luni pentru un PFA gata (spec contabilitate B3): calculul, apoi
/// câte o <see cref="Declaration"/> cu versiunea 1 în <c>GENERATED</c> pentru fiecare tip aplicabil,
/// cu snapshot-ul intrărilor și al calculului, și XML-ul după schema ANAF a perioadei (B4).
/// </summary>
internal static class DeclarationGeneration
{
    /// <summary>Întoarce dacă a reușit și mesajul pentru rezumatul jobului.</summary>
    public static async Task<(bool Ok, string Message)> GenerateAsync(
        IApplicationDbContext db,
        DeclarationFiles files,
        ScopePfa pfa,
        MonthData data,
        TaxEngineSettings settings,
        Guid? userId,
        CancellationToken cancellationToken)
    {
        if (!MonthlyDeclarationPeriod.IsCompleted(data.Period, DateTime.UtcNow))
        {
            return (false, MonthlyDeclarationPeriod.Message);
        }

        // Idempotență pe tip: o declarație existentă nu se recreează; una amânată (D100 până la
        // confirmarea regulii, F23) se generează la rularea următoare.
        HashSet<DeclarationType> existing = [.. await db.Declarations
            .Where(d => d.PfaRegistrationId == pfa.Id && d.Period == data.Period)
            .Select(d => d.Type)
            .ToListAsync(cancellationToken)];

        PreCheckResult check = PreCheck.Evaluate(pfa, data, settings);
        await PreCheck.SaveAsync(db, pfa.Id, data.Period, check, cancellationToken);
        if (!check.IsReady)
        {
            return (false, $"Nu mai e gata: {(check.Reasons.Count > 0 ? check.Reasons[0] : string.Empty)}");
        }

        PfaTaxInput input = data.TaxInput(pfa.Id, settings);
        TaxResult result = MonthlyTaxEngine.Calculate(input);
        if (result.IsBlocked)
        {
            return (false, result.BlockingReasons[0]);
        }

        List<AnafDeclarationSchema> schemas = await db.AnafDeclarationSchemas.AsNoTracking().ToListAsync(cancellationToken);
        AnafTaxpayer? taxpayer = await files.DeclarantAsync(pfa.Id, cancellationToken, data.Period);
        var generated = new List<string>();
        var waiting = new List<string>();
        foreach (DeclarationCalculation calculation in result.Declarations.Values.Where(c => c.Applicable && !existing.Contains(c.Type)))
        {
            if (calculation.IsBlocked)
            {
                waiting.Add($"{calculation.Type} așteaptă: {calculation.Blockers![0]}");
                continue;
            }

            var declaration = new Declaration { Id = Guid.NewGuid(), PfaRegistrationId = pfa.Id, Period = data.Period, Type = calculation.Type };
            var version = new DeclarationVersion
            {
                Id = Guid.NewGuid(),
                DeclarationId = declaration.Id,
                VersionNo = 1,
                Kind = DeclarationVersionKind.Initial,
                Status = DeclarationStatus.Generated,
                StatusHistoryJson = AccountingJson.Serialize(new[] { new StatusHistoryRecord(null, DeclarationStatus.Generated, DateTime.UtcNow, userId, taxpayer?.NoteWith(null)) }),
                CreatedByUserId = userId,
                CreatedAtUtc = DateTime.UtcNow,
            };

            db.Declarations.Add(declaration);
            db.DeclarationVersions.Add(version);
            await DeclarationContent.ApplyAsync(db, files, declaration, version, new DeclarationDraft(input, calculation), taxpayer, schemas, null, cancellationToken);

            AccountingAudit.Record(
                db, pfa.Id, nameof(DeclarationVersion), version.Id, "GENERATE", null,
                new { type = calculation.Type, period = data.Period, amount = calculation.Total }, null, userId);
            generated.Add($"{calculation.Type} {AccountingJson.Amount(calculation.Total)} lei");
        }

        string summary = "Nicio declarație aplicabilă.";
        if (generated.Count > 0)
        {
            summary = $"Generate: {string.Join(", ", generated)}.";
        }
        else if (existing.Count > 0)
        {
            summary = "Declarațiile existau deja.";
        }

        return (true, waiting.Count > 0 ? $"{summary} {string.Join(" ", waiting)}" : summary);
    }
}

/// <summary>Rezumatul declarațiilor unei luni: din versiunea curentă sau, fără declarație, din pre-check.</summary>
internal static class DeclarationSummaries
{
    /// <summary>Versiunea curentă (cea mai mare) a fiecărei declarații.</summary>
    internal sealed record CurrentVersion(Guid DeclarationId, Guid PfaId, DeclarationType Type, Guid VersionId, int VersionNo, DeclarationVersionKind Kind, DeclarationStatus Status, decimal Amount);

    public static async Task<List<CurrentVersion>> CurrentVersionsAsync(IApplicationDbContext db, string period, IReadOnlyCollection<Guid> pfaIds, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. pfaIds];
        return await db.DeclarationVersions
            .AsNoTracking()
            .Where(v => v.Declaration.Period == period && ids.Contains(v.Declaration.PfaRegistrationId))
            .Where(v => v.VersionNo == v.Declaration.Versions.Max(other => other.VersionNo))
            .Select(v => new CurrentVersion(v.DeclarationId, v.Declaration.PfaRegistrationId, v.Declaration.Type, v.Id, v.VersionNo, v.Kind, v.Status, v.Amount))
            .ToListAsync(cancellationToken);
    }

    public static IReadOnlyList<DeclarationSummary> For(
        ScopePfa pfa,
        string period,
        PfaMonthCheck? check,
        IEnumerable<CurrentVersion> versions,
        Func<TaxResult> preview)
    {
        List<CurrentVersion> own = [.. versions.Where(v => v.PfaId == pfa.Id)];
        List<string> reasons = check is null ? [] : AccountingJson.Deserialize<List<string>>(check.ReasonsJson, []);
        TaxResult? calculated = null;

        return [.. DeclarationTypes.Monthly.Select(type =>
        {
            CurrentVersion? version = own.FirstOrDefault(v => v.Type == type);
            if (version is not null)
            {
                return new DeclarationSummary(version.DeclarationId, pfa.Id, period, type, version.Status, version.Amount, version.VersionId, version.VersionNo, version.Kind, []);
            }

            if (check is null || own.Count > 0 && check.Status != PfaMonthStatus.Ready)
            {
                // Neprocesat, sau luna generată fără declarația acestui tip (neaplicabilă).
                DeclarationStatus? status = own.Count > 0 ? DeclarationStatus.NotApplicable : null;
                return new DeclarationSummary(null, pfa.Id, period, type, status, null, null, null, null, []);
            }

            switch (check.Status)
            {
                case PfaMonthStatus.MissingDocuments:
                    return new DeclarationSummary(null, pfa.Id, period, type, DeclarationStatus.BlockedMissingDocuments, null, null, null, null, reasons);
                case PfaMonthStatus.NeedsReview:
                    return new DeclarationSummary(null, pfa.Id, period, type, DeclarationStatus.BlockedNeedsReview, null, null, null, null, reasons);
                default:
                    // Gata, încă negenerată: suma e previzualizarea pe regulile de azi.
                    calculated ??= preview();
                    DeclarationCalculation calculation = calculated.Declarations[type];
                    if (calculation is { Applicable: true, IsBlocked: true })
                    {
                        return new DeclarationSummary(null, pfa.Id, period, type, DeclarationStatus.BlockedNeedsReview, null, null, null, null, calculation.Blockers!);
                    }

                    return calculation.Applicable
                        ? new DeclarationSummary(null, pfa.Id, period, type, DeclarationStatus.Draft, calculation.Total, null, null, null, [])
                        : new DeclarationSummary(null, pfa.Id, period, type, DeclarationStatus.NotApplicable, null, null, null, null, []);
            }
        })];
    }
}
