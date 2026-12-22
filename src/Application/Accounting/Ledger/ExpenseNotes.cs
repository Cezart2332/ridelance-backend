using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Expenses;
using Domain.Accounting;
using Domain.Documents;
using Domain.Expenses;
using Domain.PfaRegistrations;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>Un bon de care se poate lega nota justificativă.</summary>
/// <param name="LedgerEntryId">Plata bonului, dacă e deja în registru.</param>
public sealed record NoteReceipt(Guid DocumentId, DateOnly? Date, string? Supplier, decimal? Amount, string FileName, Guid? LedgerEntryId);

/// <summary>
/// Nota justificativă (referatul de protocol): explică un bon, nu e o plată. Stă legată de bonul ei
/// (<see cref="DeductibleExpense.AnnexOfDocumentId"/>), nu creează cheltuială și nu e duplicatul lui, deși are
/// aceeași dată, sumă și locație.
/// </summary>
internal static class ExpenseNotes
{
    public const string Label = "Notă justificativă";

    /// <summary>Câmpul citit de pe notă: numărul bonului anexat.</summary>
    public const string ReceiptNumberField = "annex_receipt_number";
    public const string TypeField = "document_type";
    private const int Proposals = 3;
    private const int ProposalDays = 31;

    public static bool IsNote(string? documentType)
    {
        if (string.IsNullOrWhiteSpace(documentType))
        {
            return false;
        }

        string text = string.Concat(documentType.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark));
        return Regex.IsMatch(text, @"\bNOTA\s+(DE\s+)?(JUSTIFICATIV|PROTOCOL|FUNDAMENTAR)|\bREFERAT|\bPROTOCOL", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));
    }

    /// <summary>Tipul scris de om bate ce s-a citit de pe document.</summary>
    public static bool IsNote(DeductibleExpense sheet, string? readType) =>
        sheet.AnnexOfDocumentId is not null || IsNote(string.IsNullOrWhiteSpace(sheet.DocumentTypeLabel) ? readType : sheet.DocumentTypeLabel);

    /// <summary>
    /// Leagă singure notele de bonul lor: aceeași dată, același total și același loc (sau numărul bonului scris pe
    /// notă), un singur bon potrivit. Bonul deja trecut în registru la altă categorie rămâne propunere: categoria
    /// unei plăți o schimbă omul.
    /// </summary>
    public static async Task<int> LinkAsync(IApplicationDbContext db, Guid pfaId, CancellationToken cancellationToken)
    {
        List<ExpenseDuplicates.Facts> all = await ExpenseDuplicates.FactsAsync(db, pfaId, cancellationToken);
        List<ExpenseDuplicates.Facts> open = [.. all.Where(f => f is { IsNote: true, AnnexOf: null })];
        if (open.Count == 0)
        {
            return 0;
        }

        List<LedgerEntry> payments = await PaymentsAsync(db, pfaId, all.Select(f => f.DocumentId), cancellationToken);
        HashSet<Guid> paid = [.. payments.Select(e => e.SourceDocumentId!.Value)];
        HashSet<Guid> taken = [.. all.Select(f => f.AnnexOf).OfType<Guid>()];
        List<Guid> ids = [.. all.Select(f => f.DocumentId)];
        List<DeductibleExpense> sheets = await db.DeductibleExpenses
            .Where(e => e.PfaRegistrationId == pfaId && ids.Contains(e.DocumentId))
            .ToListAsync(cancellationToken);
        int linked = 0;
        foreach (ExpenseDuplicates.Facts note in open.Where(n => !paid.Contains(n.DocumentId)).OrderBy(n => n.UploadedAt))
        {
            DeductibleExpense sheet = sheets.First(s => s.DocumentId == note.DocumentId);
            MarkAsNote(sheet);
            List<ExpenseDuplicates.Facts> matches = [.. all.Where(r => !r.IsNote && !taken.Contains(r.DocumentId) && Explains(note, r))];
            if (matches is not [{ } receipt] ||
                payments.Exists(e => e.SourceDocumentId == receipt.DocumentId && e.Category != DeductibilityService.ProtocolCategory))
            {
                continue;
            }

            sheet.AnnexOfDocumentId = receipt.DocumentId;
            taken.Add(receipt.DocumentId);
            if (sheets.Find(s => s.DocumentId == receipt.DocumentId) is { } bought && !paid.Contains(receipt.DocumentId))
            {
                bought.CatalogCategory = DeductibilityService.ProtocolCategory;
            }

            AccountingAudit.Record(db, pfaId, nameof(DeductibleExpense), sheet.Id, "LINK_NOTE", null,
                new { note = note.FileName, receipt = receipt.FileName }, "Aceeași dată, sumă și locație.", null);
            linked++;
        }

        return linked;
    }

    /// <summary>Bonurile de propus la o notă nelegată: aceeași sumă, cele mai apropiate ca dată.</summary>
    public static IReadOnlyList<NoteReceipt> ReceiptsFor(ExpenseDuplicates.Facts note, IReadOnlyList<ExpenseDuplicates.Facts> all, IReadOnlyList<LedgerEntry> payments)
    {
        HashSet<Guid> taken = [.. all.Select(f => f.AnnexOf).OfType<Guid>()];
        return [.. all
            .Where(r => !r.IsNote && !taken.Contains(r.DocumentId) && r.Total is not null && (note.Total is null || r.Total == note.Total) && Days(note, r) <= ProposalDays)
            .OrderBy(r => Explains(note, r) ? 0 : 1)
            .ThenBy(r => Days(note, r))
            .Take(Proposals)
            .Select(r => new NoteReceipt(
                r.DocumentId, r.Date, r.Supplier, r.Total, r.FileName, payments.FirstOrDefault(e => e.SourceDocumentId == r.DocumentId)?.Id))];
    }

    /// <summary>O notă nu e o sumă de plătit: iese din totalurile cheltuielilor.</summary>
    public static void MarkAsNote(DeductibleExpense sheet)
    {
        sheet.AmountRon = null;
        sheet.VatAmount = null;
        sheet.Status = ExpenseStatus.Draft;
        sheet.DocumentTypeLabel ??= Label;
    }

    public static Task<List<LedgerEntry>> PaymentsAsync(IApplicationDbContext db, Guid pfaId, IEnumerable<Guid> documents, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. documents];
        return db.LedgerEntries.AsNoTracking()
            .Where(e => e.PfaRegistrationId == pfaId && e.Amount != 0 && e.StornoOfEntryId == null && e.SourceDocumentId != null && ids.Contains(e.SourceDocumentId.Value))
            .ToListAsync(cancellationToken);
    }

    /// <summary>Nota legată de fiecare document din listă.</summary>
    public static async Task<IReadOnlyDictionary<Guid, Guid>> OfReceiptsAsync(IApplicationDbContext db, IEnumerable<Guid> receipts, CancellationToken cancellationToken)
    {
        List<Guid> ids = [.. receipts.Distinct()];
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, Guid>();
        }

        var notes = await db.DeductibleExpenses.AsNoTracking()
            .Where(e => e.AnnexOfDocumentId != null && ids.Contains(e.AnnexOfDocumentId.Value))
            .OrderBy(e => e.CreatedAtUtc)
            .Select(e => new { Receipt = e.AnnexOfDocumentId!.Value, e.DocumentId })
            .ToListAsync(cancellationToken);
        return notes.GroupBy(n => n.Receipt).ToDictionary(g => g.Key, g => g.First().DocumentId);
    }

    private static bool Explains(ExpenseDuplicates.Facts note, ExpenseDuplicates.Facts receipt)
    {
        if (note is not { Date: { } date, Total: { } total } || receipt.Date != date || receipt.Total != total)
        {
            return false;
        }

        bool sameNumber = Number(note.ReceiptNumber) is { Length: > 0 } number && number == Number(receipt.Number);
        return sameNumber || CounterpartyRules.SimilarMerchant(note.Supplier, receipt.Supplier);
    }

    /// <summary>„0009” de pe bon e „9” pe notă; „9/15.12.2026” e tot bonul 9.</summary>
    private static string Number(string? value) =>
        ReceiptSplit.Digits((value ?? string.Empty).Split('/')[0]).TrimStart('0');

    private static int Days(ExpenseDuplicates.Facts note, ExpenseDuplicates.Facts receipt) =>
        note.Date is { } first && receipt.Date is { } second ? Math.Abs(first.DayNumber - second.DayNumber) : 0;
}

