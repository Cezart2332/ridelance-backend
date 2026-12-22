using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Ledger;
using Domain.Documents;
using Domain.Payments;
using Domain.PfaRegistrations;
using Domain.Users;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Admin;

public sealed record GetAdminPfaDetailQuery(Guid PfaRegistrationId) : IQuery<AdminPfaDetailResponse>;

internal sealed class GetAdminPfaDetailQueryHandler(IApplicationDbContext context)
    : IQueryHandler<GetAdminPfaDetailQuery, AdminPfaDetailResponse>
{
    public async Task<Result<AdminPfaDetailResponse>> Handle(
        GetAdminPfaDetailQuery query,
        CancellationToken cancellationToken)
    {
        PfaRegistration? pfa = await context.PfaRegistrations
            .AsNoTracking()
            .Include(p => p.User)
            .Include(p => p.Documents)
            .SingleOrDefaultAsync(p => p.Id == query.PfaRegistrationId, cancellationToken);

        if (pfa is null)
        {
            // Client fără dosar încă (n-a ajuns la pasul 2): lista îl adresează prin cont.
            AdminPfaDetailResponse? account = await ForAccountWithoutRegistrationAsync(query.PfaRegistrationId, cancellationToken);

            return account is null
                ? Result.Failure<AdminPfaDetailResponse>(
                    Error.NotFound("Pfa.NotFound", "Înregistrarea PFA nu a fost găsită."))
                : account;
        }

        // Documentele care justifică deja o plată luată în calcul nu mai sunt de verificat.
        IQueryable<Guid> settledIds = DocumentReviews.SettledDocumentIds(context);
        List<Guid> settled = await context.Documents.AsNoTracking()
            .Where(d => d.PfaRegistrationId == pfa.Id && d.Status == DocumentStatus.Pending && settledIds.Contains(d.Id))
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        List<Document> unsettled = [.. pfa.Documents.Where(d => !settled.Contains(d.Id))];

        UserSubscription? subscription = await context.UserSubscriptions
            .AsNoTracking()
            .Where(s => s.UserId == pfa.UserId)
            .OrderByDescending(s => s.CreatedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        List<PaymentRecord> payments = await context.PaymentRecords
            .AsNoTracking()
            .Where(p => p.UserId == pfa.UserId)
            .OrderByDescending(p => p.CreatedAtUtc)
            .ToListAsync(cancellationToken);

        PfaMonthlyIncome? currentMonthIncome = await context.PfaMonthlyIncomes
            .AsNoTracking()
            .Where(i =>
                i.PfaRegistrationId == pfa.Id &&
                i.Year == DateTime.UtcNow.Year &&
                i.Month == DateTime.UtcNow.Month)
            .FirstOrDefaultAsync(cancellationToken);

        PfaMonthlyIncome? lastProcessedIncome = await context.PfaMonthlyIncomes
            .AsNoTracking()
            .Where(i => i.PfaRegistrationId == pfa.Id && i.IsProcessed)
            .OrderByDescending(i => i.Year)
            .ThenByDescending(i => i.Month)
            .FirstOrDefaultAsync(cancellationToken);

        string internalNote = await context.PfaInternalNotes
            .AsNoTracking()
            .Where(n => n.PfaRegistrationId == pfa.Id)
            .OrderByDescending(n => n.UpdatedAtUtc ?? n.CreatedAtUtc)
            .Select(n => n.Content)
            .FirstOrDefaultAsync(cancellationToken) ?? string.Empty;

        List<AdminPfaActivityLogRow> logs = await context.PfaActivityLogs
            .AsNoTracking()
            .Include(l => l.PerformedByUser)
            .Where(l => l.PfaRegistrationId == pfa.Id)
            .OrderByDescending(l => l.CreatedAtUtc)
            .Take(20)
            .Select(l => new AdminPfaActivityLogRow(
                l.Id,
                l.Description,
                l.CreatedAtUtc,
                $"{l.PerformedByUser.FirstName} {l.PerformedByUser.LastName}"))
            .ToListAsync(cancellationToken);

        DateTime? chatActivityAtUtc = await context.ChatRooms
            .AsNoTracking()
            .Where(r => r.ClientUserId == pfa.UserId)
            .OrderByDescending(r => r.LastMessageAtUtc)
            .Select(r => (DateTime?)r.LastMessageAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        DateTime? lastActivityAtUtc = GetAdminOverviewQueryHandler.LatestActivity(
            pfa.User.LastActivityAtUtc,
            chatActivityAtUtc);

        string? lastProcessedMonth = lastProcessedIncome is null
            ? null
            : $"{lastProcessedIncome.Month:00}/{lastProcessedIncome.Year}";

        long? priceBani = subscription is null
            ? null
            : AdminBillingLabels.PriceBani(subscription);

        var response = new AdminPfaDetailResponse(
            pfa.Id,
            pfa.UserId,
            GetAdminOverviewQueryHandler.CompanyName(pfa),
            GetAdminOverviewQueryHandler.HolderName(pfa),
            pfa.User.Email,
            pfa.Phone ?? "Telefon necompletat",
            pfa.User.IsSuspended ? "Suspendat" : GetAdminOverviewQueryHandler.AccountStatus(pfa.Status, subscription?.Status),
            AdminBillingLabels.PlanLabel(subscription?.Plan),
            GetAdminOverviewQueryHandler.SubscriptionStatusLabel(subscription),
            pfa.RegistrationType.ToString(),
            GetAdminOverviewQueryHandler.CurrentMonthStatus(currentMonthIncome, unsettled),
            lastActivityAtUtc is null ? "Fără activitate" : GetAdminOverviewQueryHandler.RelativeTime(lastActivityAtUtc.Value),
            priceBani,
            subscription?.CreatedAtUtc,
            subscription?.NextBillingDateUtc,
            payments.FirstOrDefault(p => p.Status == PaymentStatus.Succeeded)?.CreatedAtUtc,
            payments.Count(p => p.Status == PaymentStatus.Failed),
            null,
            GetAdminOverviewQueryHandler.CustomerAge(pfa.CreatedAtUtc),
            lastProcessedMonth,
            pfa.Documents.Count(d => d.Status == DocumentStatus.Rejected),
            unsettled.Count(d => d.Status == DocumentStatus.Pending),
            internalNote,
            logs,
            subscription?.BcrDiscountRequestedAtUtc is not null,
            subscription?.BcrDiscountConfirmedAtUtc);

        return response;
    }

    /// <summary>
    /// Fișa unui client care și-a făcut contul, dar n-a ajuns încă la pasul în care se creează
    /// dosarul PFA. Are doar ce ține de cont: date de contact, activitate, actele de eligibilitate.
    /// </summary>
    private async Task<AdminPfaDetailResponse?> ForAccountWithoutRegistrationAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        User? user = await context.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(u => u.Id == userId && u.Role == UserRole.Client, cancellationToken);

        if (user is null)
        {
            return null;
        }

        List<DocumentStatus> documentStatuses = await context.Documents
            .AsNoTracking()
            .Where(d => d.UserId == userId)
            .Select(d => d.Status)
            .ToListAsync(cancellationToken);

        DateTime? chatActivityAtUtc = await context.ChatRooms
            .AsNoTracking()
            .Where(r => r.ClientUserId == userId)
            .OrderByDescending(r => r.LastMessageAtUtc)
            .Select(r => (DateTime?)r.LastMessageAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        DateTime? lastActivityAtUtc = GetAdminOverviewQueryHandler.LatestActivity(user.LastActivityAtUtc, chatActivityAtUtc);

        string name = UserDisplayName.Of(user.FirstName, user.LastName, user.Email);

        return new AdminPfaDetailResponse(
            user.Id,
            user.Id,
            name,
            name,
            user.Email,
            user.PhoneNumber ?? "Telefon necompletat",
            user.IsSuspended ? "Suspendat" : "Cont nou",
            AdminBillingLabels.PlanLabel(null),
            GetAdminOverviewQueryHandler.SubscriptionStatusLabel((SubscriptionStatus?)null),
            string.Empty,
            "Fără dosar PFA",
            lastActivityAtUtc is null ? "Fără activitate" : GetAdminOverviewQueryHandler.RelativeTime(lastActivityAtUtc.Value),
            null,
            null,
            null,
            null,
            0,
            null,
            GetAdminOverviewQueryHandler.CustomerAge(user.CreatedAtUtc),
            null,
            documentStatuses.Count(status => status == DocumentStatus.Rejected),
            documentStatuses.Count(status => status == DocumentStatus.Pending),
            string.Empty,
            []);
    }
}
