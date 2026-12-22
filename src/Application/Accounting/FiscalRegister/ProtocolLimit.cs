using Application.Abstractions.Data;
using Application.Accounting.Ledger;
using Domain.Accounting;

namespace Application.Accounting.FiscalRegister;

/// <summary>
/// Plafonul cheltuielilor de protocol la PFA în sistem real (Cod fiscal art. 68 alin. (5) lit. b)): 2% pe an din
/// venitul brut minus cheltuielile deductibile, altele decât protocolul. Ce trece de plafon e nedeductibil.
/// RJIP arată plata întreagă; plafonul se aplică doar unde se adună deductibilul anului.
/// </summary>
internal static class ProtocolLimit
{
    public const decimal Rate = 0.02m;

    /// <summary>Cât din protocolul anului se deduce, cu baza de până acum.</summary>
    public static decimal Allowed(decimal gross, decimal otherDeductible, decimal protocol) =>
        protocol <= 0 ? protocol : Math.Min(protocol, Math.Max(0, LedgerInvariants.Round((gross - otherDeductible) * Rate)));

    /// <summary>Partea fiecărei plăți din suma admisă, proporțional; ultima ia diferența de rotunjire.</summary>
    public static IReadOnlyList<decimal> Split(IReadOnlyList<decimal> amounts, decimal allowed)
    {
        decimal total = amounts.Sum();
        if (total <= 0 || allowed >= total)
        {
            return amounts;
        }

        decimal[] shares = [.. amounts.Select(amount => LedgerInvariants.Round(amount * allowed / total))];
        shares[^1] += allowed - shares.Sum();
        return shares;
    }

    /// <summary>Cât intră în REF din fiecare plată de protocol, după plafonul anului ei; celelalte plăți lipsesc.</summary>
    public static async Task<IReadOnlyDictionary<Guid, decimal>> InRefAsync(
        IApplicationDbContext db, IEnumerable<LedgerEntry> entries, CancellationToken cancellationToken)
    {
        var amounts = new Dictionary<Guid, decimal>();
        IEnumerable<IGrouping<(Guid Pfa, int Year), LedgerEntry>> years = entries
            .Where(e => e.DeductibilityType == DeductibilityType.AnnualLimit && LedgerSupport.RefDeductible(e) is not (null or 0))
            .GroupBy(e => (e.PfaRegistrationId, e.Date.Year));
        foreach (IGrouping<(Guid Pfa, int Year), LedgerEntry> year in years)
        {
            Contracts.RefView view = await GetRefQueryHandler.ComputeAsync(db, year.Key.Pfa, year.Key.Year, RefStatus.Current, null, cancellationToken);
            ILookup<Guid, decimal> inRef = view.Rows.SelectMany(row => row.Contributions ?? [])
                .Where(c => c.LedgerEntryId is not null)
                .ToLookup(c => c.LedgerEntryId!.Value, c => c.Value);
            foreach (LedgerEntry entry in year)
            {
                amounts[entry.Id] = inRef[entry.Id].Sum();
            }
        }

        return amounts;
    }
}
