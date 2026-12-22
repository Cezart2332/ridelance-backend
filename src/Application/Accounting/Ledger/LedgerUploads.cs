using System.Globalization;
using Application.Abstractions.Services;
using Application.Abstractions.Ai;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Application.Accounting.Declarations;
using Application.Accounting.Documents;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>Un fișier încărcat în ledger: PDF sau imagine.</summary>
public sealed record LedgerUpload(string FileName, string ContentType, byte[] Content)
{
    private static readonly string[] Extensions = [".pdf", ".png", ".jpg", ".jpeg"];

    public bool IsAllowed =>
        Extensions.Any(extension => FileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) ||
        ContentType is "application/pdf" or "image/png" or "image/jpeg";
}

internal static class LedgerUploadErrors
{
    public static readonly Error FileType = Error.Problem("Accounting.UploadFileType", "Se acceptă PDF sau imagine (PNG, JPEG).");

    public static readonly Error ZUnreadable = Error.Problem(
        "Accounting.ZReportUnreadable",
        "Raportul Z nu a putut fi citit complet (data, numărul sau totalul lipsesc). Adaugă încasarea manual.");

    public static readonly Error CashNotActive = Error.Conflict(
        "Accounting.CashNotActive",
        "Rapoartele Z se pot încărca doar cu casa de marcat activă la data raportului.");

    public static Error ExpenseDuplicate(ExpenseDocument existing) => Error.Conflict(
        "Accounting.ExpenseDocumentDuplicate",
        existing.Date is { } date
            ? $"Documentul {existing.Number ?? existing.Merchant ?? string.Empty} din {date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)} e deja în registru.".Replace("  ", " ", StringComparison.Ordinal)
            : "Documentul e deja în registru.");

    public static Error ZDuplicate(string number) => Error.Conflict("Accounting.ZReportDuplicate", $"Raportul Z nr. {number} e deja înregistrat.");

    public static async Task<Result> CheckAsync(IApplicationDbContext db, Guid pfaId, LedgerUpload file, AccountingOptions options, CancellationToken cancellationToken)
    {
        if (!file.IsAllowed)
        {
            return Result.Failure(FileType);
        }

        if (file.Content.Length > options.MaxUploadBytes)
        {
            return Result.Failure(AccountingErrors.FileTooLarge);
        }

        if (!await db.PfaRegistrations.AnyAsync(p => p.Id == pfaId, cancellationToken))
        {
            return Result.Failure(AccountingErrors.PfaNotFound);
        }

        // Doar dosarul activ; luna se verifică după ce se citește data documentului.
        return await PlatformDocumentSupport.EnsureWritableAsync(db, pfaId, string.Empty, cancellationToken);
    }
}

/// <summary><c>POST /accounting/pfas/{pfaId}/expense-documents</c> — multipart(file).</summary>
public sealed record UploadExpenseDocumentCommand(Guid PfaId, LedgerUpload File) : ICommand<ExpenseDocumentUploadResult>;