internal static class ExpenseNoteErrors
{
    public static readonly Error NotAPayment = Error.Problem("Expense.IsNote", "E o notă justificativă, nu o plată. Leag-o de bonul ei.");
    public static readonly Error HasPayment = Error.Conflict("Expense.NoteHasPayment", "Documentul e deja trecut ca plată în registru.");
    public static readonly Error ReceiptNotFound = Error.NotFound("Expense.ReceiptNotFound", "Bonul nu a fost găsit.");
}

/// <summary>
/// <c>PUT /pfa-registrations/{pfaId}/deductible-expenses/{expenseId}/receipt</c> — nota justificativă se leagă de
/// bonul ei, iar bonul (și plata lui, dacă există) trece la „Protocol”. Fără bon = legătura se desface.
/// </summary>
public sealed record LinkExpenseNoteCommand(Guid PfaId, Guid ExpenseId, Guid? ReceiptDocumentId) : ICommand;

internal sealed class LinkExpenseNoteCommandHandler(IApplicationDbContext db, IUserContext userContext) : ICommandHandler<LinkExpenseNoteCommand>
{
    public async Task<Result> Handle(LinkExpenseNoteCommand command, CancellationToken cancellationToken)
    {
        PfaRegistration? pfa = await db.PfaRegistrations.AsNoTracking().SingleOrDefaultAsync(p => p.Id == command.PfaId, cancellationToken);
        User? caller = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userContext.UserId, cancellationToken);
        if (pfa is null)
        {
            return Result.Failure(ExpenseErrors.PfaNotFound);
        }

