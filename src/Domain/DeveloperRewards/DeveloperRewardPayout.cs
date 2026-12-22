using SharedKernel;

namespace Domain.DeveloperRewards;

/// <summary>
/// Un trimestru plătit developerului. Aplicația doar ține evidența, nu trimite bani. Sumele sunt cele de la
/// momentul marcării: nu se recalculează dacă datele clienților se schimbă după.
/// </summary>
public sealed class DeveloperRewardPayout : Entity
{
    public Guid Id { get; set; }
    public int Year { get; set; }
    public int Quarter { get; set; }

    /// <summary>Data plății, cea scrisă de admin.</summary>
    public DateOnly PaidOn { get; set; }

    public long AmountBani { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid CreatedByUserId { get; set; }

    public List<DeveloperRewardPayoutItem> Items { get; set; } = [];
}

/// <summary>Un bonus plătit. Unic pe client și fel de bonus: același bonus nu se plătește de două ori.</summary>
public sealed class DeveloperRewardPayoutItem : Entity
{
    public Guid Id { get; set; }
    public Guid PayoutId { get; set; }

    /// <summary>Clientul. Fără legătură în bază: evidența rămâne orice s-ar întâmpla cu contul.</summary>
    public Guid UserId { get; set; }
    public string ClientName { get; set; } = string.Empty;
    public RewardClientType ClientType { get; set; }
    public RewardKind Kind { get; set; }

    public DateOnly ReachedOn { get; set; }
    public long CollectedBani { get; set; }
    public decimal Rate { get; set; }
    public long AmountBani { get; set; }
}
