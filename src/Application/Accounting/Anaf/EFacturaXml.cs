using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace Application.Accounting.Anaf;

/// <summary>Ce citim din factura e-Factura (UBL 2.1 / CIUS-RO).</summary>
internal sealed record EFacturaInvoice(
    bool CreditNote,
    string? Number,
    DateOnly? IssueDate,
    string? SupplierName,
    string? SupplierCif,
    string? CustomerName,
    string? CustomerCif,
    string? Currency,
    decimal? Total,
    decimal? Vat,
    decimal? Prepaid = null,
    IReadOnlyList<string>? ItemNames = null)
{
    /// <summary>Toți identificatorii furnizorului (fiscal, juridic, cod special de TVA).</summary>
    public IReadOnlyList<string>? SupplierIds { get; init; }

    /// <summary>Comentariile și notele din XML: după ele recunoaștem programul care l-a generat.</summary>
    public IReadOnlyList<string>? Comments { get; init; }

    public IReadOnlyList<string>? Notes { get; init; }
    public IReadOnlyList<string>? UnitCodes { get; init; }

    /// <summary>Conturile în care se plătește factura (<c>PaymentMeans/PayeeFinancialAccount</c>), fără spații.</summary>
    public IReadOnlyList<string>? PayeeIbans { get; init; }

    /// <summary>Rădăcina declară spațiul de nume <c>ccts</c>, ca la Fonoa.</summary>
    public bool DeclaresCcts { get; init; }
}

/// <summary>
/// Arhiva descărcată din e-Factura: factura (<c>{id_incarcare}.xml</c>) și semnătura Ministerului
/// Finanțelor (<c>semnatura_….xml</c>). La mesajele de eroare, XML-ul e lista erorilor, nu o factură.
/// </summary>
internal static class EFacturaXml
{
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>XML-ul principal din arhivă (nu semnătura); <c>null</c> dacă arhiva nu are unul.</summary>
    public static byte[]? MainXml(byte[] zip)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(e =>
                e.Name.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) &&
                !e.Name.StartsWith("semnatura", StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return null;
            }

            using Stream stream = entry.Open();
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            return buffer.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>Datele facturii; <c>null</c> dacă XML-ul nu e o factură sau o notă de credit UBL.</summary>
    public static EFacturaInvoice? Read(byte[] xml)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        XElement? root = document.Root;
        if (root is null || root.Name.LocalName is not ("Invoice" or "CreditNote"))
        {
            return null;
        }

        string? currency = Value(root.Element(Cbc + "DocumentCurrencyCode"));
        XElement? supplier = root.Element(Cac + "AccountingSupplierParty")?.Element(Cac + "Party");
        XElement? customer = root.Element(Cac + "AccountingCustomerParty")?.Element(Cac + "Party");
        XElement? totals = root.Element(Cac + "LegalMonetaryTotal");
        XElement? vat = root.Elements(Cac + "TaxTotal")
            .Select(total => total.Element(Cbc + "TaxAmount"))
            .FirstOrDefault(amount => amount is not null && (currency is null || (string?)amount.Attribute("currencyID") == currency));

        List<XElement> lines = [.. root.Elements().Where(line => line.Name.LocalName is "InvoiceLine" or "CreditNoteLine")];

        // Numele și descrierile articolelor: după ele recunoaștem factura unei curse.
        List<string> items = [.. lines
            .SelectMany(line => new[]
            {
                Value(line.Element(Cac + "Item")?.Element(Cbc + "Name")),
                Value(line.Element(Cac + "Item")?.Element(Cbc + "Description")),
            })
            .OfType<string>()];

        return new EFacturaInvoice(
            root.Name.LocalName == "CreditNote",
            Value(root.Element(Cbc + "ID")),
            DateOnly.TryParseExact(Value(root.Element(Cbc + "IssueDate")), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly issued) ? issued : null,
            PartyName(supplier),
            PartyCif(supplier),
            PartyName(customer),
            PartyCif(customer),
            currency,
            // Totalul facturii, cu TVA. „De plată” (PayableAmount) e totalul minus ce s-a plătit deja:
            // la facturile curselor, plătite de pasager în aplicație, e 0.
            Amount(totals?.Element(Cbc + "TaxInclusiveAmount")) ?? Amount(totals?.Element(Cbc + "PayableAmount")),
            Amount(vat),
            Amount(totals?.Element(Cbc + "PrepaidAmount")),
            items)
        {
            SupplierIds = PartyIds(supplier),
            PayeeIbans = [.. root.Elements(Cac + "PaymentMeans")
                .Select(means => Value(means.Element(Cac + "PayeeFinancialAccount")?.Element(Cbc + "ID")))
                .OfType<string>()
                .Select(Iban)
                .Where(iban => iban.Length >= 15)
                .Distinct(StringComparer.Ordinal)],
            Comments = [.. document.DescendantNodes().OfType<XComment>().Select(comment => comment.Value.Trim())],
            Notes = [.. root.Elements(Cbc + "Note").Select(Value).OfType<string>()],
            UnitCodes = [.. lines
                .SelectMany(line => line.Elements())
                .Where(element => element.Name.LocalName is "InvoicedQuantity" or "CreditedQuantity")
                .Select(quantity => (string?)quantity.Attribute("unitCode"))
                .OfType<string>()],
            DeclaresCcts = root.Attributes().Any(attribute => attribute.IsNamespaceDeclaration && attribute.Name.LocalName == "ccts"),
        };
    }

    private static List<string> PartyIds(XElement? party) =>
    [
        .. new[]
        {
            Value(party?.Element(Cac + "PartyTaxScheme")?.Element(Cbc + "CompanyID")),
            Value(party?.Element(Cac + "PartyLegalEntity")?.Element(Cbc + "CompanyID")),
            Value(party?.Element(Cac + "PartyIdentification")?.Element(Cbc + "ID")),
        }.OfType<string>(),
    ];

    private static string? PartyName(XElement? party) =>
        Value(party?.Element(Cac + "PartyLegalEntity")?.Element(Cbc + "RegistrationName"))
        ?? Value(party?.Element(Cac + "PartyName")?.Element(Cbc + "Name"));

    private static string? PartyCif(XElement? party) =>
        Value(party?.Element(Cac + "PartyTaxScheme")?.Element(Cbc + "CompanyID"))
        ?? Value(party?.Element(Cac + "PartyLegalEntity")?.Element(Cbc + "CompanyID"))
        ?? Value(party?.Element(Cac + "PartyIdentification")?.Element(Cbc + "ID"));

    /// <summary>IBAN-ul fără spații, cu majuscule.</summary>
    internal static string Iban(string value) => new([.. value.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    private static string? Value(XElement? element) =>
        string.IsNullOrWhiteSpace(element?.Value) ? null : element.Value.Trim();

    private static decimal? Amount(XElement? element) =>
        decimal.TryParse(element?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) ? value : null;
}
