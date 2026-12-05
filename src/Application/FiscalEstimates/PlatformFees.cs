using Application.Abstractions.Data;
using Application.FiscalProfiles;
using Domain.Bolt;
using Domain.PfaRegistrations;
using Microsoft.EntityFrameworkCore;

namespace Application.FiscalEstimates;

/// <summary>Comisioanele platformelor dintr-o lună, pentru estimarea clientului.</summary>
/// <param name="Fees">Tot comisionul, cheltuială deductibilă: se scade din brut.</param>
/// <param name="UberFees">Partea Uber: venitul Uber din CSV e deja fără ea, deci brutul o primește înapoi.</param>
/// <param name="VatBase">Baza TVA-ului intracomunitar: comisionul, sau 25% din încasări unde nu-l știm.</param>
/// <param name="BoltFees">Comisionul Bolt: baza impozitului pe veniturile nerezidenților.</param>
public sealed record PlatformMonthFees(decimal Fees, decimal UberFees, decimal VatBase, decimal BoltFees = 0)
{
    public static readonly PlatformMonthFees None = new(0, 0, 0);
}

/// <summary>
/// Venitul Bolt din evidența lunară e brutul cursei, cel Uber e deja net de comision. Estimările lucrează
/// peste tot cu brut și comision, altfel impozitul Bolt ieșea pe bani pe care șoferul nu i-a primit.
/// </summary>
public static class PlatformFees
{
    public static async Task<Dictionary<int, PlatformMonthFees>> MonthlyAsync(
        IApplicationDbContext context,
        Guid pfaRegistrationId,
        Guid userId,
        int year,
        IReadOnlyCollection<PfaMonthlyIncome> incomes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(incomes);

        // O zi în plus la capete: ora României decide luna.
        var from = new DateTime(year - 1, 12, 31, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(year + 1, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        ILookup<int, decimal> orders = (await context.BoltOrders.AsNoTracking()
                .Where(o => o.UserId == userId && o.OrderStatus == "finished" && o.OrderCreatedTime >= from && o.OrderCreatedTime < to)
                .Select(o => new { o.OrderCreatedTime, o.RidePrice, o.Tip, o.Commission })
                .ToListAsync(cancellationToken))
            .Select(o => new { Local = FiscalProfileService.ToRomania(o.OrderCreatedTime), Fee = o.Commission ?? BoltCommission.Of(o.RidePrice, o.Tip) })
            .Where(o => o.Local.Year == year)
            .ToLookup(o => o.Local.Month, o => o.Fee);
        ILookup<int, decimal> uber = (await context.UberCsvImports.AsNoTracking()
                .Where(i => i.PfaRegistrationId == pfaRegistrationId && i.Year == year)
                .Select(i => new { i.Month, i.FileType, i.Commission })
                .ToListAsync(cancellationToken))
            .Where(i => string.Equals(i.FileType, "earnings", StringComparison.OrdinalIgnoreCase))
            .ToLookup(i => i.Month, i => Math.Abs(i.Commission));

        return Enumerable.Range(1, 12).ToDictionary(month => month, month =>
        {
            decimal boltIncome = incomes.Where(i => i.Month == month).Sum(i => i.VenitBolt);
            decimal uberIncome = incomes.Where(i => i.Month == month).Sum(i => i.VenitUber);
            // Venit Bolt fără curse (trecut de mână): comisionul standard.
            decimal bolt = 0;
            if (boltIncome > 0)
            {
                bolt = orders.Contains(month) ? orders[month].Sum() : Math.Round(boltIncome * BoltCommission.Rate, 2, MidpointRounding.AwayFromZero);
            }

            decimal uberFees = uber[month].Sum();
            decimal uberVat = uberFees > 0 ? uberFees : Math.Round(uberIncome * BoltCommission.Rate, 2, MidpointRounding.AwayFromZero);
            return new PlatformMonthFees(bolt + uberFees, uberFees, bolt + uberVat, bolt);
        });
    }
}
