using System.Text.RegularExpressions;

namespace Application.Accounting.Ledger;

/// <summary>
/// Comerciantul unei plăți cu cardul, scos din detaliile băncii când extrasul n-are contrapartidă.
/// BCR scrie „… Locatie &lt;terminal&gt; RO &lt;comerciant&gt;”, cu numele tăiat după câteva litere
/// („RO LUKO”, „RO MCD”). Numele tăiat se completează doar dintr-un dicționar de comercianți cunoscuți,
/// când începutul e al unuia singur; altfel rămâne cum e scris.
/// </summary>
public static class CardMerchants
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex Location = new(
        @"\bLocatie\s+(?:.*?\s)??\bRO\s+(?<merchant>[A-Z0-9][A-Z0-9 .&'\-]*?)\s*(?:$|[,;]|\bData\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    /// <summary>Numele întregi, cu prescurtările pe care le folosesc băncile.</summary>
    private static readonly (string Name, string[] Prefixes)[] Known =
    [
        ("LUKOIL", ["LUKOIL", "LUK"]),
        ("OMV PETROM", ["OMV"]),
        ("PETROM", ["PETROM", "PETR"]),
        ("ROMPETROL", ["ROMPETROL", "ROMP"]),
        ("MOL", ["MOL "]),
        ("SOCAR", ["SOCAR", "SOCA"]),
        ("GAZPROM", ["GAZPROM", "GAZP"]),
        ("MCDONALDS", ["MCDONALD", "MCD"]),
        ("KFC", ["KFC"]),
        ("BURGER KING", ["BURGER", "BURG"]),
        ("KEBAB", ["KEBAB", "KEBA"]),
        ("STARBUCKS", ["STARBUCKS", "STARB"]),
        ("GLOVO", ["GLOVO"]),
        ("TAZZ", ["TAZZ"]),
        ("KAUFLAND", ["KAUFLAND", "KAUF"]),
        ("LIDL", ["LIDL"]),
        ("CARREFOUR", ["CARREFOUR", "CARREF"]),
        ("MEGA IMAGE", ["MEGA IMAGE", "MEGA IM"]),
        ("PROFI", ["PROFI"]),
        ("PENNY", ["PENNY"]),
        ("AUCHAN", ["AUCHAN", "AUCH"]),
        ("ORANGE", ["ORANGE"]),
        ("VODAFONE", ["VODAFONE", "VODAF"]),
        ("DIGI", ["DIGI ", "RCS RDS", "RCS&RDS"]),
        ("TELEKOM", ["TELEKOM"]),
        ("DEDEMAN", ["DEDEMAN", "DEDEM"]),
        ("EMAG", ["EMAG"]),
    ];

    /// <summary>Comerciantul din detalii, întreg dacă e cunoscut; null fără „Locatie … RO …”.</summary>
    public static string? FromDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        Match match = Location.Match(details);
        if (!match.Success)
        {
            return null;
        }

        string written = Regex.Replace(match.Groups["merchant"].Value.Trim().ToUpperInvariant(), @"\s+", " ", RegexOptions.None, Timeout);
        if (written.Length < 3)
        {
            return null;
        }

        return Resolve(written) ?? written;
    }

    /// <summary>Numele întreg al comerciantului scris (poate tăiat), dacă îl recunoaște un singur nume cunoscut.</summary>
    public static string? Resolve(string written)
    {
        ArgumentNullException.ThrowIfNull(written);
        string text = written.ToUpperInvariant() + " ";
        List<string> names = [.. Known
            .Where(known => known.Prefixes.Any(prefix => text.StartsWith(prefix, StringComparison.Ordinal) ||
                                                         prefix.StartsWith(written.ToUpperInvariant(), StringComparison.Ordinal) && written.Length >= 3))
            .Select(known => known.Name)
            .Distinct()];
        return names.Count == 1 ? names[0] : null;
    }
}
