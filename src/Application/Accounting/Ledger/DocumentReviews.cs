using Application.Abstractions.Data;
using Application.Accounting.Registers;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Ledger;

/// <summary>
/// Legătura dintre un document încărcat și plata lui: documentul care justifică deja o plată intrată în
/// calcul nu mai e „de verificat”, iar cel ținut pe loc spune de ce.
/// </summary>
internal static class DocumentReviews
{
    /// <summary>Documentele care justifică deja o plată luată în calcul.</summary>
    public static IQueryable<Guid> SettledDocumentIds(IApplicationDbContext db) =>
        db.LedgerEntries
            .Where(e => e.SourceDocumentId != null && e.Amount != 0 && e.StornoOfEntryId == null &&
                        (e.ReconciliationStatus == ReconciliationStatus.Matched || e.ReconciliationStatus == ReconciliationStatus.Partial))
            .Select(e => e.SourceDocumentId!.Value);

    /// <summary>De ce așteaptă plățile un om, pe scurt: alt CUI de client pe document sau document respins.</summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> ReasonsAsync(
        IApplicationDbContext db, IReadOnlyCollection<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        List<LedgerEntry> held = [.. entries.Where(e => RjipExplanations.ExceptionOf(e) == RegisterExceptionKind.DocumentToReview)];
        if (held.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        List<Guid> documentIds = [.. held.Select(e => e.SourceDocumentId!.Value).Distinct()];
        List<Guid> pfaIds = [.. held.Select(e => e.PfaRegistrationId).Distinct()];
        ILookup<Guid, ExpenseDocument> read = (await db.ExpenseDocuments.AsNoTracking()
            .Where(d => documentIds.Contains(d.DocumentId))
            .ToListAsync(cancellationToken)).ToLookup(d => d.DocumentId);
        HashSet<Guid> rejected = [.. await db.Documents.AsNoTracking()
            .Where(d => documentIds.Contains(d.Id) && d.Status == DocumentStatus.Rejected)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken)];
        Dictionary<Guid, string?> cuis = await db.PfaRegistrations.AsNoTracking()
            .Where(p => pfaIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.Cui, cancellationToken);

        return held.ToDictionary(e => e.Id, e =>
        {
            if (rejected.Contains(e.SourceDocumentId!.Value))
            {
                return "Document respins.";
            }

            string? cui = cuis.GetValueOrDefault(e.PfaRegistrationId);
            ExpenseDocument? document = read[e.SourceDocumentId.Value].FirstOrDefault();
            return ReceiptSplit.OtherBuyer(document?.BeneficiaryCui, cui, document?.MerchantCui) is { } other
                ? $"Pe document e CUI-ul de client {other}, al PFA-ului e {ReceiptSplit.Digits(cui)}."
                : "Documentul așteaptă aprobarea.";
        });
    }
}
