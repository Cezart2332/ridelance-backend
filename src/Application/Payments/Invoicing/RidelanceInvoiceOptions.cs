namespace Application.Payments.Invoicing;

/// <summary>
/// Facturarea proprie a RIDElance (secțiunea <c>RidelanceInvoicing</c>). Pornită mereu, pe seria RLN,
/// cu trimitere automată în SPV. Prin Oblio nu se mai emite.
/// </summary>
public sealed class RidelanceInvoiceOptions
{
    public const string SectionName = "RidelanceInvoicing";

    public const string DefaultSeries = "RLN";

    private readonly string _series = DefaultSeries;

    /// <summary>Seria noastră, RLN dacă nu e dată alta. Alta decât cea din Oblio: numerele nu se suprapun.</summary>
    public string Series
    {
        get => _series;
        init => _series = string.IsNullOrWhiteSpace(value) ? DefaultSeries : value.Trim();
    }

    /// <summary>Primul număr din serie.</summary>
    public int FirstNumber { get; init; } = 1;

    /// <summary>
    /// Doar trimitere de mână din admin. Cheia veche <c>SendToSpv</c> nu se mai citește, ca un
    /// <c>false</c> rămas într-un .env vechi să nu oprească trimiterea.
    /// </summary>
    public bool ManualSpv { get; init; }

    /// <summary>Trimite singur în SPV: pornit mereu, în afară de <see cref="ManualSpv"/>.</summary>
    public bool SendToSpv => !ManualSpv;

    /// <summary>
    /// De când prindem din urmă plățile rămase fără factură. Gol: nu se caută. Plățile de dinainte
    /// sunt ale Oblio.
    /// </summary>
    public DateOnly? StartDate { get; init; }

    public string CompanyName { get; init; } = "RENTEAZA MOBILITY SOLUTIONS SRL";
    public string Cui { get; init; } = "51787316";
    public string RegCom { get; init; } = "J2025034182001";
    public string Street { get; init; } = "Str. Doina nr. 28, Sat Islaz";
    public string City { get; init; } = "Brănești";
    public string County { get; init; } = "Ilfov";
    public string PostalCode { get; init; } = "077031";
    public string Email { get; init; } = "contact@ridelance.ro";
    public string Website { get; init; } = "www.ridelance.ro";

    /// <summary>Facturăm mereu: seria are întotdeauna o valoare.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(Series);
}
