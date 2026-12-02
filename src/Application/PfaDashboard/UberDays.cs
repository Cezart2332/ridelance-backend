using Domain.Uber;

namespace Application.PfaDashboard;

/// <summary>
/// Cifrele Uber ale fiecărei zile, din toate rapoartele importate. Uber dă totaluri pe intervalul
/// raportului (câștiguri, ore online) și rânduri cu dată (curse, plăți pe comandă):
/// <list type="bullet">
/// <item>Încasările unei zile vin din plățile pe comandă, dacă ziua e acoperită de un astfel de raport;
/// altfel din raportul de câștiguri, împărțit pe zilele lui după încasări, curse sau, fără ele, egal.</item>
/// <item>Comisionul vine din raportul de câștiguri. O zi doar cu plăți pe comandă îl primește estimat,
/// la cota comisionului din rapoartele de câștiguri.</item>
/// <item>Orele online vin din raportul de activitate sau de vehicule, împărțite după cursele zilelor.</item>
/// <item>Km și cursele vin din raportul de curse; fără el, cursele din plățile pe comandă.</item>
/// </list>
/// Rapoartele de același fel care se suprapun nu se adună: pe o zi contează cel importat ultimul.
/// Importurile vechi, fără interval în numele fișierului, acoperă toată luna lor.
/// </summary>
internal sealed class UberDays
{
    internal sealed class Day
    {
        public decimal Net { get; set; }
        public decimal Fees { get; set; }
        public decimal Cash { get; set; }
        public double Hours { get; set; }
        public double Km { get; set; }
        public double Rides { get; set; }

        /// <summary>Măcar o cifră a zilei e o parte egală dintr-un total, fără activitate care s-o așeze.</summary>
        public bool Spread { get; set; }
    }

    internal sealed record Trip(string Uuid, DateTime RequestedAtUtc, DateTime? DroppedOffAtUtc, double DistanceKm, string Status);

    internal sealed record Payment(Guid ImportId, string TripUuid, string Description, DateTime ProcessedAtUtc, decimal Earnings, decimal CashCollected);

    private readonly Dictionary<DateOnly, Day> _days = [];

    public static UberDays Empty { get; } = new();

    public IReadOnlyDictionary<DateOnly, Day> Days => _days;

