using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Accounting.Ledger;

/// <summary>
/// Registrele PFAlone, completate de titular. Aceeași înregistrare manuală ca a contabilului
/// (<see cref="CreateManualLedgerEntryCommand"/>), cu motivul pus de noi: titularul își trece
/// propriile încasări și plăți, nu corectează ce a importat altcineva.
/// </summary>
public sealed record AddOwnLedgerEntryCommand(Guid PfaId, ManualLedgerEntryRequest Request) : ICommand<LedgerEntryDto>;

/// <summary>Anulează o înregistrare trecută de titular, cât timp luna ei e deschisă.</summary>
public sealed record DeleteOwnLedgerEntryCommand(Guid PfaId, Guid EntryId) : ICommand;

internal sealed class AddOwnLedgerEntryCommandHandler(ICommandHandler<CreateManualLedgerEntryCommand, LedgerEntryDto> manual)
    : ICommandHandler<AddOwnLedgerEntryCommand, LedgerEntryDto>
{
    private const string OwnEntryReason = "Înregistrare trecută de titular (PFAlone).";

    public Task<Result<LedgerEntryDto>> Handle(AddOwnLedgerEntryCommand command, CancellationToken cancellationToken) =>
        manual.Handle(
            new CreateManualLedgerEntryCommand(command.PfaId, command.Request with { Reason = OwnEntryReason }),
            cancellationToken);
}

internal sealed class DeleteOwnLedgerEntryCommandHandler(IApplicationDbContext db, IUserContext userContext)
    : ICommandHandler<DeleteOwnLedgerEntryCommand>
{
    public async Task<Result> Handle(DeleteOwnLedgerEntryCommand command, CancellationToken cancellationToken)
    {
        LedgerEntry? entry = await db.LedgerEntries
            .FirstOrDefaultAsync(e => e.Id == command.EntryId && e.PfaRegistrationId == command.PfaId, cancellationToken);

        // O înregistrare cu suma 0 e deja ștearsă.
        if (entry is null || entry.Source == LedgerSource.Manual && entry.Amount == 0)
        {
            return Result.Failure(LedgerErrors.EntryNotFound);
        }

        // Doar ce a trecut el: un rând importat sau corectat de contabil nu e al lui de șters.
        if (entry.Source != LedgerSource.Manual || entry.CreatedByUserId != userContext.UserId)
        {
            return Result.Failure(LedgerErrors.NotOwnEntry);
        }

        Result editable = await UpdateLedgerEntryCommandHandler.EnsureEditableAsync(db, entry, cancellationToken);
        if (editable.IsFailure)
        {
            return editable;
        }

        if (await IsLinkedAsync(entry, cancellationToken))
        {
            return Result.Failure(LedgerErrors.Linked);
        }

        // Nimic contabil nu se șterge fizic: rândul rămâne cu suma 0, iar ce era în el, în audit.
        AccountingAudit.Record(
            db, command.PfaId, nameof(LedgerEntry), entry.Id, "DELETE_OWN",
            new { entry.Date, entry.DocumentLabel, entry.Description, entry.TransactionType, entry.PaymentMethod, entry.Amount, entry.Category }, null,
            "Ștearsă de titular (PFAlone).", userContext.UserId);
        LedgerSupport.Void(entry, $"{entry.Description} (ștearsă de titular).");
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    /// <summary>Altceva se sprijină pe înregistrare: un document, o plată, un activ sau o corecție.</summary>
    private async Task<bool> IsLinkedAsync(LedgerEntry entry, CancellationToken cancellationToken)
    {
        Guid id = entry.Id;
        return entry.BankTransactionId is not null || entry.EFacturaMessageId is not null ||
               entry.StornoOfEntryId is not null || entry.CorrectsEntryId is not null ||
               await db.LedgerEntries.AnyAsync(e => e.StornoOfEntryId == id || e.CorrectsEntryId == id, cancellationToken) ||
               await db.PeriodCorrections.AnyAsync(c => c.LedgerEntryId == id, cancellationToken) ||
               await db.ExpenseDocuments.AnyAsync(d => d.LedgerEntryId == id, cancellationToken) ||
               await db.PfaAssets.AnyAsync(a => a.AcquisitionEntryId == id, cancellationToken) ||
               await db.NonResidentPayments.AnyAsync(p => p.LedgerEntryId == id, cancellationToken) ||
               await db.RentPayments.AnyAsync(p => p.LedgerEntryId == id, cancellationToken) ||
               await db.LedgerMatchProposals.AnyAsync(p => p.LedgerEntryId == id, cancellationToken);
    }
}
