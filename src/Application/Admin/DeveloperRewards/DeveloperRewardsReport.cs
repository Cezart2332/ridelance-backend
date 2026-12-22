using System.Text.Json;
using Application.Abstractions.Data;
using Application.FiscalProfiles;
using Domain.AppSettings;
using Domain.Companies;
using Domain.DeveloperRewards;
using Domain.Payments;
using Domain.Users;
using Microsoft.EntityFrameworkCore;

namespace Application.Admin.DeveloperRewards;

/// <summary>
/// Recompensa developerului, calculată la fiecare citire din încasările înregistrate de webhookul Stripe
/// (<see cref="PaymentRecord"/>), minus ce s-a stornat pe facturile lor. Prețul de listă apare doar la estimări.
/// Plățile către developer sunt înghețate în <see cref="DeveloperRewardPayout"/>.
/// </summary>
internal static class DeveloperRewardsReport
{
    public const string StartDateKey = "developer_rewards.start_date";

    /// <summary>Avansul din onboarding e prima lună de abonament, încasată înainte de checkout.</summary>
    private static readonly string[] AdvanceDescriptions =
        [Pricing.OnboardingAdvance.OnboardingAdvanceDescription, Pricing.OnboardingAdvance.LegacyStartDescription];

    public static DateOnly RomanianDay(DateTime utc) => DateOnly.FromDateTime(FiscalProfileService.ToRomania(utc));

    public static async Task<DeveloperRewardsResponse> BuildAsync(IApplicationDbContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        DateOnly? start = await StartDateAsync(db, cancellationToken);
        List<DeveloperRewardPayout> payouts = await db.DeveloperRewardPayouts.AsNoTracking()
            .Include(p => p.Items)
            .OrderByDescending(p => p.Year).ThenByDescending(p => p.Quarter)
            .ToListAsync(cancellationToken);
        var paidItems = payouts.SelectMany(p => p.Items).ToDictionary(i => (i.UserId, i.Kind));

        (List<RewardClientDto> clients, int withoutPayment) = start is { } from
            ? await ClientsAsync(db, from, paidItems, nowUtc, cancellationToken)
            : ([], 0);

        var bonuses = clients
            .SelectMany(c => new[] { (Client: c, Bonus: c.First), (Client: c, Bonus: c.Retention) })
            .ToList();
        List<RewardLineDto> earned = [.. bonuses
            .Where(b => b.Bonus is { State: RewardState.Earned, AmountBani: > 0 })
            .Select(b => new RewardLineDto(
                b.Client.UserId, b.Client.Name, b.Client.Type, b.Bonus.Kind, b.Bonus.ReachedOn!.Value, b.Bonus.Rate, b.Bonus.CollectedBani, b.Bonus.AmountBani))];
        var estimated = bonuses.Where(b => b.Bonus is { State: RewardState.Estimated, AmountBani: > 0 }).ToList();
        List<RewardLineDto> paid = [.. paidItems.Values.Select(Line)];

        long paidBani = payouts.Sum(p => p.AmountBani);
        long dueBani = earned.Sum(l => l.AmountBani);

        return new DeveloperRewardsResponse(
            start,
            DeveloperRewardRules.LastRegistrationDay,
            paidBani + dueBani,
            paidBani,
            dueBani,
            estimated.Sum(b => b.Bonus.AmountBani),
            withoutPayment,
            [
                Rule(RewardKind.FirstMonths, RewardClientType.Pfa),
                Rule(RewardKind.FirstMonths, RewardClientType.Srl),
                Rule(RewardKind.Retention, null),
            ],
            DueQuarters(earned, payouts, RomanianDay(nowUtc)),
            [.. estimated
                .GroupBy(b => RewardQuarter.Of(b.Bonus.ReachedOn!.Value))
                .OrderBy(g => g.Key)
                .Select(g => new RewardEstimateDto(g.Key.Year, g.Key.Number, g.Sum(b => b.Bonus.AmountBani), g.Count()))],
            clients,
            [.. payouts.Select(p => new RewardPayoutDto(p.Year, p.Quarter, p.PaidOn, p.AmountBani, [.. p.Items.Select(Line).OrderBy(l => l.ReachedOn).ThenBy(l => l.ClientName, StringComparer.Ordinal)]))]);

        RewardRuleDto Rule(RewardKind kind, RewardClientType? type)
        {
            List<RewardLineDto> won = [.. earned.Concat(paid).Where(l => l.Kind == kind && (type is null || l.ClientType == type))];
            return new RewardRuleDto(
                kind,
                type,
                DeveloperRewardRules.RateOf(kind, type ?? RewardClientType.Pfa),
                DeveloperRewardRules.ThresholdMonths(kind),
                won.Count,
                won.Sum(l => l.AmountBani),
                estimated.Where(b => b.Bonus.Kind == kind && (type is null || b.Client.Type == type)).Sum(b => b.Bonus.AmountBani));
        }
    }

