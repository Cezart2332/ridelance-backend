using System.Text.Json.Serialization;
using SharedKernel;

namespace Domain.DeveloperRewards;

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<RewardKind>))]
public enum RewardKind
{
    /// <summary>Procentul din încasările primelor 3 luni.</summary>
    FirstMonths = 0,

    /// <summary>Procentul din încasările primului an, la clienții ajunși la 12 luni.</summary>
    Retention = 1,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<RewardClientType>))]
public enum RewardClientType
{
    Pfa = 0,
    Srl = 1,
}

/// <summary>Regulile înțelegerii: procentele, pragurile și ultima zi de înregistrare.</summary>
public static class DeveloperRewardRules
{
    public const int FirstMonths = 3;
    public const int RetentionMonths = 12;

    public const decimal PfaRate = 0.05m;
    public const decimal SrlRate = 0.10m;
    public const decimal RetentionRate = 0.02m;

    /// <summary>Clienții înregistrați până în ziua asta inclusiv, chiar dacă ating pragurile mai târziu.</summary>
    public static readonly DateOnly LastRegistrationDay = new(2027, 12, 31);

    public static int ThresholdMonths(RewardKind kind) => kind == RewardKind.Retention ? RetentionMonths : FirstMonths;

    public static decimal RateOf(RewardKind kind, RewardClientType client)
    {
        if (kind == RewardKind.Retention)
        {
            return RetentionRate;
        }

        return client == RewardClientType.Srl ? SrlRate : PfaRate;
    }

    public static long BonusBani(long collectedBani, decimal rate) =>
        (long)Math.Round(collectedBani * rate, MidpointRounding.AwayFromZero);
}

/// <summary>Un trimestru calendaristic, după ora României.</summary>
public readonly record struct RewardQuarter(int Year, int Number) : IComparable<RewardQuarter>
{
    public static RewardQuarter Of(DateOnly day) => new(day.Year, (day.Month - 1) / 3 + 1);

    public DateOnly EndsOn => new DateOnly(Year, Number * 3, 1).AddMonths(1).AddDays(-1);

    public RewardQuarter Next() => Number == 4 ? new(Year + 1, 1) : new(Year, Number + 1);

    public int CompareTo(RewardQuarter other) => (Year, Number).CompareTo((other.Year, other.Number));

    public static bool operator <(RewardQuarter left, RewardQuarter right) => left.CompareTo(right) < 0;
    public static bool operator >(RewardQuarter left, RewardQuarter right) => left.CompareTo(right) > 0;
    public static bool operator <=(RewardQuarter left, RewardQuarter right) => left.CompareTo(right) <= 0;
    public static bool operator >=(RewardQuarter left, RewardQuarter right) => left.CompareTo(right) >= 0;
}
