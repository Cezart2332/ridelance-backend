using System.Globalization;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using Application.Expenses.Ocr;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>Ce există deja: documentul sau plata cu care se potrivește posibilul duplicat.</summary>
/// <param name="DocumentId">Fișierul care rămâne, de deschis pentru comparație.</param>
/// <param name="EFacturaMessageId">Factura din SPV, când ea justifică plata.</param>
/// <param name="LedgerEntryId">Plata din registru; lipsă = și celălalt document își așteaptă plata.</param>
public sealed record DuplicateOf(
    Guid? DocumentId, Guid? EFacturaMessageId, Guid? LedgerEntryId, string? FileName, DateOnly? Date, string? Supplier, decimal? Amount);

/// <summary>Ce s-a citit de pe document, cât timp omul n-a confirmat datele.</summary>
public sealed record ExpenseReading(DateOnly? Date, string? Supplier, decimal? Amount, string? Number);

/// <summary>
/// „Posibil duplicat”: același bon încărcat de mai multe ori (același fișier sau altă poză) și aceeași plată
/// trecută de două ori în registru. Doar semnalează; ștergerea o hotărăște omul.
/// </summary>
internal static class ExpenseDuplicates
{
    private static readonly string[] Keys = [
        "supplier_name", "supplier_cui", "document_date", "total_amount", "document_number", ExpenseNotes.TypeField, ExpenseNotes.ReceiptNumberField];

    internal sealed record Facts(
        Guid DocumentId, string FileName, string ContentType, long Size, string? Sha, DateTime UploadedAt,
        DateOnly? Date, string? Supplier, string? Cui, decimal? Total, string? Number,
        bool IsNote, Guid? AnnexOf, string? ReceiptNumber);

    /// <summary>Documentele fără plată scoase ca duplicat nu mai așteaptă nimic.</summary>
    public static IQueryable<ExpenseDocument> InUse(this IQueryable<ExpenseDocument> documents, IApplicationDbContext db) =>
        documents.Where(d => !db.Documents.Any(f => f.Id == d.DocumentId && f.IsSuperseded));

    /// <summary>Datele citite ale cheltuielilor încărcate și posibilele duplicate dintre documentele fără plată.</summary>
    public static async Task<(IReadOnlyDictionary<Guid, ExpenseReading> Readings, IReadOnlyDictionary<Guid, DuplicateOf> Duplicates)> OfDocumentsAsync(
        IApplicationDbContext db, Guid pfaId, int matchDays, CancellationToken cancellationToken)
    {
        List<Facts> all = await FactsAsync(db, pfaId, cancellationToken);
        var readings = all.ToDictionary(f => f.DocumentId, f => new ExpenseReading(f.Date, f.Supplier, f.Total, f.Number));
        List<Guid> ids = [.. all.Select(f => f.DocumentId)];
        List<decimal> amounts = [.. all.Where(f => f.Total > 0).Select(f => -f.Total!.Value).Distinct()];
        List<LedgerEntry> payments = await db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfaId && e.Amount < 0 && e.StornoOfEntryId == null &&
                        (amounts.Contains(e.Amount) || e.SourceDocumentId != null && ids.Contains(e.SourceDocumentId.Value)))
            .ToListAsync(cancellationToken);
        ILookup<Guid, LedgerEntry> paid = payments.Where(e => e.SourceDocumentId is not null).ToLookup(e => e.SourceDocumentId!.Value);

        // Întâi cele asociate, apoi în ordinea încărcării: primul rămâne, următoarele sunt duplicatele.
        var kept = new List<Facts>();
        var duplicates = new Dictionary<Guid, DuplicateOf>();
        // Nota justificativă are data, suma și locul bonului ei, dar nu e o copie a lui.
        foreach (Facts document in all.Where(f => !f.IsNote).OrderBy(f => paid.Contains(f.DocumentId) ? 0 : 1).ThenBy(f => f.UploadedAt).ThenBy(f => f.DocumentId))
        {
            if (paid.Contains(document.DocumentId))
            {
                kept.Add(document);
                continue;
            }

            if (kept.Find(k => Same(k, document)) is { } original)
            {
                LedgerEntry? payment = paid[original.DocumentId].FirstOrDefault();
                duplicates[document.DocumentId] = payment is null
                    ? new DuplicateOf(original.DocumentId, null, null, original.FileName, original.Date, original.Supplier, original.Total)
                    : Of(payment, original.FileName);
            }
            else if (Justified(document, payments, matchDays) is { } entry)
            {
                duplicates[document.DocumentId] = Of(entry, null);
            }
            else
            {
                kept.Add(document);
            }
        }

