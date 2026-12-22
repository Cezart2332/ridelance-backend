using System.Text.Json;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Domain.AppSettings;
using Domain.DeveloperRewards;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Admin.DeveloperRewards;

internal sealed class GetDeveloperRewardsQueryHandler(IApplicationDbContext db, IDateTimeProvider clock)
    : IQueryHandler<GetDeveloperRewardsQuery, DeveloperRewardsResponse>
{
    public async Task<Result<DeveloperRewardsResponse>> Handle(GetDeveloperRewardsQuery query, CancellationToken cancellationToken) =>
        await DeveloperRewardsReport.BuildAsync(db, clock.UtcNow, cancellationToken);
}

internal sealed class SetDeveloperRewardsStartCommandHandler(IApplicationDbContext db, IUserContext userContext, IDateTimeProvider clock)
    : ICommandHandler<SetDeveloperRewardsStartCommand, DeveloperRewardsResponse>
{
    public async Task<Result<DeveloperRewardsResponse>> Handle(SetDeveloperRewardsStartCommand command, CancellationToken cancellationToken)
    {
        if (command.StartDate > DeveloperRewardRules.LastRegistrationDay)
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.StartAfterEnd);
        }

        AppSetting? setting = await db.AppSettings.SingleOrDefaultAsync(s => s.Key == DeveloperRewardsReport.StartDateKey, cancellationToken);
        if (setting is null)
        {
            setting = new AppSetting
            {
                Id = Guid.NewGuid(),
                Key = DeveloperRewardsReport.StartDateKey,
                Description = "Developer Rewards: data înțelegerii; contează clienții înregistrați de atunci.",
                CreatedAtUtc = clock.UtcNow,
            };
            db.AppSettings.Add(setting);
        }

        setting.ValueJson = JsonSerializer.Serialize(command.StartDate);
        setting.UpdatedAtUtc = clock.UtcNow;
        setting.UpdatedByUserId = userContext.UserId;
        await db.SaveChangesAsync(cancellationToken);
        return await DeveloperRewardsReport.BuildAsync(db, clock.UtcNow, cancellationToken);
    }
}

internal sealed class PayDeveloperRewardsQuarterCommandHandler(IApplicationDbContext db, IUserContext userContext, IDateTimeProvider clock)
    : ICommandHandler<PayDeveloperRewardsQuarterCommand, DeveloperRewardsResponse>
{
    public async Task<Result<DeveloperRewardsResponse>> Handle(PayDeveloperRewardsQuarterCommand command, CancellationToken cancellationToken)
    {
        DeveloperRewardsResponse report = await DeveloperRewardsReport.BuildAsync(db, clock.UtcNow, cancellationToken);
        if (report.Payouts.Any(p => p.Year == command.Year && p.Quarter == command.Quarter))
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.AlreadyPaid);
        }

        RewardDueQuarterDto? due = report.Due.FirstOrDefault(q => q.Year == command.Year && q.Quarter == command.Quarter);
        if (due is null)
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.NothingDue);
        }

        if (!due.CanPay)
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.QuarterOpen);
        }

        if (command.PaidOn < due.EndsOn || command.PaidOn > DeveloperRewardsReport.RomanianDay(clock.UtcNow))
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.InvalidPaidOn);
        }

        if (due.AmountBani != command.AmountBani)
        {
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.AmountChanged);
        }

        db.DeveloperRewardPayouts.Add(new DeveloperRewardPayout
        {
            Id = Guid.NewGuid(),
            Year = due.Year,
            Quarter = due.Quarter,
            PaidOn = command.PaidOn,
            AmountBani = due.AmountBani,
            CreatedAtUtc = clock.UtcNow,
            CreatedByUserId = userContext.UserId,
            Items = [.. due.Lines.Select(line => new DeveloperRewardPayoutItem
            {
                Id = Guid.NewGuid(),
                UserId = line.UserId,
                ClientName = line.ClientName.Length > 256 ? line.ClientName[..256] : line.ClientName,
                ClientType = line.ClientType,
                Kind = line.Kind,
                ReachedOn = line.ReachedOn,
                CollectedBani = line.CollectedBani,
                Rate = line.Rate,
                AmountBani = line.AmountBani,
            })],
        });

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Doi admini deodată: indexurile unice lasă o singură plată.
            return Result.Failure<DeveloperRewardsResponse>(DeveloperRewardsErrors.AlreadyPaid);
        }

        return await DeveloperRewardsReport.BuildAsync(db, clock.UtcNow, cancellationToken);
    }
}