        if (caller is null || caller.IsDeleted || !(caller.Role == UserRole.Admin ||
            caller.Role == UserRole.Contabil && pfa.AssignedContabilId == caller.Id ||
            caller.Role == UserRole.Client && pfa.UserId == caller.Id))
        {
            return Result.Failure(ExpenseErrors.AccessDenied);
        }

        DeductibleExpense? note = await db.DeductibleExpenses.SingleOrDefaultAsync(e => e.Id == command.ExpenseId && e.PfaRegistrationId == pfa.Id, cancellationToken);
        if (note is null)
        {
            return Result.Failure(Error.NotFound("Expense.NotFound", "Cheltuiala nu a fost găsită."));
        }

        Guid? before = note.AnnexOfDocumentId;
        if (command.ReceiptDocumentId is not { } receiptId)
        {
            note.AnnexOfDocumentId = null;
        }
        else
        {
            Result linked = await LinkAsync(pfa, note, receiptId, caller.Role is UserRole.Admin or UserRole.Contabil, cancellationToken);
            if (linked.IsFailure)
            {
                return linked;
            }
        }

        AccountingAudit.Record(db, pfa.Id, nameof(DeductibleExpense), note.Id, "LINK_NOTE", new { AnnexOfDocumentId = before },
            new { note.AnnexOfDocumentId }, null, userContext.UserId);
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    private async Task<Result> LinkAsync(PfaRegistration pfa, DeductibleExpense note, Guid receiptId, bool reviewer, CancellationToken cancellationToken)
    {
        if ((await ExpenseNotes.PaymentsAsync(db, pfa.Id, [note.DocumentId], cancellationToken)).Count > 0)
        {
            return Result.Failure(ExpenseNoteErrors.HasPayment);
        }

        ExpenseDuplicates.Facts? receipt = (await ExpenseDuplicates.FactsAsync(db, pfa.Id, cancellationToken)).Find(f => f.DocumentId == receiptId && !f.IsNote);
        if (receipt is null || receiptId == note.DocumentId)
        {
            return Result.Failure(ExpenseNoteErrors.ReceiptNotFound);
        }

        List<LedgerEntry> payments = await db.LedgerEntries
            .Where(e => e.PfaRegistrationId == pfa.Id && e.SourceDocumentId == receiptId && e.Amount != 0 && e.StornoOfEntryId == null &&
                        e.TransactionType == LedgerTransactionType.Expense && e.Category != DeductibilityService.ProtocolCategory)
            .ToListAsync(cancellationToken);
        LedgerRules rules = await LedgerSupport.RulesAsync(db, pfa.Id, cancellationToken);
        DocumentStatus status = await db.Documents.Where(d => d.Id == receiptId).Select(d => d.Status).SingleAsync(cancellationToken);
        foreach (LedgerEntry payment in payments)
        {
            Result moved = await ToProtocolAsync(pfa, payment, receipt, rules, status == DocumentStatus.Verified, cancellationToken);
            if (moved.IsFailure)
            {
                return moved;
            }
        }

        foreach (DeductibleExpense sheet in await db.DeductibleExpenses.Where(e => e.PfaRegistrationId == pfa.Id && e.DocumentId == receiptId).ToListAsync(cancellationToken))
        {
            sheet.CatalogCategory = DeductibilityService.ProtocolCategory;
        }

        ExpenseNotes.MarkAsNote(note);
        note.DocumentTypeLabel = ExpenseNotes.IsNote(note.DocumentTypeLabel) ? note.DocumentTypeLabel : ExpenseNotes.Label;
        note.AnnexOfDocumentId = receiptId;
        if (reviewer && status == DocumentStatus.Verified)
        {
            await ApproveAsync(db, [note.DocumentId], cancellationToken);
        }

        return Result.Success();
    }

