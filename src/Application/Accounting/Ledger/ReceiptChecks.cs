using System.Globalization;
using Application.Abstractions.Ai;
using Domain.PfaRegistrations;

namespace Application.Accounting.Ledger;

/// <summary>
/// Validările după citirea AI (ca la pfasimplu: fiecare câmp are o validare). Un document care nu trece
/// nu se pierde și nu rămâne tăcut cu câmpuri goale: păstrează motivul, iar adminul îl vede.
/// </summary>
public static class ReceiptChecks
{
    private static readonly CultureInfo Ro = CultureInfo.GetCultureInfo("ro-RO");

    /// <summary>Ce nu e în regulă cu citirea; listă goală = documentul e complet și coerent.</summary>
    public static IReadOnlyList<string> Issues(ExpenseReceiptReading reading, DateOnly today, IReadOnlySet<string> closedPeriods)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(closedPeriods);
        var issues = new List<string>();
        if (reading.Total is not { } total || total <= 0)
        {
            issues.Add("Totalul nu s-a citit.");
        }

        if (reading.Date is not { } date)
        {
            issues.Add("Data nu s-a citit.");
        }
        else if (date > today)
        {
            issues.Add($"Data {date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture)} e în viitor.");
        }
        else if (closedPeriods.Contains(LedgerSupport.PeriodOf(date)))
        {
            issues.Add($"Luna {date.ToString("MM.yyyy", CultureInfo.InvariantCulture)} e închisă.");
        }

        if (string.IsNullOrWhiteSpace(reading.Merchant))
        {
            issues.Add("Comerciantul nu s-a citit.");
        }

        if (reading.MerchantCui is { Length: > 0 } cui && !CuiValidator.Validate(cui).IsValid)
        {
            issues.Add($"CUI-ul comerciantului ({cui}) nu e valid.");
        }

        if (reading.Total is { } read && read > 0 && reading.Lines is { Count: > 0 } lines && lines.All(line => line.Amount is not null))
        {
            decimal sum = lines.Sum(line => line.Amount!.Value);
            if (Math.Abs(sum - read) > 0.01m)
            {
                issues.Add($"Totalul ({Lei(read)}) nu e suma liniilor ({Lei(sum)}).");
            }
        }

        return issues;
    }

    private static string Lei(decimal value) => value.ToString("#,##0.00", Ro) + " lei";
}
