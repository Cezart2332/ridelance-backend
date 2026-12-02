using System.Globalization;
using System.Text;
using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.PfaRegistrations.MonthlyIncome;
using Domain.PfaRegistrations;
using Domain.Uber;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Uber;

public sealed record UberCsvUpload(string FileName, string Content);

public sealed record UberImportDto(
    Guid Id,
    int Year,
    int Month,
    string FileType,
    string FileName,
    DateTime ImportedAtUtc,
    decimal NetEarnings,
    decimal GrossEarnings,
    decimal CashCollected,
    decimal Commission,
    int Trips,
    double Kilometers,
    double OnlineHours,
    double RideHours);

public sealed record UberStatsDto(
    decimal NetEarnings,
    decimal GrossEarnings,
    decimal CashCollected,
    decimal Commission,
    int Trips,
    double Kilometers,
    double OnlineHours,
    double RideHours);

public sealed record UberDashboardResponse(
    string Period,
    int? Year,
    int? Month,
    UberStatsDto Stats,
    IReadOnlyList<UberImportDto> Imports);

/// <summary>
/// Importul propriu-zis, comun pentru ruta self-service și cea de admin. PFA-ul țintă
/// e mereu decis de apelant, niciodată citit din payload — altfel un client ar putea
/// scrie în contul altcuiva.
/// </summary>
internal static class UberCsvImporter
{
    /// <summary>Rapoartele Uber ale unei perioade: câștiguri, plăți pe comandă, activitate, curse, vehicule.</summary>
    public const int MaxFiles = 6;