/// <summary>
/// Un document de cheltuială (spec contabilitate B6): se păstrează, se citește (comerciant, CUI,
/// dată, total, produse) și se propune plata din bancă pe care o justifică — aceeași sumă, în jurul
/// datei. Potrivirea o confirmă utilizatorul (<c>PATCH ledger</c> cu <c>sourceDocumentId</c>).
/// </summary>
internal sealed class UploadExpenseDocumentCommandHandler(
    IApplicationDbContext db,
    DeclarationFiles files,
    IReceiptExtractor extractor,
    IUserContext userContext,
    IOptions<AccountingOptions> options)
    : ICommandHandler<UploadExpenseDocumentCommand, ExpenseDocumentUploadResult>
{
    /// <summary>Categoria benzinăriilor: pe bonul lor, ce nu ține de mașină e propus personal (R30).</summary>
    private const string FuelCategory = "FUEL";

    public async Task<Result<ExpenseDocumentUploadResult>> Handle(UploadExpenseDocumentCommand command, CancellationToken cancellationToken)
    {
        Result allowed = await LedgerUploadErrors.CheckAsync(db, command.PfaId, command.File, options.Value, cancellationToken);
        if (allowed.IsFailure)
        {
            return Result.Failure<ExpenseDocumentUploadResult>(allowed.Error);
        }

        // Același fișier încărcat a doua oară e același document (ca la pfasimplu): nu se mai citește și nu
        // devine a doua plată.
        string sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(command.File.Content));
        ExpenseDocument? same = await db.ExpenseDocuments.AsNoTracking()
            .Where(d => d.PfaRegistrationId == command.PfaId && d.ContentSha256 == sha)
            .InUse(db)
            .OrderBy(d => d.UploadedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (same is not null)
        {
            if (same.LedgerEntryId is not null)
            {
                return Result.Failure<ExpenseDocumentUploadResult>(LedgerUploadErrors.ExpenseDuplicate(same));
            }

            return Existing(same);
        }

        Result<ExpenseReceiptReading> read = await extractor.ReadExpenseAsync(
            new ReceiptExtractionRequest(command.File.Content, command.File.ContentType, command.File.FileName), cancellationToken);
        // O citire eșuată nu pierde documentul: rămâne încărcat, fără propunere.
        ExpenseReceiptReading reading = read.IsSuccess ? read.Value : new ExpenseReceiptReading(null, null, null, null, []);
        string? number = reading.Number is { Length: > 0 } readNumber ? LedgerSupport.Cut(readNumber.Trim(), 64) : null;

        // Cheia naturală: același furnizor (CUI), număr, dată și total = același document, deja în registru.
        if (reading is { MerchantCui.Length: > 0, Date: { } keyDate, Total: { } keyTotal } && number is not null)
        {
            ExpenseDocument? recorded = await db.ExpenseDocuments.AsNoTracking()
                .Where(d => d.PfaRegistrationId == command.PfaId && d.LedgerEntryId != null && d.MerchantCui == reading.MerchantCui &&
                            d.Number == number && d.Date == keyDate && d.Total == keyTotal)
                .FirstOrDefaultAsync(cancellationToken);
            if (recorded is not null)
            {
                return Result.Failure<ExpenseDocumentUploadResult>(LedgerUploadErrors.ExpenseDuplicate(recorded));
            }
        }

        Document document = await files.StoreAsync(
            command.PfaId, command.File.Content, command.File.FileName, command.File.ContentType, cancellationToken, DocumentOrigin.AccountingUpload);
        LedgerRules rules = await LedgerSupport.RulesAsync(db, command.PfaId, cancellationToken);
        bool fuel = reading.Date is { } readDate &&
                    DeductibilityService.Classify(rules.Categories, readDate, reading.Merchant)?.Category == FuelCategory;
        IReadOnlyList<ExpenseLineDto> lines = ReceiptSplit.Suggest(reading.Lines ?? [], fuel);
        IReadOnlyList<string> issues = read.IsSuccess
            ? ReceiptChecks.Issues(reading, DateOnly.FromDateTime(DateTime.UtcNow), await LedgerSupport.ClosedPeriodsAsync(db, command.PfaId, cancellationToken))
            : ["Documentul nu s-a putut citi: completează datele de pe el."];

        var expense = new ExpenseDocument
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = command.PfaId,
            DocumentId = document.Id,
            Merchant = reading.Merchant,
            MerchantCui = reading.MerchantCui,
            Date = reading.Date,
            Total = reading.Total,
            ItemsJson = AccountingJson.Serialize(reading.Items),
            Number = number,
            BeneficiaryCui = reading.BeneficiaryCui is { Length: > 0 } buyer ? LedgerSupport.Cut(buyer, 16) : null,
            LinesJson = AccountingJson.Serialize(lines),
            PaymentOnReceipt = reading.PaymentOnReceipt,
            ContentSha256 = sha,
            IssuesJson = AccountingJson.Serialize(issues),
            UploadedByUserId = userContext.UserId,
            UploadedAtUtc = DateTime.UtcNow,
        };
        db.ExpenseDocuments.Add(expense);
        AccountingAudit.Record(
            db, command.PfaId, nameof(ExpenseDocument), expense.Id, "UPLOAD", null,
            new { command.File.FileName, reading.Merchant, reading.Date, reading.Total, reading.PaymentOnReceipt, issues }, null, userContext.UserId);
        await db.SaveChangesAsync(cancellationToken);

        LedgerEntryDto? proposed = await ProposeAsync(command.PfaId, reading, cancellationToken);
        return new ExpenseDocumentUploadResult(
            document.Id,
            new ExpenseDocumentExtracted(reading.Merchant, reading.MerchantCui, reading.Date, reading.Total, reading.Items, expense.Number, expense.BeneficiaryCui, lines,
                issues, reading.PaymentOnReceipt),
            proposed,
            expense.Id,
            reading.Total is { } total ? ReceiptSplit.PersonalAmount(lines, total) : 0);
    }

    /// <summary>Documentul încărcat deja și neconfirmat: aceeași citire, fără o a doua cerere la AI.</summary>
    private static ExpenseDocumentUploadResult Existing(ExpenseDocument document)
    {
        IReadOnlyList<ExpenseLineDto> lines = AccountingJson.Deserialize<List<ExpenseLineDto>>(document.LinesJson, []);
        return new ExpenseDocumentUploadResult(
            document.DocumentId,
            new ExpenseDocumentExtracted(
                document.Merchant, document.MerchantCui, document.Date, document.Total,
                AccountingJson.Deserialize<List<string>>(document.ItemsJson, []), document.Number, document.BeneficiaryCui, lines,
                AccountingJson.Deserialize<List<string>>(document.IssuesJson, []), document.PaymentOnReceipt),
            null,
            document.Id,
            document.Total is { } total ? ReceiptSplit.PersonalAmount(lines, total) : 0);
    }

    /// <summary>
    /// Plata din bancă fără document pe care bonul o poate justifica (QA 9): aceeași sumă, în jurul datei
    /// și același comerciant. Niciodată o plată de alt tip (comision bancar, transfer, impozit propus).
    /// E doar o propunere: întrebarea „Cum ai plătit?” rămâne fără răspuns preselectat.
    /// </summary>
    private async Task<LedgerEntryDto?> ProposeAsync(Guid pfaId, ExpenseReceiptReading reading, CancellationToken cancellationToken)
    {
        if (reading.Total is not { } total || reading.Date is not { } date || string.IsNullOrWhiteSpace(reading.Merchant))
        {
            return null;
        }

        int days = options.Value.ExpenseMatchDays;
        DateOnly from = date.AddDays(-days);
        DateOnly to = date.AddDays(days);
        HashSet<string> closed = await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken);
        List<LedgerEntry> candidates = await db.LedgerEntries.AsNoTracking()
            .Where(LedgerSupport.UndocumentedBankExpense(pfaId))
            .Where(e => e.Amount >= -total - 0.01m && e.Amount <= -total + 0.01m && e.Date >= from && e.Date <= to)
            .ToListAsync(cancellationToken);

        LedgerEntry? best = candidates
            .Where(e => !closed.Contains(e.AccountingPeriod) &&
                        e.Category != BankClassifications.BankFeeCategory &&
                        e.ProposedClassification == null &&
                        (CounterpartyRules.SimilarMerchant(reading.Merchant, e.Counterparty) || CounterpartyRules.SimilarMerchant(reading.Merchant, e.Description)))
            .OrderBy(e => Math.Abs(e.Date.DayNumber - date.DayNumber))
            .FirstOrDefault();
        return best is null ? null : await LedgerSupport.DtoAsync(db, best.Id, cancellationToken);
    }
}

