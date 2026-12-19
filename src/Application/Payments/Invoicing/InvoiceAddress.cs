using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Application.Payments.Invoicing;

/// <summary>
/// Adresa în forma cerută de e-Factura (CIUS-RO): județul codificat ISO 3166-2:RO, iar în București
/// localitatea scrisă <c>SECTOR1</c>…<c>SECTOR6</c>.
/// </summary>
public sealed partial record InvoiceAddress(string Street, string City, string CountyCode)
{
    private static readonly Dictionary<string, string> Counties = new(StringComparer.Ordinal)
    {
        ["ALBA"] = "AB", ["ARAD"] = "AR", ["ARGES"] = "AG", ["BACAU"] = "BC", ["BIHOR"] = "BH",
        ["BISTRITA NASAUD"] = "BN", ["BOTOSANI"] = "BT", ["BRAILA"] = "BR", ["BRASOV"] = "BV",
        ["BUCURESTI"] = "B", ["BUZAU"] = "BZ", ["CALARASI"] = "CL", ["CARAS SEVERIN"] = "CS",
        ["CLUJ"] = "CJ", ["CONSTANTA"] = "CT", ["COVASNA"] = "CV", ["DAMBOVITA"] = "DB",
        ["DOLJ"] = "DJ", ["GALATI"] = "GL", ["GIURGIU"] = "GR", ["GORJ"] = "GJ", ["HARGHITA"] = "HR",
        ["HUNEDOARA"] = "HD", ["IALOMITA"] = "IL", ["IASI"] = "IS", ["ILFOV"] = "IF",
        ["MARAMURES"] = "MM", ["MEHEDINTI"] = "MH", ["MURES"] = "MS", ["NEAMT"] = "NT", ["OLT"] = "OT",
        ["PRAHOVA"] = "PH", ["SALAJ"] = "SJ", ["SATU MARE"] = "SM", ["SIBIU"] = "SB", ["SUCEAVA"] = "SV",
        ["TELEORMAN"] = "TR", ["TIMIS"] = "TM", ["TULCEA"] = "TL", ["VALCEA"] = "VL", ["VASLUI"] = "VS",
        ["VRANCEA"] = "VN",
    };

    /// <summary>Adresa pentru XML; <c>null</c> dacă lipsește ceva ce ANAF cere.</summary>
    public static InvoiceAddress? Create(string? street, string? city, string? county)
    {
        if (string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(city) && string.IsNullOrWhiteSpace(county))
        {
            return null;
        }

        string? code = CountyIso(county) ?? (Plain(city).Contains("BUCURESTI", StringComparison.Ordinal) ? "RO-B" : null);
        if (code is null)
        {
            return null;
        }

        if (code != "RO-B")
        {
            return string.IsNullOrWhiteSpace(city) ? null : new InvoiceAddress(street.Trim(), city.Trim(), code);
        }

        // Sectorul poate sta în localitate, în județ sau în stradă.
        Match sector = Sector().Match(Plain($"{city} {county} {street}"));
        return sector.Success ? new InvoiceAddress(street.Trim(), $"SECTOR{sector.Groups[1].Value}", code) : null;
    }

    /// <summary>
    /// Adresa din XML când nu știm tot: ce avem rămâne, iar ce lipsește e o liniuță. Validatorul ANAF o
    /// acceptă, dar nu acceptă un câmp absent. Cere și un județ codificat: când nu-l știm, e al nostru
    /// (<paramref name="fallbackCounty"/>); în București, fără sector cunoscut, e sectorul 1.
    /// </summary>
    public static InvoiceAddress OrPlaceholder(string? street, string? city, string? county, string fallbackCounty)
    {
        if (Create(street, city, county) is { } complete)
        {
            return complete;
        }

        string line = string.IsNullOrWhiteSpace(street) ? Unknown : street.Trim();
        string place = string.IsNullOrWhiteSpace(city) ? Unknown : city.Trim();
        string code = CountyIso(county) ?? (Plain(city).Contains("BUCURESTI", StringComparison.Ordinal) ? "RO-B" : fallbackCounty);
        if (code != "RO-B")
        {
            return new InvoiceAddress(line, place, code);
        }

        Match sector = Sector().Match(Plain($"{city} {county} {street}"));
        return new InvoiceAddress(line, $"SECTOR{(sector.Success ? sector.Groups[1].Value : "1")}", code);
    }

    private const string Unknown = "-";

    public static string? CountyIso(string? county)
    {
        string plain = Plain(county);
        if (plain.Length == 0)
        {
            return null;
        }

        // Deja codificat: „RO-IF” sau „IF”.
        string bare = plain.StartsWith("RO ", StringComparison.Ordinal) ? plain[3..] : plain;
        if (Counties.ContainsValue(bare))
        {
            return $"RO-{bare}";
        }

        string name = CountyPrefix().Replace(plain, string.Empty).Trim();
        if (Counties.TryGetValue(name, out string? code))
        {
            return $"RO-{code}";
        }

        return name.Contains("BUCURESTI", StringComparison.Ordinal) ? "RO-B" : null;
    }

    /// <summary>Majuscule, fără diacritice și fără punctuație.</summary>
    private static string Plain(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        foreach (char c in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            builder.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ');
        }

        return Spaces().Replace(builder.ToString(), " ").Trim();
    }

    [GeneratedRegex(@"\bSEC(?:T(?:OR(?:UL)?)?)?\s*([1-6])\b")]
    private static partial Regex Sector();

    [GeneratedRegex(@"^(?:JUDETUL|JUD|MUNICIPIUL|MUN)\s+")]
    private static partial Regex CountyPrefix();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
