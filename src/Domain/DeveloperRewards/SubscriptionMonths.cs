namespace Domain.DeveloperRewards;

/// <summary>O încasare de abonament, cu ce s-a dat înapoi deja scăzut.</summary>
/// <param name="Months">Câte luni plătește: 1 sau 12.</param>
/// <param name="OpensSubscription">Vine din checkout (abonament nou sau schimbat), nu din reînnoire.</param>
public sealed record SubscriptionCharge(DateTime PaidAtUtc, long CollectedBani, int Months, bool OpensSubscription);

/// <summary>O lună de abonament plătită: când a început și cât s-a încasat pentru ea.</summary>
public sealed record SubscriptionMonth(DateTime StartsAtUtc, long CollectedBani);

/// <summary>
/// Lunile de abonament ale unui client, în ordine. Se numără lunile plătite, nu cele din calendar: o pauză
/// amână pragul, nu îl anulează. Plata anuală se împarte pe cele 12 luni ale ei.
/// </summary>
public static class SubscriptionMonths
{
    /// <param name="advanceBani">Avansul din onboarding: prima lună de abonament, plătită înainte de checkout.</param>
    /// <param name="stoppedAtUtc">Abonament oprit: lunile plătite care n-au apucat să înceapă nu se numără.</param>
    public static IReadOnlyList<SubscriptionMonth> Of(IEnumerable<SubscriptionCharge> charges, long advanceBani, DateTime? stoppedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(charges);

        var months = new List<SubscriptionMonth>();
        int next = 0;
        foreach (SubscriptionCharge charge in charges.OrderBy(c => c.PaidAtUtc))
        {
            int first = charge.OpensSubscription ? MonthOpenedAt(months, charge.PaidAtUtc) : next;
            for (int i = 0; i < charge.Months; i++)
            {
                // Diferența de câturi, nu câtul: restul împărțirii nu se pierde.
                long share = charge.CollectedBani * (i + 1) / charge.Months - charge.CollectedBani * i / charge.Months;
                if (first + i < months.Count)
                {
                    SubscriptionMonth paid = months[first + i];
                    months[first + i] = paid with { CollectedBani = paid.CollectedBani + share };
                }
                else
                {
                    months.Add(new SubscriptionMonth(charge.PaidAtUtc.AddMonths(i), share));
                }
            }

            next = first + charge.Months;
        }

        if (stoppedAtUtc is { } stopped)
        {
            months.RemoveAll(m => m.StartsAtUtc > stopped);
        }

        if (months.Count > 0)
        {
            months[0] = months[0] with { CollectedBani = months[0].CollectedBani + advanceBani };
        }

        return months;
    }

    /// <summary>
    /// Schimbarea de plan se plătește în aceeași lună cu planul vechi: e tot luna aceea, cu două încasări.
    /// După o pauză, checkoutul deschide luna următoare.
    /// </summary>
    private static int MonthOpenedAt(List<SubscriptionMonth> months, DateTime paidAtUtc)
    {
        int current = months.FindLastIndex(m => m.StartsAtUtc <= paidAtUtc);
        return current >= 0 && paidAtUtc < months[current].StartsAtUtc.AddMonths(1) ? current : months.Count;
    }
}