        return (readings, duplicates);
    }

    /// <summary>Plățile adăugate din documente sau de mână care par trecute deja o dată în registru.</summary>
    public static async Task<IReadOnlyDictionary<Guid, DuplicateOf>> OfEntriesAsync(
        IApplicationDbContext db, IEnumerable<LedgerEntry> entries, int matchDays, CancellationToken cancellationToken)
    {
        List<LedgerEntry> removable = [.. entries.Where(IsRemovable)];
        if (removable.Count == 0)
        {
            return new Dictionary<Guid, DuplicateOf>();
        }

        List<Guid> pfas = [.. removable.Select(e => e.PfaRegistrationId).Distinct()];
        List<decimal> amounts = [.. removable.Select(e => e.Amount).Distinct()];
        List<LedgerEntry> others = await db.LedgerEntries.AsNoTracking()
            .Where(e => pfas.Contains(e.PfaRegistrationId) && amounts.Contains(e.Amount) &&
                        e.TransactionType == LedgerTransactionType.Expense && e.StornoOfEntryId == null)
            .OrderBy(e => e.BankTransactionId == null)
            .ThenBy(e => e.CreatedAtUtc)
            .ToListAsync(cancellationToken);
        var found = new Dictionary<Guid, DuplicateOf>();
        foreach (LedgerEntry entry in removable)
        {
            if (others.Find(other => other.PfaRegistrationId == entry.PfaRegistrationId && SamePayment(entry, other, matchDays)) is { } original)
            {
                found[entry.Id] = Of(original, null);
            }
        }

        return found;
    }

    /// <summary>
    /// Documentul scos: fișa lui de cheltuială dispare, iar fișierul rămâne în arhivă, marcat ca înlocuit.
    /// </summary>
    public static async Task RetireAsync(
        IApplicationDbContext db, Guid pfaId, Guid documentId, DuplicateOf original, Guid userId, CancellationToken cancellationToken)
    {
        Document document = await db.Documents.SingleAsync(d => d.Id == documentId, cancellationToken);
        var before = new { document.Status, document.IsSuperseded };
        document.IsSuperseded = true;
        document.ReplacedByDocumentId = original.DocumentId;
        document.Status = DocumentStatus.Rejected;
        document.ReviewNote = "Duplicat";

        List<DeductibleExpense> sheets = await db.DeductibleExpenses.Where(e => e.PfaRegistrationId == pfaId && e.DocumentId == documentId).ToListAsync(cancellationToken);
        db.DeductibleExpenses.RemoveRange(sheets);
        foreach (ExpenseDocument read in await db.ExpenseDocuments.Where(d => d.PfaRegistrationId == pfaId && d.DocumentId == documentId).ToListAsync(cancellationToken))
        {
            read.LedgerEntryId = original.LedgerEntryId;
        }

        // Nota justificativă rămâne la bonul păstrat.
        foreach (DeductibleExpense note in await db.DeductibleExpenses.Where(e => e.PfaRegistrationId == pfaId && e.AnnexOfDocumentId == documentId).ToListAsync(cancellationToken))
        {
            note.AnnexOfDocumentId = original.DocumentId;
        }

        AccountingAudit.Record(db, pfaId, nameof(ExpenseDocument), documentId, "REMOVE_DUPLICATE", before,
            new { document.OriginalFileName, original.DocumentId, original.LedgerEntryId, sheets = sheets.Select(s => new { s.SupplierName, s.AmountRon, s.ExpenseDate }) },
            "Document încărcat de mai multe ori.", userId);
    }

    internal static async Task<List<Facts>> FactsAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken)
    {
        List<DeductibleExpense> sheets = await db.DeductibleExpenses.AsNoTracking().Where(e => e.PfaRegistrationId == pfaId).ToListAsync(cancellationToken);
        List<ExpenseDocument> read = await db.ExpenseDocuments.AsNoTracking().Where(d => d.PfaRegistrationId == pfaId).ToListAsync(cancellationToken);
        List<Guid> ids = [.. sheets.Select(e => e.DocumentId).Concat(read.Select(d => d.DocumentId)).Distinct()];
        var files = await db.Documents.AsNoTracking()
            .Where(d => ids.Contains(d.Id) && !d.IsSuperseded && d.Status != DocumentStatus.Rejected)
            .Select(d => new { d.Id, d.OriginalFileName, d.ContentType, d.FileSize, d.UploadedAtUtc })
            .ToListAsync(cancellationToken);
        ILookup<Guid, ExtractedField> fields = (await db.ExtractedFields.AsNoTracking()
            .Where(f => ids.Contains(f.DocumentId) && Keys.Contains(f.FieldKey))
            .ToListAsync(cancellationToken)).ToLookup(f => f.DocumentId);

        return [.. files.Select(file =>
        {
            DeductibleExpense? sheet = sheets.Find(e => e.DocumentId == file.Id);
            ExpenseDocument? document = read.Find(d => d.DocumentId == file.Id);
            string? Field(string key) => fields[file.Id].FirstOrDefault(f => f.FieldKey == key) is { } field
                ? field.ConfirmedValue ?? field.AiNormalizedValue ?? field.AiValue
                : null;
            DateOnly? date = DateOnly.TryParse(Field("document_date"), CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly parsed) ? parsed : null;
            return new Facts(
                file.Id, file.OriginalFileName, file.ContentType, file.FileSize, document?.ContentSha256, file.UploadedAtUtc,
                sheet?.ExpenseDate ?? document?.Date ?? date,
                Text(sheet?.SupplierName) ?? Text(document?.Merchant) ?? Text(Field("supplier_name")),
                ReceiptSplit.Digits(document?.MerchantCui ?? Field("supplier_cui")),
                sheet?.AmountRon ?? document?.Total ?? MoneyParser.Parse(Field("total_amount")),
                Text(document?.Number) ?? Text(Field("document_number")),
                sheet is not null && ExpenseNotes.IsNote(sheet, Field(ExpenseNotes.TypeField)),
                sheet?.AnnexOfDocumentId,
                Text(Field(ExpenseNotes.ReceiptNumberField)));
        })];
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>Sumele rotunde (20, 50, 100 lei) se repetă firesc în aceeași zi.</summary>
    private static bool IsRound(decimal amount) => amount % 10 == 0;

    private static bool Same(Facts first, Facts second)
    {
        if (first.Sha is not null && first.Sha == second.Sha)
        {
            return true;
        }

        bool sameFile = first.Size > 0 && first.Size == second.Size && first.ContentType == second.ContentType;
        if (first is not { Total: { } total, Date: { } date } || second is not { Total: { } otherTotal, Date: { } otherDate })
        {
            return sameFile;
        }

        if (total != otherTotal || date != otherDate)
        {
            // Două PDF-uri din același șablon pot avea aceeași mărime; două poze diferite, nu.
            return sameFile && first.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);
        }

        bool sameSupplier = first.Supplier is null || second.Supplier is null ||
                            !string.IsNullOrEmpty(first.Cui) && first.Cui == second.Cui ||
                            CounterpartyRules.SimilarMerchant(first.Supplier, second.Supplier);
        bool otherNumber = first.Number is not null && second.Number is not null &&
                           !string.Equals(first.Number, second.Number, StringComparison.OrdinalIgnoreCase);
        return sameFile || sameSupplier && !(otherNumber && IsRound(total));
    }

    /// <summary>Plata documentului e deja justificată de altceva și nu există alta, liberă, de aceeași sumă.</summary>
    private static LedgerEntry? Justified(Facts document, List<LedgerEntry> payments, int matchDays)
    {
        if (document is not { Total: { } total, Date: { } date, Supplier: { } supplier })
        {
            return null;
        }

        List<LedgerEntry> near = [.. payments.Where(e => e.Amount == -total && Near(date, e.Date, matchDays))];
        if (near.Exists(e => e.SourceDocumentId is null && e.EFacturaMessageId is null))
        {
            return null;
        }

        return near
            .Where(e => (e.DocumentDate is null || e.DocumentDate == date) && CounterpartyRules.SimilarMerchant(supplier, e.Counterparty))
            .OrderBy(e => Math.Abs(e.Date.DayNumber - date.DayNumber))
            .FirstOrDefault();
    }

    private static bool Near(DateOnly document, DateOnly payment, int matchDays) =>
        payment.DayNumber - document.DayNumber is var days && days >= -1 && days <= matchDays;

    /// <summary>Tranzacțiile din extras și facturile din SPV sunt reale: se poate scoate doar ce a adăugat cineva.</summary>
    private static bool IsRemovable(LedgerEntry entry) =>
        entry is
        {
            TransactionType: LedgerTransactionType.Expense, Amount: < 0, BankTransactionId: null, EFacturaMessageId: null, SettlementGroupId: null,
            StornoOfEntryId: null, CorrectsEntryId: null, ClosedPeriodFlag: false, Source: LedgerSource.Upload or LedgerSource.Manual,
        } && entry.Status != LedgerEntryStatus.Locked;

    private static bool SamePayment(LedgerEntry entry, LedgerEntry other, int matchDays)
    {
        if (entry.Id == other.Id || entry.Amount != other.Amount)
        {
            return false;
        }

        bool similar = CounterpartyRules.SimilarMerchant(entry.Counterparty, other.Counterparty);
        DateOnly day = DocumentPayments.DocumentDateOf(entry);
        if (day == DocumentPayments.DocumentDateOf(other))
        {
            return !IsRound(entry.Amount) ||
                   similar && (other.BankTransactionId is not null || string.Equals(entry.DocumentLabel, other.DocumentLabel, StringComparison.OrdinalIgnoreCase));
        }

        // Plata din bancă justificată de factura din SPV; bonul aceleiași cumpărături e cu câteva zile înainte.
        return similar && other is { BankTransactionId: not null, SourceDocumentId: null, EFacturaMessageId: not null } && Near(day, other.Date, matchDays);
    }

    private static DuplicateOf Of(LedgerEntry entry, string? fileName) =>
        new(entry.SourceDocumentId, entry.EFacturaMessageId, entry.Id, fileName, entry.Date, entry.Counterparty, Math.Abs(entry.Amount));
}

