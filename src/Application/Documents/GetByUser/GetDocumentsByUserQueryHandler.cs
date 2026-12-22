using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Ledger;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Documents.GetByUser;

internal sealed class GetDocumentsByUserQueryHandler(IApplicationDbContext context)
    : IQueryHandler<GetDocumentsByUserQuery, List<DocumentSummary>>
{
    public async Task<Result<List<DocumentSummary>>> Handle(
        GetDocumentsByUserQuery query,
        CancellationToken cancellationToken)
    {
        List<DocumentSummary> documents = await context.Documents
            .AsNoTracking()
            // Bonul scos ca duplicat nu se mai arată; celelalte acte înlocuite rămân în dosar.
            .Where(d => d.UserId == query.UserId &&
                        !(d.IsSuperseded && (d.Category == DocumentCategory.Cheltuiala || d.Origin == DocumentOrigin.AccountingUpload)))
            .OrderByDescending(d => d.UploadedAtUtc)
            .Select(d => new DocumentSummary(
                d.Id,
                d.OriginalFileName,
                d.ContentType,
                d.Category.ToString(),
                d.Status.ToString(),
                d.FileSize,
                d.UploadedAtUtc,
                d.ExpiresAtUtc,
                d.AiStatus.ToString(),
                d.AiSummary,
                d.AiDetectedType,
                d.AiExtractedExpiresAtUtc,
                d.AiRequiresManualReview,
                d.Origin.ToString(),
                d.Origin == DocumentOrigin.UserUpload || d.Origin == DocumentOrigin.AdminUpload,
                d.ReviewNote,
                // Ultima proiecție: EF o evaluează în proces, deci împărțirea pe rânduri e permisă.
                AiVerification.ReviewReasons.Split(d.AiSuspicionReasons),
                d.IsSuperseded,
                d.DocumentNumber,
                null))
            .ToListAsync(cancellationToken);

        List<LedgerEntry> payments = await context.LedgerEntries
            .AsNoTracking()
            .Where(e => e.SourceDocumentId != null && e.Amount != 0 && e.StornoOfEntryId == null &&
                        context.Documents.Any(d => d.Id == e.SourceDocumentId && d.UserId == query.UserId))
            .OrderBy(e => e.Date)
            .ToListAsync(cancellationToken);
        if (payments.Count == 0)
        {
            return documents;
        }

        IReadOnlyDictionary<Guid, string> reasons = await DocumentReviews.ReasonsAsync(context, payments, cancellationToken);
        ILookup<Guid, LedgerEntry> byDocument = payments.ToLookup(e => e.SourceDocumentId!.Value);
        // Nota justificativă urmează plata bonului ei.
        var notes = await context.DeductibleExpenses.AsNoTracking()
            .Where(e => e.UserId == query.UserId && e.AnnexOfDocumentId != null)
            .Select(e => new { e.DocumentId, Receipt = e.AnnexOfDocumentId!.Value })
            .ToListAsync(cancellationToken);
        var receiptOf = notes.DistinctBy(n => n.DocumentId).ToDictionary(n => n.DocumentId, n => n.Receipt);
        return documents.Select(document => byDocument[receiptOf.GetValueOrDefault(document.Id, document.Id)].FirstOrDefault() is { } payment
            ? document with
            {
                Expense = new DocumentExpense(
                    payment.Id, payment.Date, payment.Amount, payment.Counterparty,
                    payment.ReconciliationStatus is ReconciliationStatus.Matched or ReconciliationStatus.Partial, reasons.GetValueOrDefault(payment.Id)),
            }
            : document).ToList();
    }
}
