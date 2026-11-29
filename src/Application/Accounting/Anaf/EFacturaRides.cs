using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Domain.Accounting;

namespace Application.Accounting.Anaf;

/// <summary>
/// Facturile curselor: Fonoa le emite în numele PFA-ului, din Uber și Bolt, și le trimite în SPV.
/// La noi apar ca „factură trimisă”; le arătăm separat, în „Facturi curse”.
/// </summary>
/// <remarks>
/// O recunoaștem după articol („Tarif de călătorie”, cursă, transport) sau după cumpărător: pasagerul
/// e persoană fizică fără identificator (13 de zero sau nimic), adică factură B2C.
/// </remarks>
public static partial class EFacturaRides
{
    /// <summary>Versiunea citirii din XML: mesajele citite cu una mai veche se recitesc la sincronizare.</summary>
    public const int ParserVersion = 1;

    internal static bool IsRide(EFacturaMessageKind kind, EFacturaInvoice invoice) =>
        kind == EFacturaMessageKind.Sent &&
        ((invoice.ItemNames ?? []).Any(name => RideItem().IsMatch(Plain(name))) || IsAnonymousBuyer(invoice.CustomerCif));

    private static bool IsAnonymousBuyer(string? id) =>
        string.IsNullOrWhiteSpace(id) || id.Trim().All(c => c == '0' || c == '-');

    /// <summary>Fără diacritice și fără literele pierdute la codare („Tarif de cltorie”).</summary>
    private static string Plain(string value)
    {
        string decomposed = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    [GeneratedRegex(@"tarif de c\w*l\w*torie|calatori|\bcursa\b|\bcurse\b|transport|\bride\b|\btrip\b|\bfare\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RideItem();
}