    public static async Task<Result<UberDashboardResponse>> ImportAsync(
        IApplicationDbContext context,
        PfaRegistration pfa,
        IReadOnlyList<UberCsvUpload> files,
        int? commandYear,
        int? commandMonth,
        Guid actorUserId,
        CancellationToken cancellationToken)
    {
        if (files.Count is < 1 or > MaxFiles)
        {
            return Result.Failure<UberDashboardResponse>(
                Error.Problem("Uber.InvalidFileCount", $"Încarcă între 1 și {MaxFiles} fișiere CSV Uber."));
        }

        if (commandMonth is < 1 or > 12)
        {
            return Result.Failure<UberDashboardResponse>(
                Error.Problem("Uber.InvalidMonth", "Luna importului trebuie să fie între 1 și 12."));
        }

        List<UberCsvImport> imports = [];
        List<UberTrip> trips = [];
        List<UberPayment> payments = [];
        (int Year, int Month)? backfilledPeriod = null;

        // Cursele deja salvate pe PFA: un rând Uber apare o singură dată, oricâte fișiere îl conțin.
        var knownTripIds = (await context.UberTrips
                .Where(t => t.PfaRegistrationId == pfa.Id)
                .Select(t => t.TripUuid)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var knownTransactionIds = (await context.UberPayments
                .Where(p => p.PfaRegistrationId == pfa.Id)
                .Select(p => p.TransactionUuid)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Aceeași oră pentru toate fișierele încărcate odată: între ele decide intervalul, nu ordinea.
        DateTime importedAt = DateTime.UtcNow;
        foreach (UberCsvUpload file in files)
        {
            Result<ParsedUberCsv> parsedResult = UberCsvParser.Parse(file.FileName, file.Content);
            if (parsedResult.IsFailure)
            {
                return Result.Failure<UberDashboardResponse>(parsedResult.Error);
            }

            ParsedUberCsv parsed = parsedResult.Value;
            int year = commandYear ?? parsed.Year ?? DateTime.UtcNow.Year;
            int month = commandMonth ?? parsed.Month ?? DateTime.UtcNow.Month;

            UberCsvImport? existing = await context.UberCsvImports.FirstOrDefaultAsync(
                i => i.PfaRegistrationId == pfa.Id
                    && i.Year == year
                    && i.Month == month
                    && i.FileType == parsed.FileType
                    && i.FileName == file.FileName,
                cancellationToken);

            if (existing is not null)
            {
                // Importurile de dinainte de salvarea curselor au doar totalurile. Același CSV
                // încărcat din nou le completează cursele; totalurile lunii rămân neatinse.
                List<UberTrip> missing = NewTrips(parsed, existing, knownTripIds);
                List<UberPayment> missingPayments = NewPayments(parsed, existing, knownTransactionIds);
                if (missing.Count == 0 && missingPayments.Count == 0)
                {
                    return Result.Failure<UberDashboardResponse>(
                        Error.Conflict("Uber.DuplicateImport", $"Fișierul {file.FileName} a fost deja importat pentru perioada selectată."));
                }

                existing.RangeStart ??= parsed.RangeStart;
                existing.RangeEnd ??= parsed.RangeEnd;
                trips.AddRange(missing);
                payments.AddRange(missingPayments);
                backfilledPeriod ??= (year, month);
                continue;
            }

            var import = new UberCsvImport
            {
                Id = Guid.NewGuid(),
                UserId = pfa.UserId,
                PfaRegistrationId = pfa.Id,
                Year = year,
                Month = month,
                FileType = parsed.FileType,
                FileName = file.FileName,
                ImportedAtUtc = importedAt,
                NetEarnings = parsed.NetEarnings,
                GrossEarnings = parsed.GrossEarnings,
                CashCollected = parsed.CashCollected,
                Commission = parsed.Commission,
                Trips = parsed.Trips,
                Kilometers = parsed.Kilometers,
                OnlineHours = parsed.OnlineHours,
                RideHours = parsed.RideHours,
                RangeStart = parsed.RangeStart,
                RangeEnd = parsed.RangeEnd,
            };
            imports.Add(import);
            trips.AddRange(NewTrips(parsed, import, knownTripIds));
            payments.AddRange(NewPayments(parsed, import, knownTransactionIds));
        }

        context.UberCsvImports.AddRange(imports);
        context.UberTrips.AddRange(trips);
        context.UberPayments.AddRange(payments);

        await context.SaveChangesAsync(cancellationToken);

        foreach (var period in imports.Select(i => new { i.Year, i.Month }).Distinct())
        {
            await PfaMonthlyIncomeRecalculator.RecalculateAsync(
                context,
                pfa.Id,
                pfa.UserId,
                period.Year,
                period.Month,
                actorUserId,
                cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);

        (int Year, int Month) firstPeriod = imports.Count > 0 ? (imports[0].Year, imports[0].Month) : backfilledPeriod!.Value;
        int responseYear = commandYear ?? firstPeriod.Year;
        int responseMonth = commandMonth ?? firstPeriod.Month;
        return await UberDashboardProjector.GetDashboardAsync(
            context,
            pfa.Id,
            "month",
            responseYear,
            responseMonth,
            cancellationToken);
    }

    /// <summary>Rândurile fișierului care nu sunt încă salvate pe PFA, legate de importul dat.</summary>
    private static List<UberTrip> NewTrips(ParsedUberCsv parsed, UberCsvImport import, HashSet<string> knownTripIds)
    {
        List<UberTrip> trips = [];
        foreach (ParsedUberTrip row in parsed.TripRows)
        {
            if (!knownTripIds.Add(row.TripUuid))
            {
                continue;
            }

            trips.Add(new UberTrip
            {
                Id = Guid.NewGuid(),
                UserId = import.UserId,
                PfaRegistrationId = import.PfaRegistrationId,
                UberCsvImportId = import.Id,
                TripUuid = row.TripUuid,
                RequestedAtUtc = row.RequestedAtUtc,
                DroppedOffAtUtc = row.DroppedOffAtUtc,
                PickupAddress = row.PickupAddress,
                DestinationAddress = row.DestinationAddress,
                DistanceKm = row.DistanceKm,
                Status = row.Status,
                ProductType = row.ProductType,
                PaymentType = row.PaymentType,
            });
        }

        return trips;
    }

    /// <summary>Tranzacțiile fișierului care nu sunt încă salvate pe PFA, legate de importul dat.</summary>
    private static List<UberPayment> NewPayments(ParsedUberCsv parsed, UberCsvImport import, HashSet<string> knownTransactionIds) =>
        [.. parsed.PaymentRows
            .Where(row => knownTransactionIds.Add(row.TransactionUuid))
            .Select(row => new UberPayment
            {
                Id = Guid.NewGuid(),
                UserId = import.UserId,
                PfaRegistrationId = import.PfaRegistrationId,
                UberCsvImportId = import.Id,
                TransactionUuid = row.TransactionUuid,
                TripUuid = row.TripUuid,
                Description = row.Description,
                ProcessedAtUtc = row.ProcessedAtUtc,
                Earnings = row.Earnings,
                CashCollected = row.CashCollected,
            })];
}

internal static class UberDashboardProjector
{
    public static async Task<UberDashboardResponse> GetDashboardAsync(
        IApplicationDbContext context,
        Guid pfaId,
        string period,
        int? year,
        int? month,
        CancellationToken ct)
    {
        IQueryable<UberCsvImport> query = context.UberCsvImports
            .AsNoTracking()
            .Where(i => i.PfaRegistrationId == pfaId);

        if (period == "month")
        {
            query = query.Where(i => i.Year == year && i.Month == month);
        }
        else if (period == "year")
        {
            query = query.Where(i => i.Year == year);
        }

        List<UberCsvImport> imports = await query
            .OrderByDescending(i => i.ImportedAtUtc)
            .ToListAsync(ct);

        UberStatsDto stats = new(
            imports.Where(i => i.FileType == UberCsvParser.Earnings).Sum(i => i.NetEarnings),
            imports.Where(i => i.FileType == UberCsvParser.Earnings).Sum(i => i.GrossEarnings),
            imports.Where(i => i.FileType == UberCsvParser.Earnings).Sum(i => i.CashCollected),
            imports.Where(i => i.FileType == UberCsvParser.Earnings).Sum(i => i.Commission),
            imports.Where(i => i.FileType == UberCsvParser.Hours).Sum(i => i.Trips),
            Math.Round(imports.Where(i => i.FileType == UberCsvParser.Trips).Sum(i => i.Kilometers), 1),
            Math.Round(imports.Where(i => i.FileType == UberCsvParser.Hours).Sum(i => i.OnlineHours), 2),
            Math.Round(imports.Where(i => i.FileType == UberCsvParser.Hours).Sum(i => i.RideHours), 2));

        return new UberDashboardResponse(
            period,
            year,
            period == "month" ? month : null,
            stats,
            imports.Select(Map).ToList());
    }

    private static UberImportDto Map(UberCsvImport import) => new(
        import.Id,
        import.Year,
        import.Month,
        import.FileType,
        import.FileName,
        import.ImportedAtUtc,
        import.NetEarnings,
        import.GrossEarnings,
        import.CashCollected,
        import.Commission,
        import.Trips,
        import.Kilometers,
        import.OnlineHours,
        import.RideHours);
}

internal sealed record ParsedUberCsv(
    string FileType,
    int? Year,
    int? Month,
    decimal NetEarnings = 0,
    decimal GrossEarnings = 0,
    decimal CashCollected = 0,
    decimal Commission = 0,
    int Trips = 0,
    double Kilometers = 0,
    double OnlineHours = 0,
    double RideHours = 0)
{
    /// <summary>Cursele, rând cu rând. Doar raportul de curse le are; celelalte sunt totaluri.</summary>
    public IReadOnlyList<ParsedUberTrip> TripRows { get; init; } = [];

    /// <summary>Tranzacțiile, rând cu rând: doar raportul de plăți pe comandă le are.</summary>
    public IReadOnlyList<ParsedUberPayment> PaymentRows { get; init; } = [];

    /// <summary>Zilele raportului, din numele fișierului; <c>null</c> dacă numele nu le are.</summary>
    public DateOnly? RangeStart { get; init; }

    public DateOnly? RangeEnd { get; init; }
}

internal sealed record ParsedUberPayment(
    string TransactionUuid,
    string TripUuid,
    string Description,
    DateTime ProcessedAtUtc,
    decimal Earnings,
    decimal CashCollected);

internal sealed record ParsedUberTrip(
    string TripUuid,
    DateTime RequestedAtUtc,
    DateTime? DroppedOffAtUtc,
    string PickupAddress,
    string DestinationAddress,
    double DistanceKm,
    string Status,
    string ProductType,
    string PaymentType);

internal static class UberCsvParser
{
    public const string Earnings = "earnings";
    public const string Hours = "hours";
    public const string Trips = "trips";

    /// <summary>Plăți pe comandă (<c>payments_order</c>): câștigul fiecărei curse, cu ora lui.</summary>
    public const string Orders = "orders";

    /// <summary>Performanța vehiculelor: orele online și în curse, pe tot intervalul.</summary>
    public const string Vehicles = "vehicles";

    public static Result<ParsedUberCsv> Parse(string fileName, string content)
    {
        Result<ParsedUberCsv> parsed = ParseContent(fileName, content);
        if (parsed.IsFailure || FileRange(fileName) is not { } range)
        {
            return parsed;
        }

        // Fără dată în rânduri (câștiguri, activitate), luna e cea în care se termină raportul.
        return parsed.Value with
        {
            Year = parsed.Value.Year ?? range.End.Year,
            Month = parsed.Value.Month ?? range.End.Month,
            RangeStart = range.Start,
            RangeEnd = range.End,
        };
    }

    /// <summary>Uber își numește rapoartele <c>20261130-20261201-driver_activity-Nume.csv</c>: primele două date sunt zilele lui.</summary>
    internal static (DateOnly Start, DateOnly End)? FileRange(string fileName)
    {
        System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
            Path.GetFileName(fileName), @"^(\d{8})-(\d{8})-", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!match.Success
            || !DateOnly.TryParseExact(match.Groups[1].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly start)
            || !DateOnly.TryParseExact(match.Groups[2].Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly end)
            || end < start)
        {
            return null;
        }

        return (start, end);
    }

    private static Result<ParsedUberCsv> ParseContent(string fileName, string content)
    {
        List<string[]> rows = ReadRows(content);
        if (rows.Count < 2)
        {
            return Result.Failure<ParsedUberCsv>(
                Error.Problem("Uber.InvalidCsv", $"Fișierul {fileName} nu conține rânduri CSV valide."));
        }

        string[] header = rows[0];
        string normalizedHeader = Normalize(string.Join(",", header));

        // Plățile pe comandă au și ele „Câștiguri primite”; le deosebește ora procesării.
        if (normalizedHeader.Contains(Normalize("procesat la")))
        {
            return ParseOrders(fileName, header, rows.Skip(1));
        }

        if (normalizedHeader.Contains(Normalize("ore online")))
        {
            return ParseVehicles(fileName, header, rows.Skip(1));
        }

        if (normalizedHeader.Contains(Normalize("castiguri primite")))
        {
            return ParseEarnings(fileName, header, rows.Skip(1));
        }

        if (normalizedHeader.Contains(Normalize("durata conectarii")))
        {
            return ParseHours(fileName, header, rows.Skip(1));
        }

        if (normalizedHeader.Contains(Normalize("distanta cursei")))
        {
            return ParseTrips(fileName, header, rows.Skip(1));
        }

        return Result.Failure<ParsedUberCsv>(
            Error.Problem("Uber.UnknownCsv", $"Fișierul {fileName} nu pare să fie un CSV Uber acceptat."));
    }

    private static Result<ParsedUberCsv> ParseEarnings(string fileName, string[] header, IEnumerable<string[]> rows)
    {
        string[]? row = rows.FirstOrDefault(r => r.Length > 3 && Guid.TryParse(Cell(r, 0), out _));
        if (row is null)
        {
            return Invalid(fileName);
        }

        decimal net = ReadMoney(row, ExactColumn(header, "Câștiguri primite : Câștigurile tale"));
        decimal gross = ReadMoney(row, ExactColumn(header, "Câștiguri primite:Câștigurile tale:Tarif:Tarif"));
        decimal cash = Math.Abs(ReadMoney(row, ContainsColumn(header, "numerar incasat")));
        decimal commission = Math.Abs(ReadMoney(row, ContainsColumn(header, "taxa de servicii")));

        return new ParsedUberCsv(Earnings, null, null, net, gross, cash, commission);
    }

    private static Result<ParsedUberCsv> ParseOrders(string fileName, string[] header, IEnumerable<string[]> rows)
    {
        int tripIndex = ContainsColumn(header, "al cursei");
        int descriptionIndex = ContainsColumn(header, "descriere");
        int processedIndex = ContainsColumn(header, "procesat la");
        int earningsIndex = ExactColumn(header, "Câștiguri primite : Câștigurile tale");
        int cashIndex = ContainsColumn(header, "numerar incasat");
        List<ParsedUberPayment> payments = [];
        decimal net = 0m;
        decimal cash = 0m;

        foreach (string[] row in rows.Where(r => r.Length > processedIndex && Guid.TryParse(Cell(r, 0), out _)))
        {
            string description = Cell(row, descriptionIndex);
            // Transferurile în cont nu sunt câștig: doar mută banii deja câștigați.
            if (description.Contains("payout", StringComparison.OrdinalIgnoreCase)
                || description.Contains("transfer", StringComparison.OrdinalIgnoreCase)
                || ReadProcessedAt(Cell(row, processedIndex)) is not { } processed)
            {
                continue;
            }

            decimal earnings = ReadMoney(row, earningsIndex);
            decimal collected = Math.Abs(ReadMoney(row, cashIndex));
            payments.Add(new ParsedUberPayment(Cell(row, 0), Cell(row, tripIndex), description, processed, earnings, collected));
            net += earnings;
            cash += collected;
        }

        if (payments.Count == 0)
        {
            return Invalid(fileName);
        }

        DateTime first = TimeZoneInfo.ConvertTimeFromUtc(payments.Min(p => p.ProcessedAtUtc), PfaDashboard.PfaDashboardPeriod.RomaniaTimeZone());
        return new ParsedUberCsv(Orders, first.Year, first.Month, net, CashCollected: cash) { PaymentRows = payments };
    }

    /// <summary>Un rând pe vehicul: se adună orele și cursele tuturor.</summary>
    private static Result<ParsedUberCsv> ParseVehicles(string fileName, string[] header, IEnumerable<string[]> rows)
    {
        var vehicles = rows.Where(r => r.Length > 5 && Guid.TryParse(Cell(r, 0), out _)).ToList();
        if (vehicles.Count == 0)
        {
            return Invalid(fileName);
        }

        int onlineIndex = ContainsColumn(header, "ore online");
        int rideIndex = ContainsColumn(header, "ore in curse");
        int tripsIndex = ContainsColumn(header, "total trips");
        return new ParsedUberCsv(
            Vehicles,
            null,
            null,
            Trips: vehicles.Sum(row => (int)ReadDouble(row, tripsIndex)),
            OnlineHours: Math.Round(vehicles.Sum(row => ReadDouble(row, onlineIndex)), 2),
            RideHours: Math.Round(vehicles.Sum(row => ReadDouble(row, rideIndex)), 2));
    }

    /// <summary><c>2026-12-01 13:36:32.135 +0200 EET</c>: ora cu fusul ei; numele fusului se ignoră.</summary>
    private static DateTime? ReadProcessedAt(string value)
    {
        string[] parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 3)
        {
            return null;
        }

        // „+0200” → „+02:00”, forma pe care o citește „zzz”.
        string offset = parts[2].Length == 5 ? $"{parts[2][..3]}:{parts[2][3..]}" : parts[2];
        return DateTimeOffset.TryParseExact(
                $"{parts[0]} {parts[1]} {offset}",
                ["yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", "yyyy-MM-dd HH:mm:ss zzz"],
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out DateTimeOffset processed)
            ? processed.UtcDateTime
            : null;
    }

    private static Result<ParsedUberCsv> ParseHours(string fileName, string[] header, IEnumerable<string[]> rows)
    {
        string[]? row = rows.FirstOrDefault(r => r.Length > 5 && Guid.TryParse(Cell(r, 0), out _));
        if (row is null)
        {
            return Invalid(fileName);
        }

        return new ParsedUberCsv(
            Hours,
            null,
            null,
            Trips: ReadInt(row, ContainsColumn(header, "curse finalizate")),
            OnlineHours: ReadUberHours(Cell(row, ContainsColumn(header, "durata conectarii"))),
            RideHours: ReadUberHours(Cell(row, ContainsColumn(header, "durata cursei"))));
    }

    private static Result<ParsedUberCsv> ParseTrips(string fileName, string[] header, IEnumerable<string[]> rows)
    {
        int distanceIndex = ContainsColumn(header, "distanta cursei");
        int statusIndex = ContainsColumn(header, "starea cursei");
        int dateIndex = ContainsColumn(header, "ora la care a fost comandata cursa");
        int dropoffIndex = ContainsColumn(header, "ora sosirii la destinatie");
        int pickupIndex = ContainsColumn(header, "adresa de preluare");
        int destinationIndex = ContainsColumn(header, "adresa destinatiei");
        int productIndex = ContainsColumn(header, "tipul produsului");
        int paymentIndex = ContainsColumn(header, "tip de plata");
        int trips = 0;
        double km = 0;
        int? year = null;
        int? month = null;
        List<ParsedUberTrip> tripRows = [];

        foreach (string[] row in rows.Where(r => r.Length > statusIndex && Guid.TryParse(Cell(r, 0), out _)))
        {
            DateTime? requested = ReadUberLocalTime(Cell(row, dateIndex));
            if (year is null && requested is DateTime local)
            {
                year = local.Year;
                month = local.Month;
            }

            string status = Cell(row, statusIndex);
            double distance = ReadDouble(row, distanceIndex);

            if (requested is DateTime requestedLocal)
            {
                tripRows.Add(new ParsedUberTrip(
                    Cell(row, 0),
                    ToUtc(requestedLocal),
                    ReadUberLocalTime(Cell(row, dropoffIndex)) is DateTime dropoff ? ToUtc(dropoff) : null,
                    Cell(row, pickupIndex),
                    Cell(row, destinationIndex),
                    distance,
                    status,
                    Cell(row, productIndex),
                    Cell(row, paymentIndex)));
            }

            if (!status.Equals("completed", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            trips++;
            km += distance;
        }

        if (trips == 0 && year is null)
        {
            return Invalid(fileName);
        }

        return new ParsedUberCsv(Trips, year, month, Trips: trips, Kilometers: km) { TripRows = tripRows };
    }

    /// <summary>
    /// Orele din raport sunt ora României, fără fus („6/22/2026 17:32”). Luna importului se ia
    /// din ora locală, ca înainte; cursa se salvează în UTC, ca restul istoricului.
    /// </summary>
    private static DateTime? ReadUberLocalTime(string value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime date)
            ? DateTime.SpecifyKind(date, DateTimeKind.Unspecified)
            : null;

    private static DateTime ToUtc(DateTime romaniaLocal)
    {
        TimeZoneInfo zone = PfaDashboard.PfaDashboardPeriod.RomaniaTimeZone();
        // Ora sărită la trecerea pe ora de vară (03:00–04:00) nu există local; conversia ar arunca.
        DateTime valid = zone.IsInvalidTime(romaniaLocal) ? romaniaLocal.AddHours(1) : romaniaLocal;
        return TimeZoneInfo.ConvertTimeToUtc(valid, zone);
    }

    private static Result<ParsedUberCsv> Invalid(string fileName) =>
        Result.Failure<ParsedUberCsv>(Error.Problem("Uber.InvalidCsv", $"Fișierul {fileName} nu are date Uber valide."));

    private static List<string[]> ReadRows(string content)
    {
        using var reader = new StringReader(content);
        List<string[]> rows = [];
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!string.IsNullOrWhiteSpace(line))
            {
                rows.Add(ParseLine(line));
            }
        }

        return rows;
    }

    private static string[] ParseLine(string line)
    {
        List<string> cells = [];
        var current = new System.Text.StringBuilder();
        bool quoted = false;

        int i = 0;
        while (i < line.Length)
        {
            char ch = line[i];
            if (ch == '"' && quoted && i + 1 < line.Length && line[i + 1] == '"')
            {
                current.Append('"');
                i += 2;
                continue;
            }
            else if (ch == '"')
            {
                quoted = !quoted;
            }
            else if (ch == ',' && !quoted)
            {
                cells.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(ch);
            }

            i++;
        }

        cells.Add(current.ToString());
        return cells.ToArray();
    }

    private static int ExactColumn(string[] header, string name)
    {
        string target = Normalize(name);
        for (int i = 0; i < header.Length; i++)
        {
            if (Normalize(header[i]) == target)
            {
                return i;
            }
        }

        return -1;
    }

    private static int ContainsColumn(string[] header, string text)
    {
        string target = Normalize(text);
        for (int i = 0; i < header.Length; i++)
        {
            if (Normalize(header[i]).Contains(target))
            {
                return i;
            }
        }

        return -1;
    }

    private static decimal ReadMoney(string[] row, int index) =>
        decimal.TryParse(Cell(row, index), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value)
            ? value
            : 0m;

    private static double ReadDouble(string[] row, int index) =>
        double.TryParse(Cell(row, index), NumberStyles.Number, CultureInfo.InvariantCulture, out double value)
            ? value
            : 0;

    private static int ReadInt(string[] row, int index) =>
        int.TryParse(Cell(row, index), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? value
            : 0;

    private static double ReadUberHours(string value)
    {
        string[] parts = value.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length != 3
            || !int.TryParse(parts[0], out int days)
            || !int.TryParse(parts[1], out int hours)
            || !int.TryParse(parts[2], out int minutes))
        {
            return 0;
        }

        return Math.Round(days * 24 + hours + minutes / 60.0, 2);
    }

    private static string Cell(string[] row, int index) =>
        index >= 0 && index < row.Length ? row[index].Trim().Trim('\ufeff') : string.Empty;

    private static string Normalize(string value)
    {
        string text = value.Trim().Trim('\ufeff').Replace('\u00a0', ' ').ToUpperInvariant().Normalize(NormalizationForm.FormD);
        Span<char> buffer = stackalloc char[text.Length];
        int length = 0;
        foreach (char ch in text)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
            {
                buffer[length++] = ch;
            }
        }

        return new string(buffer[..length]).Normalize(NormalizationForm.FormC);
    }
}