/// <summary><c>POST /accounting/pfas/{pfaId}/z-reports</c> — multipart(file).</summary>
public sealed record UploadZReportCommand(Guid PfaId, LedgerUpload File) : ICommand<ZReportUploadResult>;

/// <summary>
/// Raportul Z (spec contabilitate B6): citire (dată, număr, total), apoi încasarea în numerar în
/// ledger (<c>INCOME</c> / <c>CASH</c> / <c>CASH_Z</c>), de verificat de utilizator. Doar cu casa de
/// marcat activă la data raportului și într-o lună deschisă; un număr Z se înregistrează o dată.
/// </summary>
internal sealed class UploadZReportCommandHandler(
    IApplicationDbContext db,
    DeclarationFiles files,
    IReceiptExtractor extractor,
    IUserContext userContext,
    IOptions<AccountingOptions> options,
    ILedgerRefresh? refresh = null)
    : ICommandHandler<UploadZReportCommand, ZReportUploadResult>
{
    public async Task<Result<ZReportUploadResult>> Handle(UploadZReportCommand command, CancellationToken cancellationToken)
    {
        Result allowed = await LedgerUploadErrors.CheckAsync(db, command.PfaId, command.File, options.Value, cancellationToken);
        if (allowed.IsFailure)
        {
            return Result.Failure<ZReportUploadResult>(allowed.Error);
        }

        Result<ZReportReading> read = await extractor.ReadZReportAsync(
            new ReceiptExtractionRequest(command.File.Content, command.File.ContentType, command.File.FileName), cancellationToken);
        if (read.IsFailure || read.Value is not { Date: { } date, Total: { } total, ZNumber: { Length: > 0 } number } || total <= 0)
        {
            return Result.Failure<ZReportUploadResult>(LedgerUploadErrors.ZUnreadable);
        }

        CashRegisterState? cash = await db.CashRegisterStates.AsNoTracking().FirstOrDefaultAsync(c => c.PfaRegistrationId == command.PfaId, cancellationToken);
        if (cash is not { Status: CashRegisterStatus.Active, ActivationDate: { } activated } || activated > date)
        {
            return Result.Failure<ZReportUploadResult>(LedgerUploadErrors.CashNotActive);
        }

        Result open = await PlatformDocumentSupport.EnsureWritableAsync(db, command.PfaId, LedgerSupport.PeriodOf(date), cancellationToken);
        if (open.IsFailure)
        {
            return Result.Failure<ZReportUploadResult>(open.Error);
        }

        string zNumber = number.Trim();
        // Și declarat de PFA ca „0125”: același raport, o singură încasare.
        List<string> sameDay = await db.ZReports
            .Where(z => z.PfaRegistrationId == command.PfaId && z.Date == date)
            .Select(z => z.ZNumber)
            .ToListAsync(cancellationToken);
        if (sameDay.Exists(existing => ZNumbers.Same(existing, zNumber)))
        {
            return Result.Failure<ZReportUploadResult>(LedgerUploadErrors.ZDuplicate(zNumber));
        }

        Document document = await files.StoreAsync(
            command.PfaId, command.File.Content, command.File.FileName, command.File.ContentType, cancellationToken, DocumentOrigin.AccountingUpload);
        LedgerEntry entry = LedgerSupport.New(
            command.PfaId,
            date,
            LedgerSource.CashZ,
            $"{command.PfaId:N}:{date:yyyyMMdd}:Z{zNumber}",
            $"Raport Z nr. {zNumber}",
            null,
            $"Încasări numerar, raport Z nr. {zNumber}",
            LedgerTransactionType.Income,
            PaymentMethod.Cash,
            total,
            "RON",
            // Câmpurile citite le confirmă utilizatorul, prin „Verifică”.
            LedgerEntryStatus.NeedsReview,
            new HashSet<string>());
        entry.SourceDocumentId = document.Id;
        entry.CreatedByUserId = userContext.UserId;
        var report = new ZReport
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = command.PfaId,
            Date = date,
            ZNumber = zNumber,
            Total = total,
            TotalCash = total,
            TotalCard = 0,
            DocumentId = document.Id,
            LedgerEntryId = entry.Id,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.LedgerEntries.Add(entry);
        db.ZReports.Add(report);
        // R12: bonurile deja primite pentru ziua raportului îi verifică totalul.
        await ZControls.CheckAsync(db, report, cancellationToken);
        AccountingAudit.Record(
            db, command.PfaId, nameof(ZReport), report.Id, "UPLOAD", null,
            new { date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), zNumber, total }, null, userContext.UserId);
        await db.SaveChangesAsync(cancellationToken);
        refresh?.Request(command.PfaId);

        return new ZReportUploadResult(new ZReportExtracted(date, zNumber, total), await LedgerSupport.DtoAsync(db, entry.Id, cancellationToken));
    }
}