internal static class DuplicateErrors
{
    public static readonly Error NotADuplicate = Error.Conflict("Accounting.NotADuplicate", "Nu mai apare ca duplicat. Reîncarcă pagina.");
    public static readonly Error Used = Error.Conflict("Accounting.DuplicateInUse", "De plata asta depinde altceva (o corecție, un activ sau o chirie). Rezolvă întâi acolo.");
}

/// <summary><c>POST /accounting/pfas/{pfaId}/documents/{documentId}/remove-duplicate</c></summary>
public sealed record RemoveDuplicateDocumentCommand(Guid PfaId, Guid DocumentId) : ICommand;

internal sealed class RemoveDuplicateDocumentCommandHandler(IApplicationDbContext db, IUserContext userContext, IOptions<AccountingOptions>? options = null)
    : ICommandHandler<RemoveDuplicateDocumentCommand>
{
    public async Task<Result> Handle(RemoveDuplicateDocumentCommand command, CancellationToken cancellationToken)
    {
        if (!await db.PfaRegistrations.AnyAsync(p => p.Id == command.PfaId, cancellationToken))
        {
            return Result.Failure(AccountingErrors.PfaNotFound);
        }

        Result writable = await Documents.PlatformDocumentSupport.EnsureWritableAsync(db, command.PfaId, string.Empty, cancellationToken);
        if (writable.IsFailure)
        {
            return writable;
        }

        (_, IReadOnlyDictionary<Guid, DuplicateOf> duplicates) = await ExpenseDuplicates.OfDocumentsAsync(
            db, command.PfaId, (options?.Value ?? new AccountingOptions()).ExpenseMatchDays, cancellationToken);
        if (!duplicates.TryGetValue(command.DocumentId, out DuplicateOf? original))
        {
            return Result.Failure(DuplicateErrors.NotADuplicate);
        }

        await ExpenseDuplicates.RetireAsync(db, command.PfaId, command.DocumentId, original, userContext.UserId, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }
}

/// <summary>
/// <c>POST /accounting/ledger-entries/{id}/remove-duplicate</c> — plata trecută a doua oară se anulează (rămâne
/// ca urmă, cu suma 0), iar documentul ei iese din listă.
/// </summary>
public sealed record RemoveDuplicateEntryCommand(Guid LedgerEntryId) : ICommand;

internal sealed class RemoveDuplicateEntryCommandHandler(
    IApplicationDbContext db, IUserContext userContext, IOptions<AccountingOptions>? options = null, ILedgerRefresh? refresh = null)
    : ICommandHandler<RemoveDuplicateEntryCommand>
{
    public async Task<Result> Handle(RemoveDuplicateEntryCommand command, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == command.LedgerEntryId, cancellationToken);
        if (entry is null)
        {
            return Result.Failure(DuplicateErrors.NotADuplicate);
        }

        Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
        if (editable.IsFailure)
        {
            return editable;
        }

        IReadOnlyDictionary<Guid, DuplicateOf> duplicates = await ExpenseDuplicates.OfEntriesAsync(
            db, [entry], (options?.Value ?? new AccountingOptions()).ExpenseMatchDays, cancellationToken);
        if (!duplicates.TryGetValue(entry.Id, out DuplicateOf? original))
        {
            return Result.Failure(DuplicateErrors.NotADuplicate);
        }

        if ((await DocumentPayments.ReferencedAsync(db, [entry.Id], cancellationToken)).Count > 0)
        {
            return Result.Failure(DuplicateErrors.Used);
        }

        var before = new { entry.Date, entry.Amount, entry.Counterparty, entry.Category, entry.SourceDocumentId, entry.DocumentLabel };
        Guid? documentId = entry.SourceDocumentId;
        LedgerSupport.Void(entry, $"dublura plății din {AccountingJson.Date(original.Date)}, {original.Supplier}.");
        entry.SourceDocumentId = null;
        AccountingAudit.Record(db, entry.PfaRegistrationId, nameof(LedgerEntry), entry.Id, "REMOVE_DUPLICATE", before,
            new { duplicateOf = original.LedgerEntryId }, "Plată trecută de două ori.", userContext.UserId);
        if (documentId is { } id && id != original.DocumentId)
        {
            await ExpenseDuplicates.RetireAsync(db, entry.PfaRegistrationId, id, original, userContext.UserId, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        refresh?.Request(entry.PfaRegistrationId);
        return Result.Success();
    }
}