    public static async Task<DateOnly?> StartDateAsync(IApplicationDbContext db, CancellationToken cancellationToken)
    {
        string? json = await db.AppSettings.AsNoTracking()
            .Where(s => s.Key == StartDateKey).Select(s => s.ValueJson).SingleOrDefaultAsync(cancellationToken);
        return json is null ? null : JsonSerializer.Deserialize<DateOnly?>(json);
    }

    /// <summary>
    /// Trimestrele cu bonusuri neplătite. Un bonus stă în trimestrul în care s-a atins pragul; dacă acela e
    /// deja plătit (data înțelegerii mutată mai devreme), trece în primul de după.
    /// </summary>
    private static List<RewardDueQuarterDto> DueQuarters(IEnumerable<RewardLineDto> earned, IEnumerable<DeveloperRewardPayout> payouts, DateOnly today)
    {
        var settled = payouts.Select(p => new RewardQuarter(p.Year, p.Quarter)).ToHashSet();
        return [.. earned
            .GroupBy(line =>
            {
                var quarter = RewardQuarter.Of(line.ReachedOn);
                while (settled.Contains(quarter))
                {
                    quarter = quarter.Next();
                }

                return quarter;
            })
            .OrderBy(g => g.Key)
            .Select(g => new RewardDueQuarterDto(
                g.Key.Year, g.Key.Number, g.Key.EndsOn, g.Key.EndsOn < today, g.Sum(l => l.AmountBani),
                [.. g.OrderBy(l => l.ReachedOn).ThenBy(l => l.ClientName, StringComparer.Ordinal)]))];
    }

    private static async Task<(List<RewardClientDto> Clients, int WithoutPayment)> ClientsAsync(
        IApplicationDbContext db,
        DateOnly start,
        Dictionary<(Guid, RewardKind), DeveloperRewardPayoutItem> paidItems,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        // Ziua e a României; marginea largă din SQL se taie exact în memorie.
        DateTime from = DateTime.SpecifyKind(start.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddDays(-1);
        DateTime until = DateTime.SpecifyKind(DeveloperRewardRules.LastRegistrationDay.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc).AddDays(1);
        List<User> users = [.. (await db.Users.AsNoTracking()
                .Where(u => (u.Role == UserRole.Client || u.Role == UserRole.CarPoster) && u.CreatedAtUtc >= from && u.CreatedAtUtc < until)
                .ToListAsync(cancellationToken))
            .Where(u => RomanianDay(u.CreatedAtUtc) is var day && day >= start && day <= DeveloperRewardRules.LastRegistrationDay)];
        Guid[] ids = [.. users.Select(u => u.Id)];

        List<PaymentRecord> records = await db.PaymentRecords.AsNoTracking()
            .Where(p => ids.Contains(p.UserId) && p.Status == PaymentStatus.Succeeded &&
                        (p.SubscriptionMonths != null || p.PaymentType == PaymentType.OneTime && AdvanceDescriptions.Contains(p.Description)))
            .ToListAsync(cancellationToken);
        ILookup<Guid, PaymentRecord> payments = records.ToLookup(p => p.UserId);

        // Aplicația nu ascultă rambursările din Stripe: banii dați înapoi se văd în stornarea facturii.
        var returned = (await db.IssuedInvoices.AsNoTracking()
                .Where(s => s.StornoOfInvoiceId != null && s.Status == IssuedInvoiceStatus.Issued && s.UserId != null && ids.Contains(s.UserId.Value))
                .Join(db.IssuedInvoices.AsNoTracking(), s => s.StornoOfInvoiceId, i => i.Id, (s, i) => new { i.PaymentRecordId, s.AmountBani })
                .Where(x => x.PaymentRecordId != null)
                .ToListAsync(cancellationToken))
            .GroupBy(x => x.PaymentRecordId!.Value)
            .ToDictionary(g => g.Key, g => -g.Sum(x => x.AmountBani));

        var subscriptions = (await db.UserSubscriptions.AsNoTracking().Where(s => ids.Contains(s.UserId)).ToListAsync(cancellationToken))
            .GroupBy(s => s.UserId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CreatedAtUtc).First());
        Dictionary<Guid, string?> firms = await db.CompanyProfiles.AsNoTracking()
            .Where(p => ids.Contains(p.UserId)).ToDictionaryAsync(p => p.UserId, p => (string?)p.LegalName, cancellationToken);

        List<RewardClientDto> clients = [.. users
            .Where(u => payments.Contains(u.Id))
            .Select(u => Client(u, subscriptions.GetValueOrDefault(u.Id), [.. payments[u.Id]], returned, firms.GetValueOrDefault(u.Id), paidItems, nowUtc))
            .OrderByDescending(c => c.RegisteredOn).ThenBy(c => c.Name, StringComparer.Ordinal)];
        return (clients, users.Count - clients.Count);
    }

