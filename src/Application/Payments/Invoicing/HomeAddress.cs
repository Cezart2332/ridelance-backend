using System.Globalization;
using System.Text;
using Domain.PfaRegistrations.CompanyFormation;

namespace Application.Payments.Invoicing;

/// <summary>
/// Domiciliul din buletin adus în forma de pe factură: o linie de stradă și localitatea cu județul.
/// </summary>
public static class HomeAddress
{
    private static readonly string[] StreetTypes =
    [
        "STR", "STRADA", "BD", "BDUL", "BLVD", "BULEVARDUL", "CALEA", "SOS", "SOSEAUA", "ALEEA", "AL",
        "PIATA", "PTA", "INTR", "INTRAREA", "SPLAIUL", "SPL", "DRUMUL", "PRELUNGIREA", "PREL", "SAT", "CART", "CARTIER",
    ];

    /// <summary>Adresa din câmpurile <c>DOMICILIU_*</c> citite de pe act.</summary>
    public static Adresa FromFields(IEnumerable<(string Key, string? Value)> fields)
    {
        var address = new Adresa();
        foreach ((string key, string? raw) in fields)
        {
            string? value = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            switch (key.Trim().ToUpperInvariant())
            {
                case "DOMICILIU_JUDET": address.Judet = value; break;
                case "DOMICILIU_LOCALITATE": address.Localitate = value; break;
                case "DOMICILIU_STRADA": address.Strada = value; break;
                case "DOMICILIU_NUMAR": address.Numar = value; break;
                case "DOMICILIU_BLOC": address.Bloc = value; break;
                case "DOMICILIU_SCARA": address.Scara = value; break;
                case "DOMICILIU_ETAJ": address.Etaj = value; break;
                case "DOMICILIU_APARTAMENT": address.Apartament = value; break;
                case "DOMICILIU_COD_POSTAL": address.CodPostal = value; break;
            }
        }

        return address;
    }

    /// <summary>
    /// Strada, localitatea și județul pentru factură. Buletinele din București scriu sectorul în locul
    /// județului („Sec.3”): rămâne lângă localitate, altfel factura n-ar avea sectorul cerut de ANAF.
    /// </summary>
    public static (string? Street, string? City, string? County) ForInvoice(Adresa address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (string.IsNullOrWhiteSpace(address.Strada))
        {
            return (null, address.Localitate, address.Judet);
        }

        string? canonical = Judete.Canonical(address.Judet);
        string? county = canonical ?? address.Judet?.Trim();
        string? city = address.Localitate?.Trim();
        bool sectorInCounty = canonical == "București" && address.Judet!.Any(char.IsAsciiDigit);
        if (sectorInCounty && (city is null || !city.Any(char.IsAsciiDigit)))
        {
            city = string.Join(' ', new[] { city, address.Judet!.Trim() }.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        return (StreetLine(address), city, county);
    }

    private static string StreetLine(Adresa address)
    {
        string name = address.Strada!.Trim();
        string first = Plain(name).Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var line = new StringBuilder(StreetTypes.Contains(first, StringComparer.Ordinal) ? name : $"Str. {name}");
        Append(line, "nr.", address.Numar, separator: " ");
        Append(line, "bl.", address.Bloc);
        Append(line, "sc.", address.Scara);
        Append(line, "et.", address.Etaj);
        Append(line, "ap.", address.Apartament);
        return line.ToString();
    }

    private static void Append(StringBuilder line, string label, string? value, string separator = ", ")
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            line.Append(separator).Append(label).Append(' ').Append(value.Trim());
        }
    }

    private static string Plain(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (char c in value.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ');
            }
        }

        return builder.ToString();
    }
}
