using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Domain.Accounting;

namespace Application.Accounting.Anaf;

/// <summary>Ce am recunoscut într-o factură: cine a generat-o, dacă e o cursă și din ce platformă.</summary>
internal sealed record EFacturaClassification(EFacturaOrigin Origin, bool IsRide, RidePlatform? Platform)
{
    public static readonly EFacturaClassification None = new(EFacturaOrigin.Unknown, false, null);
}

/// <summary>
/// Facturile curselor: emise în numele PFA-ului, din Uber și Bolt, de Fonoa sau (înainte) de Oblio, și
/// trimise în SPV. Le arătăm separat, în „Facturi curse”.
/// </summary>
/// <remarks>
/// Întâi furnizorul: factura e a PFA-ului dacă are CUI-ul lui (sau ANAF o dă ca „trimisă”). Apoi
/// amprenta programului care a generat XML-ul:
/// <list type="bullet">
/// <item>Oblio scrie <c>generata cu oblio</c>, iar la curse nota „Factura Bolt : serie număr”.
/// Cumpărătorul e pasagerul sau, pentru o parte din curse, chiar Bolt Operations OU.</item>
/// <item>Fonoa numerotează fără serie, pe unitatea E48, cu spațiul de nume <c>ccts</c> declarat și
/// articolul „Tarif de călătorie”.</item>
/// </list>
/// O factură pe care PFA-ul a făcut-o singur în Oblio, fără nota platformei, rămâne în e-Factura.
/// </remarks>
public static partial class EFacturaRides
{
    /// <summary>Versiunea citirii din XML: mesajele citite cu una mai veche se recitesc din arhivă.</summary>
    public const int ParserVersion = 3;

    /// <summary>Semnul facturilor emise din aplicația noastră; nu sunt niciodată curse.</summary>
    public const string OwnMarker = "generata cu ridelance";

    internal static EFacturaClassification Classify(EFacturaMessageKind kind, EFacturaInvoice invoice, string? pfaCui)
    {
        if (!IsIssuedBy(kind, invoice, pfaCui))
        {
            return EFacturaClassification.None;
        }

        EFacturaOrigin origin = OriginOf(invoice);
        RidePlatform? platform = NotedPlatform(invoice) ?? BuyerPlatform(invoice);
        bool passenger = IsAnonymousBuyer(invoice.CustomerCif) || BuyerPlatform(invoice) is not null;
        bool ride = origin switch
        {
            EFacturaOrigin.Ridelance => false,
            EFacturaOrigin.Oblio => NotedPlatform(invoice) is not null || passenger && HasItem(invoice, RideItem()),
            EFacturaOrigin.Fonoa => passenger || HasItem(invoice, RideItem()),
            _ => passenger && (HasItem(invoice, RideItem()) || HasItem(invoice, LooseRideItem())),
        };
        return new EFacturaClassification(origin, ride, ride ? platform : null);
    }

    /// <summary>Factura e emisă de PFA, oricum ar fi ajuns la noi (SPV sau XML încărcat).</summary>
    internal static bool IsIssuedBy(EFacturaMessageKind kind, EFacturaInvoice invoice, string? pfaCui)
    {
        if (kind == EFacturaMessageKind.Sent)
        {
            return true;
        }

        string cui = Digits(pfaCui);
        return kind is EFacturaMessageKind.Received or EFacturaMessageKind.Other &&
            cui.Length > 0 &&
            (invoice.SupplierIds ?? [invoice.SupplierCif ?? string.Empty]).Any(id => Digits(id) == cui);
    }

    private static EFacturaOrigin OriginOf(EFacturaInvoice invoice)
    {
        IReadOnlyList<string> comments = invoice.Comments ?? [];
        if (comments.Any(c => c.Contains(OwnMarker, StringComparison.OrdinalIgnoreCase)))
        {
            return EFacturaOrigin.Ridelance;
        }

        if (comments.Any(c => c.Contains("generata cu oblio", StringComparison.OrdinalIgnoreCase)))
        {
            return EFacturaOrigin.Oblio;
        }

        bool fonoa = invoice.DeclaresCcts &&
            invoice.Number is { Length: > 0 } number && number.All(char.IsAsciiDigit) &&
            (invoice.UnitCodes ?? []) is { Count: > 0 } units && units.All(unit => unit == "E48");
        return fonoa ? EFacturaOrigin.Fonoa : EFacturaOrigin.Unknown;
    }

    private static RidePlatform? NotedPlatform(EFacturaInvoice invoice)
    {
        Match? match = (invoice.Notes ?? []).Select(note => PlatformNote().Match(note)).FirstOrDefault(m => m.Success);
        if (match is null)
        {
            return null;
        }

        return string.Equals(match.Groups[1].Value, "Uber", StringComparison.OrdinalIgnoreCase) ? RidePlatform.Uber : RidePlatform.Bolt;
    }

    private static RidePlatform? BuyerPlatform(EFacturaInvoice invoice)
    {
        string name = invoice.CustomerName ?? string.Empty;
        if (Digits(invoice.CustomerCif) == "42717800" || name.StartsWith("BOLT OPERATIONS", StringComparison.OrdinalIgnoreCase))
        {
            return RidePlatform.Bolt;
        }

        return UberBuyer().IsMatch(name) ? RidePlatform.Uber : null;
    }

    private static bool HasItem(EFacturaInvoice invoice, Regex pattern) =>
        (invoice.ItemNames ?? []).Any(name => pattern.IsMatch(Plain(name)));

    private static bool IsAnonymousBuyer(string? id) =>
        string.IsNullOrWhiteSpace(id) || id.Trim().All(c => c is '0' or '-');

    internal static string Digits(string? value) => new([.. (value ?? string.Empty).Where(char.IsAsciiDigit)]);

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

    /// <summary>Articolele scrise de Fonoa și de Oblio la curse.</summary>
    [GeneratedRegex(@"tarif(ul)? de c\w*l\w*torie|tariful pentru servicii de transport", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex RideItem();

    /// <summary>Alte formulări, acceptate doar dacă programul nu e cunoscut și cumpărătorul e un pasager.</summary>
    [GeneratedRegex(@"\bcursa\b|\bcurse\b|\bride\b|\btrip\b|\buber\b|\bbolt\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex LooseRideItem();

    [GeneratedRegex(@"^\s*Factura (Bolt|Uber)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PlatformNote();

    [GeneratedRegex(@"^UBER (B\.?\s?V\b|SYSTEMS|PORTIER)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UberBuyer();
}
