using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.PfaRegistrations;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Expenses.GetByPfa;

public sealed record GetDeductibleExpensesByPfaQuery(
    Guid PfaRegistrationId,
    int? Year,
    int? Month) : IQuery<List<DeductibleExpenseResponse>>;

internal sealed class GetDeductibleExpensesByPfaQueryHandler(
    IApplicationDbContext context,
    IUserContext userContext,
    Microsoft.Extensions.Options.IOptions<Accounting.AccountingOptions>? options = null)
    : IQueryHandler<GetDeductibleExpensesByPfaQuery, List<DeductibleExpenseResponse>>
{
    public async Task<Result<List<DeductibleExpenseResponse>>> Handle(
        GetDeductibleExpensesByPfaQuery query,
        CancellationToken cancellationToken)
    {
        PfaRegistration? pfa = await context.PfaRegistrations
            .AsNoTracking()
            .SingleOrDefaultAsync(p => p.Id == query.PfaRegistrationId, cancellationToken);

        if (pfa is null)
        {
            return Result.Failure<List<DeductibleExpenseResponse>>(ExpenseErrors.PfaNotFound);
        }

        User? caller = await context.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == userContext.UserId, cancellationToken);

        if (caller is null)
        {
            return Result.Failure<List<DeductibleExpenseResponse>>(
                Error.Failure("Auth.Unauthorized", "Utilizator neautentificat."));
        }

        bool canView = caller.Role is UserRole.Admin
            || caller.Role is UserRole.Contabil && pfa.AssignedContabilId == userContext.UserId
            || caller.Role is UserRole.Client && pfa.UserId == userContext.UserId;

        if (!canView)
        {
            return Result.Failure<List<DeductibleExpenseResponse>>(ExpenseErrors.AccessDenied);
        }

        IQueryable<Domain.Expenses.DeductibleExpense> expensesQuery = context.DeductibleExpenses
            .AsNoTracking()
            .Where(e => e.PfaRegistrationId == query.PfaRegistrationId);

        if (query.Year.HasValue)
        {
            expensesQuery = expensesQuery.Where(e => e.Year == query.Year.Value);
        }

        if (query.Month.HasValue)
        {
            expensesQuery = expensesQuery.Where(e => e.Month == query.Month.Value);
        }

        List<DeductibleExpenseResponse> items = await expensesQuery
            .OrderByDescending(e => e.CreatedAtUtc)
            .Select(e => new DeductibleExpenseResponse(
                e.Id,
                e.DocumentId,
                e.UserId,
                e.PfaRegistrationId,
                e.CatalogCategory,
                e.ItemName,
                e.DeductibleLabel,
                e.AmountRon,
                e.Year,
                e.Month,
                e.Document.Status.ToString(),
                e.Document.OriginalFileName,
                e.Document.FileSize,
                e.Document.UploadedAtUtc,
                e.CreatedAtUtc,
                e.CreatedByUserId,
                e.ExpenseDate,
                e.SupplierName,
                e.VatAmount,
                e.Currency,
                e.DocumentTypeLabel,
                e.Source.ToString(),
                e.Status.ToString(),
                null,
                null,
                null,
                null,
                e.Document.Status == Domain.Documents.DocumentStatus.Rejected ? e.Document.ReviewNote : null,
                null,
                null,
                false,
                e.AnnexOfDocumentId,
                null,
                null,
                false))
            .ToListAsync(cancellationToken);

        var documentIds = items.Select(i => i.DocumentId).ToList();
        List<Domain.Accounting.LedgerEntry> payments = await context.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfa.Id && e.SourceDocumentId != null && documentIds.Contains(e.SourceDocumentId.Value))
            .ToListAsync(cancellationToken);
        (IReadOnlyDictionary<Guid, Accounting.Ledger.ExpenseReading> readings, IReadOnlyDictionary<Guid, Accounting.Ledger.DuplicateOf> duplicates) = items.Count == 0
            ? (new Dictionary<Guid, Accounting.Ledger.ExpenseReading>(), new Dictionary<Guid, Accounting.Ledger.DuplicateOf>())
            : await Accounting.Ledger.ExpenseDuplicates.OfDocumentsAsync(
                context, pfa.Id, (options?.Value ?? new Accounting.AccountingOptions()).ExpenseMatchDays, cancellationToken);
        IReadOnlyList<Accounting.Ledger.ExpenseDuplicates.Facts> facts = items.Count == 0
            ? []
            : await Accounting.Ledger.ExpenseDuplicates.FactsAsync(context, pfa.Id, cancellationToken);
        List<Domain.Accounting.LedgerEntry> receiptPayments = facts.Any(f => f is { IsNote: true, AnnexOf: null })
            ? await Accounting.Ledger.ExpenseNotes.PaymentsAsync(context, pfa.Id, facts.Select(f => f.DocumentId), cancellationToken)
            : [];
        HashSet<Guid> awaiting = [.. await context.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfa.Id && d.LedgerEntryId == null && d.PaymentOnReceipt == Accounting.Ledger.ExpenseUploads.Card && documentIds.Contains(d.DocumentId))
            .Select(d => d.DocumentId)
            .ToListAsync(cancellationToken)];
        IReadOnlyDictionary<Guid, decimal> limited = await Accounting.FiscalRegister.ProtocolLimit.InRefAsync(context, payments, cancellationToken);
        return items.Select(item =>
        {
            Accounting.Ledger.ExpenseDuplicates.Facts? fact = facts.FirstOrDefault(f => f.DocumentId == item.DocumentId);
            Domain.Accounting.LedgerEntry? entry = payments.FirstOrDefault(e => e.SourceDocumentId == item.DocumentId);
            decimal? deductible = entry is not null && limited.TryGetValue(entry.Id, out decimal inRef) ? inRef : entry?.DeductibleAmount;
            return item with
            {
                LedgerEntryId = entry?.Id,
                DeductibleAmount = entry?.ReconciliationStatus is Domain.Accounting.ReconciliationStatus.Matched or Domain.Accounting.ReconciliationStatus.Partial ? deductible : null,
                PaymentMethod = entry?.PaymentMethod.ToString(),
                PaymentDate = entry?.Date,
                Reading = readings.GetValueOrDefault(item.DocumentId),
                Duplicate = duplicates.GetValueOrDefault(item.DocumentId),
                IsNote = fact?.IsNote ?? item.AnnexOfDocumentId is not null,
                Receipts = fact is { IsNote: true, AnnexOf: null } ? Accounting.Ledger.ExpenseNotes.ReceiptsFor(fact, facts, receiptPayments) : null,
                AwaitingPayment = entry is null && awaiting.Contains(item.DocumentId),
                NoteDocumentId = facts.FirstOrDefault(f => f.AnnexOf == item.DocumentId)?.DocumentId,
            };
        }).ToList();
    }
}
