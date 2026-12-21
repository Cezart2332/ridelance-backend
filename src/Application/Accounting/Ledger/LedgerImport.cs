using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>
/// Importul ledger-ului unui PFA: rulează sursele în ordine (bancă, platforme, Oblio) și salvează
/// după fiecare. Rulat zilnic de job, pentru toate PFA-urile active (B6); pentru un dosar inactiv,
/// doar operațiunile de până la încheierea colaborării (B8).
/// </summary>
public sealed record RunLedgerImportCommand(Guid PfaId) : ICommand<IReadOnlyList<LedgerImportResult>>;

internal sealed class RunLedgerImportCommandHandler(
    IApplicationDbContext db,
    IEnumerable<ILedgerSource> sources,
    IOptions<AccountingOptions> options)
    : ICommandHandler<RunLedgerImportCommand, IReadOnlyList<LedgerImportResult>>
{
    public async Task<Result<IReadOnlyList<LedgerImportResult>>> Handle(RunLedgerImportCommand command, CancellationToken cancellationToken)
    {
        var pfa = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == command.PfaId)
            .Select(p => new { p.Id, p.UserId })
            .SingleOrDefaultAsync(cancellationToken);
        if (pfa is null)
        {
            return Result.Failure<IReadOnlyList<LedgerImportResult>>(AccountingErrors.PfaNotFound);
        }

        // PFAlone își completează singur registrele: nimic nu intră automat în ele.
        LedgerImportContext? context = await ContextAsync(db, pfa.Id, pfa.UserId, options.Value, cancellationToken);
        if (context is null)
        {
            return Result.Success<IReadOnlyList<LedgerImportResult>>([]);
        }

        var results = new List<LedgerImportResult>();
        foreach (ILedgerSource source in sources.OrderBy(s => s.Order))
        {
            results.Add(await source.ImportAsync(context, cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
        }

        // D4: cheltuielile noi fără categorie primesc categoria învățată a furnizorului.
        if (await SupplierCategories.ApplyAsync(db, context.PfaId, context.Rules, cancellationToken) > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        // Ce s-a cumpărat scrie pe factura din SPV: categoria ei bate ghicitul după numele comerciantului.
        if (await InvoiceCategories.ApplyAsync(db, context.PfaId, context.Rules, cancellationToken) > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        // Controlul la fiecare rulare (tieout): ce nu e exact într-un loc apare imediat, nu abia la închiderea lunii.
        IReadOnlyList<string> control = await ControlAsync(db, context, DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken);
        if (control.Count > 0 && results.Count > 0)
        {
            LedgerImportResult last = results[^1];
            results[^1] = last with { Notes = [.. last.Notes, .. control.Select(v => $"Control: {v}")] };
        }

        return results;
    }

    /// <summary>Invariantul registrelor pe luna curentă și cea trecută, dacă sunt deschise.</summary>
    internal static async Task<IReadOnlyList<string>> ControlAsync(
        IApplicationDbContext db, LedgerImportContext context, DateOnly today, CancellationToken cancellationToken)
    {
        var start = new DateOnly(today.Year, today.Month, 1);
        start = start.AddMonths(-1);
        if (context.ClosedPeriods.Contains(LedgerSupport.PeriodOf(start)))
        {
            start = start.AddMonths(1);
        }

        return context.ClosedPeriods.Contains(LedgerSupport.PeriodOf(today))
            ? []
            : await LedgerConsistency.ViolationsAsync(db, context, start, today, cancellationToken);
    }

    /// <summary>
    /// Ce știe importul despre PFA: de când și până când se importă (colaborarea contabilă, B8), regulile și
    /// lunile închise. Fără context pentru PFAlone, care își ține singur registrele.
    /// </summary>
    internal static async Task<LedgerImportContext?> ContextAsync(
        IApplicationDbContext db, Guid pfaId, Guid userId, AccountingOptions options, CancellationToken cancellationToken)
    {
        if (await Payments.PlanAccess.ManagesOwnBooksAsync(db, userId, cancellationToken))
        {
            return null;
        }

        // Doar o colaborare înregistrată limitează importul: de la începutul ei și, după inactivare,
        // până la data încheierii (B8). Fără rând, se importă tot istoricul disponibil.
        PfaAccountingEngagement? engagement = await Pfas.PfaEngagements.LatestAsync(db, pfaId, cancellationToken);
        DateOnly? from = engagement?.StartDate;
        DateOnly? to = engagement?.Status == EngagementStatus.Inactive ? engagement.EndDate : null;

        return new LedgerImportContext(
            pfaId,
            userId,
            from,
            await LedgerSupport.RulesAsync(db, pfaId, cancellationToken),
            await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken),
            options,
            to);
    }
}

/// <summary>PFA-urile pe care importul zilnic le parcurge: cele din scope-ul contabil al lunii.</summary>
public sealed record ListLedgerImportPfasQuery(string Period) : IQuery<IReadOnlyList<Guid>>;

internal sealed class ListLedgerImportPfasQueryHandler(IApplicationDbContext db) : IQueryHandler<ListLedgerImportPfasQuery, IReadOnlyList<Guid>>
{
    public async Task<Result<IReadOnlyList<Guid>>> Handle(ListLedgerImportPfasQuery query, CancellationToken cancellationToken) =>
        (await Months.AccountingScope.InPeriodAsync(db, query.Period, cancellationToken)).Select(pfa => pfa.Id).ToList();
}