    public static UberDays Build(
        IReadOnlyList<UberCsvImport> imports,
        IReadOnlyList<Trip> trips,
        IReadOnlyList<Payment> payments,
        TimeZoneInfo timeZone)
    {
        var result = new UberDays();
        if (imports.Count == 0)
        {
            return result;
        }

        DateOnly Local(DateTime utc) => DateOnly.FromDateTime(PfaDashboardPeriod.ToRomaniaTime(utc, timeZone));

        var completed = trips.Where(t => t.Status.Equals("completed", StringComparison.OrdinalIgnoreCase)).ToList();
        var tripDays = completed.GroupBy(t => Local(t.RequestedAtUtc)).ToDictionary(
            g => g.Key,
            g => new TripDay(g.Count(), g.Sum(t => t.DistanceKm)));
        var paymentDays = payments.GroupBy(p => Local(p.ProcessedAtUtc)).ToDictionary(
            g => g.Key,
            g => new PaidDay(
                g.Sum(p => p.Earnings),
                g.Sum(p => p.CashCollected),
                g.Where(IsCompletedTrip).Select(p => p.TripUuid).Distinct(StringComparer.OrdinalIgnoreCase).Count()));

        List<UberCsvImport> ordered = [.. imports.OrderByDescending(i => i.ImportedAtUtc).ThenByDescending(i => i.RangeEnd)];
        List<UberCsvImport> earnings = [.. ordered.Where(i => Is(i, "earnings"))];
        List<UberCsvImport> hours = [.. ordered.Where(i => Is(i, "hours") || Is(i, "vehicles"))];
        List<UberCsvImport> tripReports = [.. ordered.Where(i => Is(i, "trips"))];

        // Zilele acoperite de plăți pe comandă: intervalul raportului sau, fără el, zilele plăților lui.
        var orderDays = new HashSet<DateOnly>();
        foreach (UberCsvImport import in ordered.Where(i => Is(i, "orders")))
        {
            if (import.RangeStart is not null)
            {
                orderDays.UnionWith(DaysOf(Range(import, timeZone)));
                continue;
            }

            var own = payments.Where(p => p.ImportId == import.Id).Select(p => Local(p.ProcessedAtUtc)).ToList();
            if (own.Count > 0)
            {
                orderDays.UnionWith(DaysOf((own.Min(), own.Max())));
            }
        }

        // Rapoartele de curse cu rânduri salvate în interval; cele vechi, fără rânduri, rămân totaluri.
        var tripReportDays = new HashSet<DateOnly>();
        List<UberCsvImport> legacyTripReports = [];
        foreach (UberCsvImport import in tripReports)
        {
            (DateOnly start, DateOnly end) = Range(import, timeZone);
            if (tripDays.Keys.Any(day => day >= start && day <= end))
            {
                tripReportDays.UnionWith(DaysOf((start, end)));
            }
            else
            {
                legacyTripReports.Add(import);
            }
        }

        decimal earningsNet = earnings.Sum(i => i.NetEarnings);
        decimal feeRate = earningsNet > 0 ? earnings.Sum(i => i.Commission) / earningsNet : 0m;

        var allDays = new SortedSet<DateOnly>(tripDays.Keys.Concat(paymentDays.Keys).Concat(orderDays));
        foreach (UberCsvImport import in ordered)
        {
            allDays.UnionWith(DaysOf(Range(import, timeZone)));
        }

        Dictionary<Guid, Dictionary<DateOnly, (decimal Weight, bool Spread)>> shares = [];
        Dictionary<DateOnly, (decimal Weight, bool Spread)> SharesOf(UberCsvImport import, params Func<DateOnly, decimal>[] activities)
        {
            if (!shares.TryGetValue(import.Id, out Dictionary<DateOnly, (decimal, bool)>? map))
            {
                map = Shares([.. DaysOf(Range(import, timeZone))], activities);
                shares[import.Id] = map;
            }

            return map;
        }

        // Încasările se așază după plăți (aceeași unitate: lei); fără plăți în interval, după curse.
        decimal Paid(DateOnly day) => paymentDays.TryGetValue(day, out PaidDay? paid) ? Math.Max(0m, paid.Net) : 0m;

        // Cursele zilei: din raportul de curse sau, fără el, din plățile pe comandă.
        decimal Rides(DateOnly day)
        {
            if (tripDays.TryGetValue(day, out TripDay? done))
            {
                return done.Count;
            }

            return paymentDays.TryGetValue(day, out PaidDay? paid) ? paid.Rides : 0m;
        }

        foreach (DateOnly day in allDays)
        {
            var value = new Day();

            UberCsvImport? earningsReport = earnings.FirstOrDefault(i => Covers(i, day, timeZone));
            if (earningsReport is not null)
            {
                (decimal weight, bool spread) = Share(SharesOf(earningsReport, Paid, Rides), day);
                value.Fees += weight * earningsReport.Commission;
                if (!orderDays.Contains(day))
                {
                    value.Net += weight * earningsReport.NetEarnings;
                    value.Cash += weight * earningsReport.CashCollected;
                    value.Spread |= spread && weight > 0;
                }
            }

            if (orderDays.Contains(day) && paymentDays.TryGetValue(day, out PaidDay? paidDay))
            {
                value.Net += paidDay.Net;
                value.Cash += paidDay.Cash;
                if (earningsReport is null)
                {
                    value.Fees += paidDay.Net * feeRate;
                }
            }

            UberCsvImport? hoursReport = hours.FirstOrDefault(i => Covers(i, day, timeZone));
            if (hoursReport is not null)
            {
                (decimal weight, bool spread) = Share(SharesOf(hoursReport, Rides), day);
                value.Hours += (double)weight * hoursReport.OnlineHours;
                value.Spread |= spread && weight > 0 && hoursReport.OnlineHours > 0;
            }

            if (tripReportDays.Contains(day))
            {
                if (tripDays.TryGetValue(day, out TripDay? doneDay))
                {
                    value.Km += doneDay.Km;
                    value.Rides += doneDay.Count;
                }
            }
            else if (legacyTripReports.FirstOrDefault(i => Covers(i, day, timeZone)) is { } legacy)
            {
                (decimal weight, _) = Share(SharesOf(legacy), day);
                value.Km += (double)weight * legacy.Kilometers;
                value.Rides += (double)weight * legacy.Trips;
                value.Spread |= weight > 0 && legacy.Trips > 0;
            }
            else if (orderDays.Contains(day))
            {
                value.Rides += paymentDays.TryGetValue(day, out PaidDay? paid) ? paid.Rides : 0;
            }
            else if (hoursReport is not null)
            {
                (decimal weight, bool spread) = Share(SharesOf(hoursReport, Rides), day);
                value.Rides += (double)weight * hoursReport.Trips;
                value.Spread |= spread && weight > 0 && hoursReport.Trips > 0;
            }

            result._days[day] = value;
        }

        return result;
    }

