using System.Text.Json.Serialization;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Application.Accounting.Declarations;
using Application.Accounting.Documents;
using Application.Accounting.Ledger;
using Application.Accounting.Pfas;
using Application.Payments;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.CashRegister;

/// <summary>Starea unui raport Z în evidență, cum o vede PFA-ul.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<ClientZReportState>))]
public enum ClientZReportState
{
    /// <summary>Încasarea e în RJIP.</summary>
    Registered = 0,

    /// <summary>Contabilul o verifică (bonuri care nu dau totalul, lună închisă la import).</summary>
    InReview = 1,

    /// <summary>Raport cu zero: nu e nimic de înregistrat.</summary>
    Zero = 2,
}

/// <summary>Starea închiderii unei luni.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<ClientCashMonthState>))]
public enum ClientCashMonthState
{
    Confirmed = 0,

    /// <summary>MF diferit de rapoartele Z, lună încă în curs sau raport Z schimbat după confirmare.</summary>
    ToVerify = 1,
}

public sealed record ClientCashFile(Guid Id, string Name);

public sealed record ClientZReport(
    Guid Id, DateOnly Date, string Number, decimal Cash, ClientCashFile? File, ClientZReportState State, bool CanEdit);

public sealed record ClientCashMonth(string Period, decimal Cash, ClientCashMonthState State, IReadOnlyList<ClientCashFile> Files);

/// <param name="Today">Ziua curentă în România: nicio dată de raport nu o depășește.</param>
public sealed record ClientCashRegister(
    bool Active, DateOnly Today, IReadOnlyList<ClientZReport> Reports, IReadOnlyList<ClientCashMonth> Months);

/// <summary><c>GET /pfa/cash-register</c></summary>
public sealed record GetClientCashRegisterQuery : IQuery<ClientCashRegister>;

/// <summary><c>POST /pfa/cash-register/activate</c></summary>
public sealed record ActivateClientCashRegisterCommand : ICommand<ClientCashRegister>;

/// <summary><c>POST /pfa/cash-register/z-reports</c> sau <c>PUT …/{id}</c>: data, numărul și numerarul de pe raport.</summary>
public sealed record SaveClientZReportCommand(Guid? Id, DateOnly Date, string Number, decimal Cash, LedgerUpload? File)
    : ICommand<ClientCashRegister>;

/// <summary><c>DELETE /pfa/cash-register/z-reports/{id}</c></summary>
public sealed record DeleteClientZReportCommand(Guid Id) : ICommand<ClientCashRegister>;

/// <summary><c>PUT /pfa/cash-register/months/{period}</c>: numerarul din raportul MF al lunii.</summary>
public sealed record CloseClientCashMonthCommand(string Period, decimal Cash, IReadOnlyList<LedgerUpload> Files)
    : ICommand<ClientCashRegister>;

internal static class ClientCashErrors
{
    public static readonly Error NotActive = Error.Conflict("CashRegister.NotActive", "Activează mai întâi casa de marcat.");

    public static readonly Error InvalidReport = Error.Problem(
        "CashRegister.InvalidReport", "Verifică data, numărul Z și suma (maximum două zecimale).");

    public static readonly Error FutureDate = Error.Problem("CashRegister.FutureDate", "Data raportului nu poate fi în viitor.");

    public static readonly Error InvalidMonth = Error.Problem("CashRegister.InvalidMonth", "Selectează luna și introdu o sumă validă.");

    public static readonly Error Duplicate = Error.Conflict(
        "CashRegister.Duplicate", "Acest număr Z există deja. Pentru un aparat înlocuit, contactează suportul.");

    public static readonly Error NotFound = Error.NotFound("CashRegister.NotFound", "Raportul Z nu există.");

    public static readonly Error NotOwn = Error.Conflict(
        "CashRegister.NotOwn", "Raportul Z a fost înregistrat de contabil. Scrie-i pentru orice corectură.");
}

/// <summary>
/// „Casă de marcat” (înlocuiește FiscalLink): PFA-ul își declară singur rapoartele Z, fără aparat conectat.
/// Un raport Z e o singură încasare numerar în ledger (R10), ca la încărcarea contabilului; raportul MF
/// verifică luna și nu creează nimic.
/// </summary>
internal static class ClientCashSupport
{
    public const int NumberLength = 30;

