using System.Linq.Expressions;
using System.Text.Json.Serialization;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>Părțile tabului „Cheltuieli”. Fiecare înregistrare e în exact una.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<LedgerView>))]
public enum LedgerView
{
    /// <summary>Cheltuieli plătite care n-au încă documentul justificativ.</summary>
    Unlinked = 0,

    /// <summary>Cheltuieli cu document sau care nu cer unul în plus (de ex. comisionul băncii, cu extrasul).</summary>
    Linked = 1,

    /// <summary>Restul mișcărilor: încasări, transferuri, impozite, stornări.</summary>
    Other = 2,
}

internal static class LedgerViews
{
    /// <summary>
    /// Cheltuiala fără document: plata din extras rămasă nepotrivită sau plata adăugată de mână, căreia
    /// nimeni nu i-a atașat bonul.
    /// </summary>
    private static readonly Expression<Func<LedgerEntry, bool>> Unlinked = e =>
        e.TransactionType == LedgerTransactionType.Expense &&
        e.StornoOfEntryId == null &&
        e.SourceDocumentId == null &&
        e.EFacturaMessageId == null &&
        (e.ReconciliationStatus == ReconciliationStatus.Unmatched || e.Source == LedgerSource.Manual);

    private static readonly Expression<Func<LedgerEntry, bool>> Linked = e =>
        e.TransactionType == LedgerTransactionType.Expense &&
        e.StornoOfEntryId == null &&
        (e.SourceDocumentId != null ||
         e.EFacturaMessageId != null ||
         e.ReconciliationStatus != ReconciliationStatus.Unmatched && e.Source != LedgerSource.Manual);

    private static readonly Expression<Func<LedgerEntry, bool>> Other = e =>
        e.TransactionType != LedgerTransactionType.Expense || e.StornoOfEntryId != null;

    public static Expression<Func<LedgerEntry, bool>> Of(LedgerView view) => view switch
    {
        LedgerView.Unlinked => Unlinked,
        LedgerView.Linked => Linked,
        _ => Other,
    };
}

/// <summary>De unde vine un document care încă așteaptă plata.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<OpenDocumentKind>))]
public enum OpenDocumentKind
{
    /// <summary>Bonul sau factura încărcată din contabilitate.</summary>
    Document = 0,

    /// <summary>Factura primită în SPV, cu rest de plată.</summary>
    EFactura = 1,
}

/// <summary>Un document de cheltuială fără plată (sau o factură cu rest de plată).</summary>
/// <param name="Id">Id-ul bonului (<c>expense-documents</c>), respectiv al mesajului e-Factura.</param>
/// <param name="SourceId">Fișierul de deschis: documentul, respectiv mesajul e-Factura.</param>
/// <param name="Amount">Totalul bonului sau restul de plată al facturii; lipsă = necitit.</param>
/// <param name="Summary">Ce s-a cumpărat, de pe factura din SPV.</param>
public sealed record OpenExpenseDocumentDto(
    OpenDocumentKind Kind,
    Guid Id,
    Guid SourceId,
    DateOnly? Date,
    string? Number,
    string? Supplier,
    decimal? Amount,
    string? Summary = null,
    DuplicateOf? Duplicate = null);

/// <summary><c>GET /accounting/pfas/{pfaId}/expense-documents/open</c></summary>
public sealed record ListOpenExpenseDocumentsQuery(Guid PfaId) : IQuery<IReadOnlyList<OpenExpenseDocumentDto>>;

/// <summary>
/// Documentele care pot justifica o plată. Cele încărcate de client au fișa lor (<c>deductible-expenses</c>)
/// și nu se repetă aici.
/// </summary>
internal sealed class ListOpenExpenseDocumentsQueryHandler(IApplicationDbContext db, Microsoft.Extensions.Options.IOptions<AccountingOptions>? options = null)
    : IQueryHandler<ListOpenExpenseDocumentsQuery, IReadOnlyList<OpenExpenseDocumentDto>>
{
    public async Task<Result<IReadOnlyList<OpenExpenseDocumentDto>>> Handle(ListOpenExpenseDocumentsQuery query, CancellationToken cancellationToken)
    {
        if (!await db.PfaRegistrations.AnyAsync(p => p.Id == query.PfaId, cancellationToken))
        {
            return Result.Failure<IReadOnlyList<OpenExpenseDocumentDto>>(AccountingErrors.PfaNotFound);
        }

        List<OpenExpenseDocumentDto> documents = await db.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == query.PfaId && d.LedgerEntryId == null &&
                        !db.DeductibleExpenses.Any(e => e.DocumentId == d.DocumentId) &&
                        !db.Documents.Any(f => f.Id == d.DocumentId && f.Status == DocumentStatus.Rejected))
            .Select(d => new OpenExpenseDocumentDto(OpenDocumentKind.Document, d.Id, d.DocumentId, d.Date, d.Number, d.Merchant, d.Total, null, null))
            .ToListAsync(cancellationToken);
        if (documents.Count > 0)
        {
            (_, IReadOnlyDictionary<Guid, DuplicateOf> duplicates) = await ExpenseDuplicates.OfDocumentsAsync(
                db, query.PfaId, (options?.Value ?? new AccountingOptions()).ExpenseMatchDays, cancellationToken);
            documents = [.. documents.Select(d => d with { Duplicate = duplicates.GetValueOrDefault(d.SourceId) })];
        }

        List<EFacturaMessage> invoices = await InvoiceMatching.OpenInvoicesAsync(db, query.PfaId, cancellationToken, tracking: false);

        IReadOnlyList<OpenExpenseDocumentDto> open =
        [
            .. documents
                .Concat(invoices.Select(i => new OpenExpenseDocumentDto(
                    OpenDocumentKind.EFactura, i.Id, i.Id, i.IssueDate, i.InvoiceNumber, i.SupplierName, i.TotalAmount - i.PaidAmount, i.ExpenseSummary ?? i.ItemsText)))
                .OrderByDescending(d => d.Date ?? DateOnly.MaxValue),
        ];
        return Result.Success(open);
    }
}