    private static RewardClientDto Client(
        User user,
        UserSubscription? subscription,
        List<PaymentRecord> payments,
        Dictionary<Guid, long> returned,
        string? firm,
        Dictionary<(Guid, RewardKind), DeveloperRewardPayoutItem> paidItems,
        DateTime nowUtc)
    {
        RewardClientType type = user.Role == UserRole.CarPoster ? RewardClientType.Srl : RewardClientType.Pfa;
        string? name = type == RewardClientType.Srl ? NonEmpty(firm) ?? NonEmpty(user.FleetOnboarding.Company?.Name) : null;

        List<PaymentRecord> charges = [.. payments.Where(p => p.SubscriptionMonths is not null).OrderBy(p => p.CreatedAtUtc)];
        long advance = payments.Where(p => p.SubscriptionMonths is null).Sum(Kept);

        DateTime? stopped = subscription?.Status == SubscriptionStatus.Cancelled ? subscription.CancelledAtUtc : null;
        IReadOnlyList<SubscriptionMonth> months = Domain.DeveloperRewards.SubscriptionMonths.Of(
            // O încasare dată înapoi integral nu mai e o lună plătită; una gratuită (reducere 100%) rămâne.
            charges.Where(p => p.AmountBani == 0 || Kept(p) > 0)
                .Select(p => new SubscriptionCharge(p.CreatedAtUtc, Kept(p), p.SubscriptionMonths!.Value, p.StripeSessionId is not null)),
            advance,
            stopped);

        bool active = subscription is not null && !user.IsDeleted && !user.IsSuspended &&
                      GetAdminOverviewQueryHandler.IsActiveSubscription(subscription.Status);
        // Estimarea merge pe ultima încasare; după o lună gratuită, pe prețul planului.
        long monthly = subscription is null ? 0 : AdminBillingLabels.MonthlyEstimateBani(subscription);
        if (charges.Count > 0 && charges[^1].AmountBani > 0)
        {
            monthly = charges[^1].AmountBani / charges[^1].SubscriptionMonths!.Value;
        }

        return new RewardClientDto(
            user.Id,
            name ?? UserDisplayName.Of(user),
            type,
            RomanianDay(user.CreatedAtUtc),
            months.Count(m => m.StartsAtUtc <= nowUtc),
            active,
            Bonus(RewardKind.FirstMonths),
            Bonus(RewardKind.Retention));

        long Kept(PaymentRecord payment) => payment.AmountBani - returned.GetValueOrDefault(payment.Id);

        RewardBonusDto Bonus(RewardKind kind)
        {
            if (paidItems.TryGetValue((user.Id, kind), out DeveloperRewardPayoutItem? item))
            {
                return new RewardBonusDto(kind, RewardState.Paid, item.Rate, item.CollectedBani, item.AmountBani, item.ReachedOn);
            }

            decimal rate = DeveloperRewardRules.RateOf(kind, type);
            int threshold = DeveloperRewardRules.ThresholdMonths(kind);
            List<SubscriptionMonth> counted = [.. months.Take(threshold)];
            RewardState state = RewardState.Earned;
            if (counted.Count < threshold || counted[^1].StartsAtUtc > nowUtc)
            {
                if (!active || months.Count == 0)
                {
                    return new RewardBonusDto(kind, RewardState.Stopped, rate, counted.Sum(m => m.CollectedBani), 0, null);
                }

                state = RewardState.Estimated;
                while (counted.Count < threshold)
                {
                    DateTime following = counted[^1].StartsAtUtc.AddMonths(1);
                    counted.Add(new SubscriptionMonth(following > nowUtc ? following : nowUtc, monthly));
                }
            }

            long collected = counted.Sum(m => m.CollectedBani);
            return new RewardBonusDto(kind, state, rate, collected, DeveloperRewardRules.BonusBani(collected, rate), RomanianDay(counted[^1].StartsAtUtc));
        }
    }

    private static RewardLineDto Line(DeveloperRewardPayoutItem item) =>
        new(item.UserId, item.ClientName, item.ClientType, item.Kind, item.ReachedOn, item.Rate, item.CollectedBani, item.AmountBani);

    private static string? NonEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