    /// <summary>Peste orice zi reală de numerar; oprește o virgulă uitată.</summary>
    public const decimal MaxCash = 1_000_000m;

    public static DateOnly Today() =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, PfaDashboard.PfaDashboardPeriod.RomaniaTimeZone()));

    public static bool ValidCash(decimal cash) => cash is >= 0 and <= MaxCash && LedgerInvariants.Round(cash) == cash;

    /// <summary>Activată de PFA, sau activă deja la contabil.</summary>
    public static bool IsActive(CashRegisterState? cash) =>
        cash is not null && (cash.ClientEnabledAtUtc is not null || cash.Status == CashRegisterStatus.Active);

    /// <summary>PFA-ul utilizatorului, cu casa de marcat activată.</summary>
    public static async Task<Result<Guid>> ActivePfaAsync(IApplicationDbContext db, Guid userId, CancellationToken cancellationToken)
    {
        if (await ClientAccountingScope.PfaIdAsync(db, userId, cancellationToken) is not { } pfaId)
        {
            return Result.Failure<Guid>(ClientLedger.NoPfa);
        }

        CashRegisterState? cash = await db.CashRegisterStates.AsNoTracking().FirstOrDefaultAsync(c => c.PfaRegistrationId == pfaId, cancellationToken);
        return IsActive(cash) ? pfaId : Result.Failure<Guid>(ClientCashErrors.NotActive);
    }

    public static async Task<ClientCashRegister> ReadAsync(IApplicationDbContext db, Guid pfaId, Guid userId, CancellationToken cancellationToken)
    {
        CashRegisterState? cash = await db.CashRegisterStates.AsNoTracking().FirstOrDefaultAsync(c => c.PfaRegistrationId == pfaId, cancellationToken);
        List<ZReport> reports = await db.ZReports.AsNoTracking()
            .Where(z => z.PfaRegistrationId == pfaId)
            .OrderByDescending(z => z.Date).ThenByDescending(z => z.CreatedAtUtc)
            .ToListAsync(cancellationToken);
        List<CashRegisterMonth> months = await db.CashRegisterMonths.AsNoTracking()
            .Where(m => m.PfaRegistrationId == pfaId)
            .OrderByDescending(m => m.Period)
            .ToListAsync(cancellationToken);

        var entryIds = reports.Select(z => z.LedgerEntryId).OfType<Guid>().ToList();
        Dictionary<Guid, LedgerEntry> entries = await db.LedgerEntries.AsNoTracking()
            .Where(e => entryIds.Contains(e.Id))
            .ToDictionaryAsync(e => e.Id, cancellationToken);
        var monthIds = months.Select(m => m.Id).ToList();
        List<CashRegisterMonthDocument> monthFiles = await db.CashRegisterMonthDocuments.AsNoTracking()
            .Where(d => monthIds.Contains(d.CashRegisterMonthId))
            .OrderBy(d => d.CreatedAtUtc)
            .ToListAsync(cancellationToken);
        var documentIds = reports.Select(z => z.DocumentId).OfType<Guid>().Concat(monthFiles.Select(f => f.DocumentId)).Distinct().ToList();
        Dictionary<Guid, string> names = await db.Documents.AsNoTracking()
            .Where(d => documentIds.Contains(d.Id))
            .ToDictionaryAsync(d => d.Id, d => d.OriginalFileName, cancellationToken);
        HashSet<string> closed = await LedgerSupport.ClosedPeriodsAsync(db, pfaId, cancellationToken);

        ClientCashFile? File(Guid? id) => id is { } value && names.TryGetValue(value, out string? name) ? new ClientCashFile(value, name) : null;
        LedgerEntry? Entry(ZReport z) => z.LedgerEntryId is { } id ? entries.GetValueOrDefault(id) : null;

        var zByMonth = reports.GroupBy(z => LedgerSupport.PeriodOf(z.Date)).ToDictionary(g => g.Key, g => g.Sum(CashOf));
        return new ClientCashRegister(
            IsActive(cash),
            Today(),
            [.. reports.Select(z => new ClientZReport(
                z.Id, z.Date, z.ZNumber, CashOf(z), File(z.DocumentId), StateOf(Entry(z)),
                z.DeclaredByUserId == userId && !closed.Contains(LedgerSupport.PeriodOf(z.Date)) && Entry(z)?.Status != LedgerEntryStatus.Locked))],
            [.. months.Select(m => new ClientCashMonth(
                m.Period, m.Cash,
                m.Confirmed && m.Cash == zByMonth.GetValueOrDefault(m.Period) ? ClientCashMonthState.Confirmed : ClientCashMonthState.ToVerify,
                [.. monthFiles.Where(f => f.CashRegisterMonthId == m.Id).Select(f => File(f.DocumentId)).OfType<ClientCashFile>()]))]);
    }

    public static decimal CashOf(ZReport report) => report.TotalCash ?? report.Total;

    private static ClientZReportState StateOf(LedgerEntry? entry) => entry switch
    {
        null => ClientZReportState.Zero,
        { ClosedPeriodFlag: true } or { ReconciliationStatus: ReconciliationStatus.NeedsReview } => ClientZReportState.InReview,
        _ => ClientZReportState.Registered,
    };

    /// <summary>Un raport Z schimbat cere reconfirmarea lunii lui.</summary>
    public static async Task ReopenMonthAsync(IApplicationDbContext db, Guid pfaId, string period, CancellationToken cancellationToken)
    {
        CashRegisterMonth? month = await db.CashRegisterMonths
            .SingleOrDefaultAsync(m => m.PfaRegistrationId == pfaId && m.Period == period && m.Confirmed, cancellationToken);
        if (month is not null)
        {
            month.Confirmed = false;
            month.UpdatedAtUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// Înregistrarea rămâne în ledger, cu suma 0 și motivul ei: nimic contabil nu se șterge fizic. Cheia de
    /// import se eliberează, ca același raport să poată fi declarat din nou.
    /// </summary>
    public static void VoidEntry(LedgerEntry entry)
    {
        entry.ExternalId = entry.ExternalId is null ? null : $"{entry.ExternalId}:void:{Guid.NewGuid():N}";
        entry.Amount = 0;
        entry.TransactionType = LedgerTransactionType.Other;
        entry.Status = LedgerEntryStatus.Verified;
        entry.ReconciliationStatus = ReconciliationStatus.Matched;
        entry.Description = LedgerSupport.Cut($"Anulată: {entry.DocumentLabel} șters de PFA.", LedgerSupport.DescriptionLength);
    }
}

internal sealed class GetClientCashRegisterQueryHandler(IApplicationDbContext db, IUserContext userContext)
    : IQueryHandler<GetClientCashRegisterQuery, ClientCashRegister>
{
    public async Task<Result<ClientCashRegister>> Handle(GetClientCashRegisterQuery query, CancellationToken cancellationToken) =>
        await ClientAccountingScope.PfaIdAsync(db, userContext.UserId, cancellationToken) is { } pfaId
            ? await ClientCashSupport.ReadAsync(db, pfaId, userContext.UserId, cancellationToken)
            : Result.Failure<ClientCashRegister>(ClientLedger.NoPfa);
}

internal sealed class ActivateClientCashRegisterCommandHandler(IApplicationDbContext db, IUserContext userContext)
    : ICommandHandler<ActivateClientCashRegisterCommand, ClientCashRegister>
{
    public async Task<Result<ClientCashRegister>> Handle(ActivateClientCashRegisterCommand command, CancellationToken cancellationToken)
    {
        Guid userId = userContext.UserId;
        if (await ClientAccountingScope.PfaIdAsync(db, userId, cancellationToken) is not { } pfaId)
        {
            return Result.Failure<ClientCashRegister>(ClientLedger.NoPfa);
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, pfaId, string.Empty, cancellationToken);
        if (writable.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(writable.Error);
        }

        CashRegisterState cash = await db.CashRegisterStates.FirstOrDefaultAsync(c => c.PfaRegistrationId == pfaId, cancellationToken)
            ?? db.CashRegisterStates.Add(new CashRegisterState { PfaRegistrationId = pfaId }).Entity;
        if (cash.ClientEnabledAtUtc is null)
        {
            var before = new { cash.CashRequested, cash.Status };
            cash.ClientEnabledAtUtc = DateTime.UtcNow;

            // Același lucru cu un DA la întrebarea despre numerar: verificarea casei rămâne a contabilului.
            cash.CashRequested = true;
            cash.CashRequestedAnsweredAtUtc ??= DateTime.UtcNow;
            if (cash.Status == CashRegisterStatus.NotRequiredCurrentConfiguration)
            {
                cash.Status = CashRegisterStatus.Pending;
            }

            cash.UpdatedAtUtc = DateTime.UtcNow;
            AccountingAudit.Record(db, pfaId, nameof(CashRegisterState), pfaId, "CLIENT_ACTIVATE", before,
                new { cash.CashRequested, cash.Status, cash.ClientEnabledAtUtc }, null, userId);
            await db.SaveChangesAsync(cancellationToken);
        }

        return await ClientCashSupport.ReadAsync(db, pfaId, userId, cancellationToken);
    }
}

internal sealed class SaveClientZReportCommandHandler(
    IApplicationDbContext db,
    DeclarationFiles files,
    IUserContext userContext,
    IOptions<AccountingOptions> options)
    : ICommandHandler<SaveClientZReportCommand, ClientCashRegister>
{
    public async Task<Result<ClientCashRegister>> Handle(SaveClientZReportCommand command, CancellationToken cancellationToken)
    {
        Guid userId = userContext.UserId;
        Result<Guid> active = await ClientCashSupport.ActivePfaAsync(db, userId, cancellationToken);
        if (active.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(active.Error);
        }

        Guid pfaId = active.Value;
        string number = command.Number?.Trim() ?? string.Empty;
        if (number.Length is 0 or > ClientCashSupport.NumberLength || command.Date == default || !ClientCashSupport.ValidCash(command.Cash))
        {
            return Result.Failure<ClientCashRegister>(ClientCashErrors.InvalidReport);
        }

        if (command.Date > ClientCashSupport.Today())
        {
            return Result.Failure<ClientCashRegister>(ClientCashErrors.FutureDate);
        }

        ZReport? report = command.Id is { } id
            ? await db.ZReports.SingleOrDefaultAsync(z => z.Id == id && z.PfaRegistrationId == pfaId, cancellationToken)
            : null;
        Result allowed = await CheckAsync(command, report, pfaId, userId, number, cancellationToken);
        if (allowed.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(allowed.Error);
        }

        Document? document = command.File is { } file
            ? await files.StoreAsync(pfaId, file.Content, file.FileName, file.ContentType, cancellationToken, DocumentOrigin.AccountingUpload)
            : null;

        object? before = report is null ? null : new { report.Date, report.ZNumber, Cash = report.Total, report.DocumentId };
        if (report is null)
        {
            report = new ZReport { Id = Guid.NewGuid(), PfaRegistrationId = pfaId, DeclaredByUserId = userId, CreatedAtUtc = DateTime.UtcNow };
            db.ZReports.Add(report);
        }
        else
        {
            await ClientCashSupport.ReopenMonthAsync(db, pfaId, LedgerSupport.PeriodOf(report.Date), cancellationToken);
            report.UpdatedAtUtc = DateTime.UtcNow;
        }

        report.Date = command.Date;
        report.ZNumber = number;
        report.Total = command.Cash;
        report.TotalCash = command.Cash;
        report.TotalCard = 0;
        report.DocumentId = document?.Id ?? report.DocumentId;
        await ApplyIncomeAsync(report, userId, cancellationToken);
        await ClientCashSupport.ReopenMonthAsync(db, pfaId, LedgerSupport.PeriodOf(report.Date), cancellationToken);
        await ZControls.CheckAsync(db, report, cancellationToken);

        AccountingAudit.Record(db, pfaId, nameof(ZReport), report.Id, before is null ? "CLIENT_DECLARE" : "CLIENT_UPDATE", before,
            new { report.Date, report.ZNumber, Cash = report.Total, report.DocumentId }, null, userId);
        await db.SaveChangesAsync(cancellationToken);
        return await ClientCashSupport.ReadAsync(db, pfaId, userId, cancellationToken);
    }

    private async Task<Result> CheckAsync(
        SaveClientZReportCommand command, ZReport? report, Guid pfaId, Guid userId, string number, CancellationToken cancellationToken)
    {
        if (command.Id is not null)
        {
            Result editable = await ClientZReports.EnsureEditableAsync(db, report, userId, cancellationToken);
            if (editable.IsFailure)
            {
                return editable;
            }
        }

        Result open = await PlatformDocumentSupport.EnsureWritableAsync(db, pfaId, LedgerSupport.PeriodOf(command.Date), cancellationToken);
        if (open.IsFailure)
        {
            return open;
        }

        if (command.File is { } file)
        {
            Result upload = await LedgerUploadErrors.CheckAsync(db, pfaId, file, options.Value, cancellationToken);
            if (upload.IsFailure)
            {
                return upload;
            }
        }

        List<string> numbers = await db.ZReports
            .Where(z => z.PfaRegistrationId == pfaId && z.Id != command.Id)
            .Select(z => z.ZNumber)
            .ToListAsync(cancellationToken);
        return numbers.Exists(existing => ZNumbers.Same(existing, number)) ? Result.Failure(ClientCashErrors.Duplicate) : Result.Success();
    }

    /// <summary>Încasarea numerar a raportului, în pas cu el; un raport cu zero nu are încasare.</summary>
    private async Task ApplyIncomeAsync(ZReport report, Guid userId, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = report.LedgerEntryId is { } entryId
            ? await db.LedgerEntries.SingleOrDefaultAsync(e => e.Id == entryId, cancellationToken)
            : null;
        if (report.Total == 0)
        {
            report.LedgerEntryId = null;
            if (entry is not null)
            {
                ClientCashSupport.VoidEntry(entry);
            }

            return;
        }

        // PFAlone își ține singur registrele: ce trece el e verificat. La PFA Full rămâne de văzut de contabil.
        LedgerEntryStatus status = await PlanAccess.ManagesOwnBooksAsync(db, userId, cancellationToken)
            ? LedgerEntryStatus.Verified
            : LedgerEntryStatus.AutoImported;
        LedgerEntry income = LedgerSupport.New(
            report.PfaRegistrationId, report.Date, LedgerSource.CashZ,
            $"{report.PfaRegistrationId:N}:{report.Date:yyyyMMdd}:Z{report.ZNumber}",
            $"Raport Z nr. {report.ZNumber}", null, $"Încasări numerar, raport Z nr. {report.ZNumber}",
            LedgerTransactionType.Income, PaymentMethod.Cash, report.Total, "RON", status, new HashSet<string>());
        if (entry is null)
        {
            income.CreatedByUserId = userId;
            income.SourceDocumentId = report.DocumentId;
            report.LedgerEntryId = income.Id;
            db.LedgerEntries.Add(income);
            return;
        }

        entry.Date = income.Date;
        entry.AccountingPeriod = income.AccountingPeriod;
        entry.ExternalId = income.ExternalId;
        entry.DocumentLabel = income.DocumentLabel;
        entry.Description = income.Description;
        entry.Amount = income.Amount;
        entry.Status = status;
        entry.SourceDocumentId = report.DocumentId;
    }
}

internal static class ClientZReports
{
    /// <summary>Doar ce a declarat el, cât timp luna e deschisă și înregistrarea neblocată.</summary>
    public static async Task<Result> EnsureEditableAsync(IApplicationDbContext db, ZReport? report, Guid userId, CancellationToken cancellationToken)
    {
        if (report is null)
        {
            return Result.Failure(ClientCashErrors.NotFound);
        }

        if (report.DeclaredByUserId != userId)
        {
            return Result.Failure(ClientCashErrors.NotOwn);
        }

        if (report.LedgerEntryId is { } entryId &&
            await db.LedgerEntries.AnyAsync(e => e.Id == entryId && e.Status == LedgerEntryStatus.Locked, cancellationToken))
        {
            return Result.Failure(LedgerErrors.Locked);
        }

        return await PlatformDocumentSupport.EnsureWritableAsync(db, report.PfaRegistrationId, LedgerSupport.PeriodOf(report.Date), cancellationToken);
    }
}

internal sealed class DeleteClientZReportCommandHandler(IApplicationDbContext db, IUserContext userContext)
    : ICommandHandler<DeleteClientZReportCommand, ClientCashRegister>
{
    public async Task<Result<ClientCashRegister>> Handle(DeleteClientZReportCommand command, CancellationToken cancellationToken)
    {
        Guid userId = userContext.UserId;
        Result<Guid> active = await ClientCashSupport.ActivePfaAsync(db, userId, cancellationToken);
        if (active.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(active.Error);
        }

        Guid pfaId = active.Value;
        ZReport? report = await db.ZReports.SingleOrDefaultAsync(z => z.Id == command.Id && z.PfaRegistrationId == pfaId, cancellationToken);
        Result editable = await ClientZReports.EnsureEditableAsync(db, report, userId, cancellationToken);
        if (editable.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(editable.Error);
        }

        report!.VoidedAtUtc = DateTime.UtcNow;
        report.UpdatedAtUtc = report.VoidedAtUtc;
        if (report.LedgerEntryId is { } entryId)
        {
            ClientCashSupport.VoidEntry(await db.LedgerEntries.SingleAsync(e => e.Id == entryId, cancellationToken));
        }

        // Bonurile importate rămân, dar nu mai țin de un raport șters.
        List<FiscalReceipt> receipts = await db.FiscalReceipts.Where(r => r.ZReportId == report.Id).ToListAsync(cancellationToken);
        receipts.ForEach(r => r.ZReportId = null);
        await ClientCashSupport.ReopenMonthAsync(db, pfaId, LedgerSupport.PeriodOf(report.Date), cancellationToken);
        AccountingAudit.Record(db, pfaId, nameof(ZReport), report.Id, "CLIENT_DELETE",
            new { report.Date, report.ZNumber, Cash = report.Total, report.DocumentId }, null, null, userId);
        await db.SaveChangesAsync(cancellationToken);
        return await ClientCashSupport.ReadAsync(db, pfaId, userId, cancellationToken);
    }
}

internal sealed class CloseClientCashMonthCommandHandler(
    IApplicationDbContext db,
    DeclarationFiles files,
    IUserContext userContext,
    IOptions<AccountingOptions> options)
    : ICommandHandler<CloseClientCashMonthCommand, ClientCashRegister>
{
    public async Task<Result<ClientCashRegister>> Handle(CloseClientCashMonthCommand command, CancellationToken cancellationToken)
    {
        Guid userId = userContext.UserId;
        Result<Guid> active = await ClientCashSupport.ActivePfaAsync(db, userId, cancellationToken);
        if (active.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(active.Error);
        }

        Guid pfaId = active.Value;
        string current = LedgerSupport.PeriodOf(ClientCashSupport.Today());
        if (!PlatformDocumentSupport.IsValidPeriod(command.Period) || string.CompareOrdinal(command.Period, current) > 0 ||
            !ClientCashSupport.ValidCash(command.Cash))
        {
            return Result.Failure<ClientCashRegister>(ClientCashErrors.InvalidMonth);
        }

        foreach (LedgerUpload file in command.Files)
        {
            Result upload = await LedgerUploadErrors.CheckAsync(db, pfaId, file, options.Value, cancellationToken);
            if (upload.IsFailure)
            {
                return Result.Failure<ClientCashRegister>(upload.Error);
            }
        }

        Result writable = await PlatformDocumentSupport.EnsureWritableAsync(db, pfaId, string.Empty, cancellationToken);
        if (writable.IsFailure)
        {
            return Result.Failure<ClientCashRegister>(writable.Error);
        }

        CashRegisterMonth? month = await db.CashRegisterMonths
            .SingleOrDefaultAsync(m => m.PfaRegistrationId == pfaId && m.Period == command.Period, cancellationToken);
        object? before = month is null ? null : new { month.Cash, month.Confirmed };
        if (month is null)
        {
            month = new CashRegisterMonth { Id = Guid.NewGuid(), PfaRegistrationId = pfaId, Period = command.Period, CreatedAtUtc = DateTime.UtcNow };
            db.CashRegisterMonths.Add(month);
        }

        month.Cash = command.Cash;

        // O lună încă în curs se poate trece, dar nu e închisă până nu se termină.
        month.Confirmed = string.CompareOrdinal(command.Period, current) < 0;
        month.UpdatedAtUtc = DateTime.UtcNow;
        foreach (LedgerUpload file in command.Files)
        {
            Document document = await files.StoreAsync(pfaId, file.Content, file.FileName, file.ContentType, cancellationToken, DocumentOrigin.AccountingUpload);
            db.CashRegisterMonthDocuments.Add(new CashRegisterMonthDocument
            {
                Id = Guid.NewGuid(),
                CashRegisterMonthId = month.Id,
                DocumentId = document.Id,
                CreatedAtUtc = DateTime.UtcNow,
            });
        }

        AccountingAudit.Record(db, pfaId, nameof(CashRegisterMonth), month.Id, "CLIENT_CLOSE_MONTH", before,
            new { month.Period, month.Cash, month.Confirmed, Files = command.Files.Count }, null, userId);
        await db.SaveChangesAsync(cancellationToken);
        return await ClientCashSupport.ReadAsync(db, pfaId, userId, cancellationToken);
    }
}
