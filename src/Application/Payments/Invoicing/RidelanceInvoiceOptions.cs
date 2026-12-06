namespace Application.Payments.Invoicing;

/// <summary>
/// Facturarea proprie a RIDElance (secțiunea <c>RidelanceInvoicing</c>). Seria e RLN; fără serie nu
/// se emite nicio factură. Prin Oblio nu se mai emite.
/// </summary>
public sealed class RidelanceInvoiceOptions
{
    public const string SectionName = "RidelanceInvoicing";

    /// <summary>Seria noastră. Trebuie să fie alta decât cea din Oblio: numerele nu se pot suprapune.</summary>
    public string Series { get; init; } = string.Empty;

    /// <summary>Primul număr din serie.</summary>
    public int FirstNumber { get; init; } = 1;

    /// <summary>
    /// Trimite singur în SPV. Oprit, facturile se emit și se trimit pe email, iar în SPV pleacă doar
    /// cele trimise de mână din admin.
    /// </summary>
    public bool SendToSpv { get; init; }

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

    /// <summary>Seria e setată, deci facturăm.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(Series);
}
