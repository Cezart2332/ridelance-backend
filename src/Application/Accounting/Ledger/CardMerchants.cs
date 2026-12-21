using System.Text.RegularExpressions;

namespace Application.Accounting.Ledger;

/// <summary>
/// Comerciantul unei plăți cu cardul, scos din detaliile băncii când extrasul n-are contrapartidă.
/// BCR scrie „… Locatie: &lt;terminal&gt; RO &lt;comerciant&gt; &lt;oraș&gt;. Data_Ora: …” (cu sau fără „:”), cu numele tăiat după câteva litere
/// („RO LUKO”, „RO MCD”). Numele tăiat se completează doar dintr-un dicționar de comercianți cunoscuți,
/// când începutul e al unuia singur; altfel rămâne cum e scris. La celelalte bănci (BT, ING, Raiffeisen,
/// Revolut) formatul detaliilor diferă, deci nu se ghicește o structură: se caută în text numele întregi
/// din dicționar, ca cuvinte, și se acceptă doar când apare un singur comerciant cunoscut.
/// </summary>
public static class CardMerchants
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private static readonly Regex Location = new(
        @"\bLocatie:?\s+(?:.*?\s)??\bRO\s+(?<merchant>[A-Z0-9][A-Z0-9 .&'\-]*?)\s*(?:$|[,;]|\.?\s*\bData(?:\b|_))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Timeout);

    /// <summary>Orașul scris de bancă după nume („ZEUS SERVICE SRL BUCURESTI”) nu e parte din nume.</summary>
    private static readonly Regex City = new(
        @"\s+(?:BUCURESTI|BUCHAREST|SECTOR ?[1-6]|ILFOV|VOLUNTARI|OTOPENI|MAGURELE|BRAGADIRU|POPESTI[ \-]LEORDENI|CHIAJNA|PANTELIMON|CLUJ(?:[ \-]NAPOCA)?|TIMISOARA|IASI|CONSTANTA|BRASOV|PLOIESTI|PITESTI|CRAIOVA|GALATI|ORADEA|SIBIU|ARAD|BACAU|BUZAU|SUCEAVA|GIURGIU|TARGOVISTE)$",
        RegexOptions.CultureInvariant, Timeout);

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

    /// <summary>Numele întregi, ca cuvinte, pentru detaliile fără „Locatie … RO …” (orice bancă).</summary>
    private static readonly (string Name, Regex Words)[] Whole =
    [
        .. new (string Name, string Pattern)[]
        {
            ("LUKOIL", "LUKOIL"),
            ("OMV PETROM", "OMV"),
            ("PETROM", "PETROM"),
            ("ROMPETROL", "ROMPETROL"),
            ("MOL", "MOL"),
            ("SOCAR", "SOCAR"),
            ("GAZPROM", "GAZPROM"),
            ("MCDONALDS", "MC ?DONALD'?S?"),
            ("KFC", "KFC"),
            ("BURGER KING", "BURGER ?KING"),
            ("STARBUCKS", "STARBUCKS"),
            ("GLOVO", "GLOVO"),
            ("TAZZ", "TAZZ"),
            ("KAUFLAND", "KAUFLAND"),
            ("LIDL", "LIDL"),
            ("CARREFOUR", "CARREFOUR"),
            ("MEGA IMAGE", "MEGA ?IMAGE"),
            ("PROFI", "PROFI"),
            ("PENNY", "PENNY"),
            ("AUCHAN", "AUCHAN"),
            ("ORANGE", "ORANGE"),
            ("VODAFONE", "VODAFONE"),
            ("DIGI", "DIGI|RCS ?& ?RDS|RCS RDS"),
            ("TELEKOM", "TELEKOM"),
            ("DEDEMAN", "DEDEMAN"),
            ("EMAG", "EMAG"),
        }.Select(known => (known.Name, new Regex($@"(?<![A-Z0-9])(?:{known.Pattern})(?![A-Z0-9])", RegexOptions.CultureInvariant, Timeout))),
    ];

    /// <summary>
    /// Comerciantul din detalii: din „Locatie … RO …” (BCR), întreg dacă e cunoscut; altfel singurul comerciant
    /// cunoscut numit întreg în text; null când nu e niciunul sau sunt mai mulți.
    /// </summary>
    public static string? FromDetails(string? details)
    {
        if (string.IsNullOrWhiteSpace(details))
        {
            return null;
        }

        Match match = Location.Match(details);
        if (!match.Success)
        {
            return Named(details);
        }

        string written = Regex.Replace(match.Groups["merchant"].Value.Trim().ToUpperInvariant(), @"\s+", " ", RegexOptions.None, Timeout);
        if (written.Length < 3)
        {
            return null;
        }

        if (City.Replace(written, string.Empty) is { Length: >= 3 } name)
        {
            written = name.TrimEnd('.', ' ');
        }

        return Resolve(written) ?? written;
    }

    /// <summary>Singurul comerciant cunoscut numit întreg în text (OMV PETROM acoperă și „PETROM”).</summary>
    public static string? Named(string details)
    {
        ArgumentNullException.ThrowIfNull(details);
        string text = details.ToUpperInvariant();
        List<string> names = [.. Whole.Where(known => known.Words.IsMatch(text)).Select(known => known.Name).Distinct()];
        if (names.Contains("OMV PETROM"))
        {
            names.Remove("PETROM");
        }

        return names.Count == 1 ? names[0] : null;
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
