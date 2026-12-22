using System.Text.Json.Serialization;
using Application.Abstractions.Messaging;
using Domain.DeveloperRewards;
using SharedKernel;

namespace Application.Admin.DeveloperRewards;

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<RewardState>))]
public enum RewardState
{
    /// <summary>Inclus într-un trimestru plătit; suma nu se mai schimbă.</summary>
    Paid,

    /// <summary>Pragul e atins, plata nu.</summary>
    Earned,

    /// <summary>Pragul nu e atins, dar abonamentul merge.</summary>
    Estimated,

    /// <summary>Abonamentul s-a oprit înainte de prag. Dacă revine, bonusul redevine estimat.</summary>
    Stopped,
}

/// <param name="Rate">Ca fracție: 0,05 = 5%.</param>
/// <param name="ReachedOn">Ziua în care pragul a fost atins sau, la o estimare, în care ar fi atins.</param>
public sealed record RewardBonusDto(RewardKind Kind, RewardState State, decimal Rate, long CollectedBani, long AmountBani, DateOnly? ReachedOn);

public sealed record RewardClientDto(
    Guid UserId,
    string Name,
    RewardClientType Type,
    DateOnly RegisteredOn,
    int PaidMonths,
    bool Active,
    RewardBonusDto First,
    RewardBonusDto Retention);

public sealed record RewardLineDto(Guid UserId, string ClientName, RewardClientType ClientType, RewardKind Kind, DateOnly ReachedOn, decimal Rate, long CollectedBani, long AmountBani);

/// <param name="CanPay">Trimestrul s-a încheiat.</param>
public sealed record RewardDueQuarterDto(int Year, int Quarter, DateOnly EndsOn, bool CanPay, long AmountBani, IReadOnlyList<RewardLineDto> Lines);

public sealed record RewardEstimateDto(int Year, int Quarter, long AmountBani, int Bonuses);

public sealed record RewardPayoutDto(int Year, int Quarter, DateOnly PaidOn, long AmountBani, IReadOnlyList<RewardLineDto> Lines);

/// <summary>O regulă din înțelegere, cu ce a adus. <c>ClientType</c> e null la retenție: e aceeași la PFA și SRL.</summary>
public sealed record RewardRuleDto(RewardKind Kind, RewardClientType? ClientType, decimal Rate, int Months, int Clients, long EarnedBani, long EstimatedBani);

/// <param name="StartDate">Data înțelegerii. Null: nestabilită, deci nimeni nu e eligibil.</param>
/// <param name="EarnedBani">Tot ce s-a câștigat: plătit plus de plată.</param>
/// <param name="EstimatedBani">Separat de câștigat: abonamentele active, dacă ajung la praguri.</param>
/// <param name="RegisteredWithoutPayment">Înregistrați în perioadă, fără nicio încasare.</param>
public sealed record DeveloperRewardsResponse(
    DateOnly? StartDate,
    DateOnly LastRegistrationDay,
    long EarnedBani,
    long PaidBani,
    long DueBani,
    long EstimatedBani,
    int RegisteredWithoutPayment,
    IReadOnlyList<RewardRuleDto> Rules,
    IReadOnlyList<RewardDueQuarterDto> Due,
    IReadOnlyList<RewardEstimateDto> Estimates,
    IReadOnlyList<RewardClientDto> Clients,
    IReadOnlyList<RewardPayoutDto> Payouts);

public sealed record GetDeveloperRewardsQuery : IQuery<DeveloperRewardsResponse>;

public sealed record SetDeveloperRewardsStartCommand(DateOnly StartDate) : ICommand<DeveloperRewardsResponse>;

/// <summary>Marchează un trimestru ca plătit. Suma e cea văzută de admin: dacă între timp s-a schimbat, nu se salvează.</summary>
public sealed record PayDeveloperRewardsQuarterCommand(int Year, int Quarter, DateOnly PaidOn, long AmountBani) : ICommand<DeveloperRewardsResponse>;

public static class DeveloperRewardsErrors
{
    public static readonly Error StartAfterEnd = Error.Problem(
        "DeveloperRewards.StartAfterEnd", "Data înțelegerii trebuie să fie cel târziu 31.12.2027.");

    public static readonly Error QuarterOpen = Error.Problem(
        "DeveloperRewards.QuarterOpen", "Trimestrul nu s-a încheiat încă.");

    public static readonly Error AlreadyPaid = Error.Conflict(
        "DeveloperRewards.AlreadyPaid", "Trimestrul sau unul dintre bonusuri e deja plătit.");

    public static readonly Error NothingDue = Error.Problem(
        "DeveloperRewards.NothingDue", "Nu e nimic de plată pe acest trimestru.");

    public static readonly Error AmountChanged = Error.Conflict(
        "DeveloperRewards.AmountChanged", "Suma s-a schimbat între timp. Verifică din nou.");

    public static readonly Error InvalidPaidOn = Error.Problem(
        "DeveloperRewards.InvalidPaidOn", "Data plății trebuie să fie între sfârșitul trimestrului și azi.");
}