    private sealed record TripDay(int Count, double Km);

    private sealed record PaidDay(decimal Net, decimal Cash, int Rides);

    private static bool IsCompletedTrip(Payment payment) =>
        !string.IsNullOrWhiteSpace(payment.TripUuid)
        && payment.Description.Contains("completed", StringComparison.OrdinalIgnoreCase);

    private static bool Is(UberCsvImport import, string type) => string.Equals(import.FileType, type, StringComparison.OrdinalIgnoreCase);

    /// <summary>Zilele raportului: din numele fișierului sau, la importurile vechi, toată luna, cel mult până la import.</summary>
    internal static (DateOnly Start, DateOnly End) Range(UberCsvImport import, TimeZoneInfo timeZone)
    {
        if (import.RangeStart is DateOnly start && import.RangeEnd is DateOnly end)
        {
            return (start, end);
        }

        var monthStart = new DateOnly(import.Year, import.Month, 1);
        DateOnly monthEnd = monthStart.AddMonths(1).AddDays(-1);
        var imported = DateOnly.FromDateTime(PfaDashboardPeriod.ToRomaniaTime(import.ImportedAtUtc, timeZone));
        return (monthStart, imported >= monthStart && imported < monthEnd ? imported : monthEnd);
    }

    private static bool Covers(UberCsvImport import, DateOnly day, TimeZoneInfo timeZone)
    {
        (DateOnly start, DateOnly end) = Range(import, timeZone);
        return day >= start && day <= end;
    }

    private static IEnumerable<DateOnly> DaysOf((DateOnly Start, DateOnly End) range)
    {
        for (DateOnly day = range.Start; day <= range.End; day = day.AddDays(1))
        {
            yield return day;
        }
    }

    /// <summary>
    /// Partea fiecărei zile din totalul raportului: după prima activitate care are ceva în interval
    /// (o singură unitate pe tot raportul) sau, fără niciuna, egal.
    /// </summary>
    private static Dictionary<DateOnly, (decimal, bool)> Shares(List<DateOnly> days, Func<DateOnly, decimal>[] activities)
    {
        foreach (Func<DateOnly, decimal> activity in activities)
        {
            var list = days.Select(day => (Day: day, Activity: activity(day))).ToList();
            decimal total = list.Sum(d => d.Activity);
            if (total > 0)
            {
                return list.ToDictionary(d => d.Day, d => (d.Activity / total, false));
            }
        }

        return days.ToDictionary(day => day, _ => (days.Count == 0 ? 0m : 1m / days.Count, true));
    }

    private static (decimal Weight, bool Spread) Share(Dictionary<DateOnly, (decimal, bool)> map, DateOnly day) =>
        map.TryGetValue(day, out (decimal, bool) share) ? share : (0m, false);
}
