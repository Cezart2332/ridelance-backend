using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.Accounting;
using Domain.Banking;
using Domain.Documents;
using Domain.Expenses;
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
    public const string Version = "registre-ca-la-carte-v7";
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
        await FixPublicFeesAsync(context, cancellationToken);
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

        await ReleaseReadableDocumentsAsync(pfa.Id, context.ClosedPeriods, context.Rules, cancellationToken);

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
    /// Plățile la A.R.R., primărie, ONRC trecute „Service auto” pentru că în detalii scrie „Persoana Fizica
    /// Autorizata”: categoria venea din formularul precompletat, deci se corectează și pe cele aprobate, cu
    /// fișa documentului și cu ce s-a învățat pe furnizor.
    /// </summary>
    private async Task FixPublicFeesAsync(LedgerImportContext context, CancellationToken cancellationToken)
    {
        if (context.Rules.Categories.All(c => c.Category != DeductibilityService.PublicFeeCategory))
        {
            return;
        }

        List<SupplierCategoryRule> learned = await db.SupplierCategoryRules
            .Where(r => r.PfaRegistrationId == context.PfaId && r.Category == DeductibilityService.CarServiceCategory)
            .ToListAsync(cancellationToken);
        foreach (SupplierCategoryRule rule in learned.Where(r => CounterpartyRules.IsPublicFeeInstitution(r.NameKey, null, context.Options)))
        {
            rule.Category = DeductibilityService.PublicFeeCategory;
        }

        List<string> closed = [.. context.ClosedPeriods];
        List<LedgerEntry> entries = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == context.PfaId && e.TransactionType == LedgerTransactionType.Expense &&
                        e.Category == DeductibilityService.CarServiceCategory && e.Amount != 0 && e.Status != LedgerEntryStatus.Locked &&
                        !e.ClosedPeriodFlag && !closed.Contains(e.AccountingPeriod) && e.StornoOfEntryId == null && e.CorrectsEntryId == null)
            .ToListAsync(cancellationToken);
        entries.RemoveAll(e => !CounterpartyRules.IsPublicFeeInstitution(e.Counterparty, e.Description, context.Options));
        List<Guid> documents = [.. entries.Select(e => e.SourceDocumentId).OfType<Guid>()];
        List<DeductibleExpense> sheets = await db.DeductibleExpenses
            .Where(e => e.PfaRegistrationId == context.PfaId && documents.Contains(e.DocumentId))
            .ToListAsync(cancellationToken);
        foreach (LedgerEntry entry in entries)
        {
            var before = new { entry.Category, entry.DeductiblePercent, entry.DeductibleAmount };
            entry.Category = DeductibilityService.PublicFeeCategory;
            DeductibilityService.Resolve(entry, context.Rules);
            foreach (DeductibleExpense sheet in sheets.Where(s => s.DocumentId == entry.SourceDocumentId))
            {
                sheet.CatalogCategory = DeductibilityService.PublicFeeCategory;
                sheet.DeductibleLabel = $"{entry.DeductiblePercent:0.##}%";
            }

            AccountingAudit.Record(db, context.PfaId, nameof(LedgerEntry), entry.Id, "REBUILD_RECLASSIFY", before,
                new { entry.Category, entry.DeductiblePercent, entry.DeductibleAmount }, Version, null);
        }
    }

    /// <summary>
    /// Cheltuielile cu document ținute cu 0 în REF fără motiv: documentul e aprobat de un om, CUI-ul de client
    /// era citit greșit sau plata a fost trecută „fără document” la clasificare, deși îl avea. Furnizorul
    /// cunoscut își aduce categoria. Cele cu alt CUI, dovedit, și cele respinse rămân de verificat.
    /// </summary>
    private async Task ReleaseReadableDocumentsAsync(Guid pfaId, IEnumerable<string> closedPeriods, LedgerRules rules, CancellationToken cancellationToken)
    {
        List<string> closed = [.. closedPeriods];
        List<LedgerEntry> held = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfaId && e.TransactionType == LedgerTransactionType.Expense &&
                        (e.ReconciliationStatus == ReconciliationStatus.NeedsReview || e.ReconciliationStatus == ReconciliationStatus.Unmatched) &&
                        e.Status != LedgerEntryStatus.Locked && e.Amount != 0 && e.StornoOfEntryId == null &&
                        e.SourceDocumentId != null && !e.ClosedPeriodFlag && !closed.Contains(e.AccountingPeriod))
            .ToListAsync(cancellationToken);
        if (held.Count == 0)
        {
            return;
        }

        List<Guid> ids = [.. held.Select(e => e.SourceDocumentId!.Value)];
        var documents = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id))
            .Select(d => new { d.Id, d.Status, d.Category })
            .ToDictionaryAsync(d => d.Id, cancellationToken);
        ILookup<Guid, ExpenseDocument> read = (await db.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfaId && ids.Contains(d.DocumentId))
            .ToListAsync(cancellationToken)).ToLookup(d => d.DocumentId);
        string? cui = await db.PfaRegistrations.Where(p => p.Id == pfaId).Select(p => p.Cui).SingleOrDefaultAsync(cancellationToken);
        foreach (LedgerEntry entry in held)
        {
            var file = documents.GetValueOrDefault(entry.SourceDocumentId!.Value);
            ExpenseDocument? document = read[entry.SourceDocumentId.Value].FirstOrDefault();

            // Fișierele încărcate din contabilitate se salvează direct „Verified”: doar la bonul clientului starea e a unui om.
            bool approved = file is { Status: DocumentStatus.Verified, Category: DocumentCategory.Cheltuiala };
            string? category = entry.Category ?? DeductibilityService.Classify(rules.Categories, entry.Date, entry.Counterparty, entry.Description)?.Category;
            ReconciliationStatus confidence = file?.Status == DocumentStatus.Rejected
                ? ReconciliationStatus.NeedsReview
                : ReceiptSplit.Confidence(document?.BeneficiaryCui, cui, category, document?.MerchantCui, approved);
            if (confidence == entry.ReconciliationStatus && category == entry.Category)
            {
                continue;
            }

            var before = new { entry.Status, entry.ReconciliationStatus, entry.Category };
            entry.ReconciliationStatus = confidence;
            entry.Category = category;
            DeductibilityService.Resolve(entry, rules);
            if (entry.Status == LedgerEntryStatus.NeedsReview && confidence == ReconciliationStatus.Matched)
            {
                entry.Status = approved ? LedgerEntryStatus.Verified : LedgerEntryStatus.AutoImported;
            }

            AccountingAudit.Record(db, pfaId, nameof(LedgerEntry), entry.Id, "REBUILD_DOCUMENT", before, new { entry.Status, entry.ReconciliationStatus, entry.Category }, Version, null);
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
