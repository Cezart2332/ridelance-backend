using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.Accounting;
using Domain.Banking;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>
/// Refacerea registrelor unui PFA cu regulile curente (plan registre ca la carte): lunile deschise se
/// reconstruiesc din fapte (extrasul și documentele). Ce a decis un om (înregistrări verificate,
/// asocieri cu facturi sau documente, declarații) și lunile închise rămân cum sunt.
/// </summary>
public sealed record RebuildLedgerCommand(Guid PfaId) : ICommand<LedgerRebuildResult>
{
    /// <summary>
    /// Versiunea regulilor. O refacere rulează o singură dată pe versiune și PFA; o versiune nouă (reguli
    /// noi) le reface din nou la următorul deploy.
    /// </summary>
    public const string Version = "registre-ca-la-carte-v4";
}

/// <param name="Skipped">PFA-ul nu are registre ținute de noi (PFAlone) sau a fost deja refăcut cu această versiune.</param>
public sealed record LedgerRebuildResult(bool Skipped, int Reclassified, IReadOnlyList<LedgerImportResult> Imported);

internal sealed class RebuildLedgerCommandHandler(
    IApplicationDbContext db,
    IEnumerable<ILedgerSource> sources,
    IOptions<AccountingOptions> options)
    : ICommandHandler<RebuildLedgerCommand, LedgerRebuildResult>
{
    private const string Version = RebuildLedgerCommand.Version;

    public const string AuditAction = "REGISTERS_REBUILD";

    public async Task<Result<LedgerRebuildResult>> Handle(RebuildLedgerCommand command, CancellationToken cancellationToken)
    {
        var pfa = await db.PfaRegistrations.AsNoTracking()
            .Where(p => p.Id == command.PfaId)
            .Select(p => new { p.Id, p.UserId })
            .SingleOrDefaultAsync(cancellationToken);
        if (pfa is null)
        {
            return Result.Failure<LedgerRebuildResult>(AccountingErrors.PfaNotFound);
        }

        string entityId = pfa.Id.ToString();
        if (await db.AuditLogs.AnyAsync(a => a.Entity == "PfaRegistration" && a.EntityId == entityId && a.Action == AuditAction && a.Reason == Version, cancellationToken))
        {
            return new LedgerRebuildResult(true, 0, []);
        }

        LedgerImportContext? context = await RunLedgerImportCommandHandler.ContextAsync(db, pfa.Id, pfa.UserId, options.Value, cancellationToken);
        if (context is null)
        {
            return new LedgerRebuildResult(true, 0, []);
        }

        await ReleasePendingProposalsAsync(pfa.Id, cancellationToken);
        int reclassified = await ReclassifyBankEntriesAsync(context, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var imported = new List<LedgerImportResult>();
        foreach (ILedgerSource source in sources.OrderBy(s => s.Order))
        {
            imported.Add(await source.ImportAsync(context, cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
        }

        await SupplierCategories.ApplyAsync(db, pfa.Id, context.Rules, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await InvoiceCategories.ApplyAsync(db, pfa.Id, context.Rules, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        AccountingAudit.Record(db, pfa.Id, "PfaRegistration", pfa.Id, AuditAction, null,
            new { reclassified, imported = imported.Select(r => new { r.Source, r.Created, r.Updated }) }, Version, null);
        await db.SaveChangesAsync(cancellationToken);
        return new LedgerRebuildResult(false, reclassified, imported);
    }

    /// <summary>
    /// Propunerile vechi „bonul ↔ plata din bancă” care așteptau un răspuns țineau tranzacția în afara
    /// registrului. Se închid: tranzacția intră în registru, iar legătura o face acum potrivirea automată.
    /// </summary>
    private async Task ReleasePendingProposalsAsync(Guid pfaId, CancellationToken cancellationToken)
    {
        List<LedgerMatchProposal> pending = await db.LedgerMatchProposals
            .Where(p => p.PfaRegistrationId == pfaId && p.Accepted == null)
            .ToListAsync(cancellationToken);
        foreach (LedgerMatchProposal proposal in pending)
        {
            proposal.Accepted = false;
            proposal.ResolvedAtUtc = DateTime.UtcNow;
            AccountingAudit.Record(db, pfaId, nameof(LedgerMatchProposal), proposal.Id, "REBUILD_RELEASE", null, null, Version, null);
        }
    }

    /// <summary>
    /// Plățile și încasările din bancă ale lunilor deschise, neatinse de om, se clasifică din nou, ca și cum
    /// ar veni azi din extras: comisioanele băncii, taxele la instituții (nu ANAF), banii de la rude,
    /// categoria după comerciant, explicația curată la Bolt și Uber.
    /// </summary>
    private async Task<int> ReclassifyBankEntriesAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        List<string> closed = [.. context.ClosedPeriods];
        List<LedgerEntry> entries = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == context.PfaId &&
                        e.BankTransactionId != null &&
                        (e.Source == LedgerSource.Bank || e.Source == LedgerSource.Bolt || e.Source == LedgerSource.Uber) &&
                        (e.Status == LedgerEntryStatus.AutoImported || e.Status == LedgerEntryStatus.NeedsReview) &&
                        !e.ClosedPeriodFlag &&
                        !closed.Contains(e.AccountingPeriod) &&
                        e.SourceDocumentId == null &&
                        e.EFacturaMessageId == null &&
                        e.SettlementGroupId == null &&
                        e.StornoOfEntryId == null &&
                        e.CorrectsEntryId == null &&
                        e.PersonalAmount == 0 &&
                        e.FixedAssetReview == FixedAssetReview.None)
            .ToListAsync(cancellationToken);
        if (entries.Count == 0)
        {
            return 0;
        }

        List<Guid> ids = [.. entries.Select(e => e.BankTransactionId!.Value)];
        Dictionary<Guid, BankTransaction> transactions = await db.BankTransactions.AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, cancellationToken);
        PfaIdentity identity = await BankLedgerSource.IdentityAsync(db, context, cancellationToken);
        List<CounterpartyClassificationRule> learned = await db.CounterpartyClassificationRules.AsNoTracking()
            .Where(r => r.PfaRegistrationId == context.PfaId)
            .ToListAsync(cancellationToken);

        int changed = 0;
        foreach (LedgerEntry entry in entries)
        {
            if (!transactions.TryGetValue(entry.BankTransactionId!.Value, out BankTransaction? transaction) ||
                (transaction.BookingDate ?? transaction.ValueDate) is null)
            {
                continue;
            }

            LedgerEntry fresh = BankLedgerSource.Entry(context, identity, transaction, learned);
            if (fresh.Source != entry.Source || fresh.Amount != entry.Amount)
            {
                continue;
            }

            DeductibilityService.Resolve(fresh, context.Rules);
            var before = new { entry.TransactionType, entry.Category, entry.ProposedClassification, entry.Status, entry.ReconciliationStatus, entry.Description, entry.Counterparty };
            if (entry.TransactionType == fresh.TransactionType && entry.Category == fresh.Category && entry.ProposedClassification == fresh.ProposedClassification &&
                entry.Status == fresh.Status && entry.ReconciliationStatus == fresh.ReconciliationStatus && entry.Description == fresh.Description &&
                entry.Counterparty == fresh.Counterparty)
            {
                continue;
            }

            entry.TransactionType = fresh.TransactionType;
            entry.Category = fresh.Category;
            entry.ProposedClassification = fresh.ProposedClassification;
            entry.Status = fresh.Status;
            entry.ReconciliationStatus = fresh.ReconciliationStatus;
            entry.Description = fresh.Description;
            entry.Counterparty = fresh.Counterparty;
            DeductibilityService.Resolve(entry, context.Rules);
            AccountingAudit.Record(db, context.PfaId, nameof(LedgerEntry), entry.Id, "REBUILD_RECLASSIFY", before,
                new { entry.TransactionType, entry.Category, entry.ProposedClassification, entry.Status, entry.ReconciliationStatus, entry.Description, entry.Counterparty }, Version, null);
            changed++;
        }

        return changed;
    }
}