    private async Task<Result> ToProtocolAsync(
        PfaRegistration pfa, LedgerEntry payment, ExpenseDuplicates.Facts receipt, LedgerRules rules, bool approved, CancellationToken cancellationToken)
    {
        Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, payment, cancellationToken);
        if (editable.IsFailure)
        {
            return editable;
        }

        var before = new { payment.Category, payment.PersonalAmount, payment.DeductibleAmount };
        payment.Category = DeductibilityService.ProtocolCategory;
        payment.PersonalAmount = 0;
        if (payment.ReconciliationStatus is not ReconciliationStatus.Matched and not ReconciliationStatus.Partial)
        {
            ExpenseDocument? read = await db.ExpenseDocuments.AsNoTracking().FirstOrDefaultAsync(d => d.PfaRegistrationId == pfa.Id && d.DocumentId == receipt.DocumentId, cancellationToken);
            payment.ReconciliationStatus = ReceiptSplit.Confidence(read?.BeneficiaryCui, pfa.Cui, payment.Category, read?.MerchantCui, approved);
        }

        DeductibilityService.Resolve(payment, rules);
        Result valid = await LedgerSupport.ValidateAsync(db, payment, cancellationToken);
        if (valid.IsFailure)
        {
            return valid;
        }

        AccountingAudit.Record(db, pfa.Id, nameof(LedgerEntry), payment.Id, "UPDATE", before,
            new { payment.Category, payment.PersonalAmount, payment.DeductibleAmount }, ExpenseNotes.Label, userContext.UserId);
        return Result.Success();
    }

    /// <summary>Nota se verifică odată cu bonul ei.</summary>
    internal static async Task ApproveAsync(IApplicationDbContext db, IReadOnlyCollection<Guid> notes, CancellationToken cancellationToken)
    {
        foreach (Document file in await db.Documents.Where(d => notes.Contains(d.Id) && d.Status == DocumentStatus.Pending).ToListAsync(cancellationToken))
        {
            file.Status = DocumentStatus.Verified;
            file.ReviewNote = null;
        }
    }
}
