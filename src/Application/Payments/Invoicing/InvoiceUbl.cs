using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Domain.Payments;

namespace Application.Payments.Invoicing;

/// <summary>
/// XML-ul e-Factura (UBL 2.1, CIUS-RO 1.0.1) al unei facturi RIDElance.
/// </summary>
/// <remarks>
/// Firma nu e înregistrată în scopuri de TVA: categoria <c>O</c> (<c>VATEX-EU-O</c>), fără cotă și
/// fără cod de TVA la nicio parte. Plata cu cardul e făcută înainte de emitere, deci „de plată” e 0.
/// Clientul fără CUI e persoană fizică: identificatorul e 13 de zero, iar factura pleacă pe ruta B2C.
/// </remarks>
public static class InvoiceUbl
{
    public const string AnonymousBuyer = "0000000000000";

    private static readonly XNamespace Ubl = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <param name="invoice">Factura; trebuie să aibă număr, dată și adresă completă.</param>
    /// <param name="original">Factura stornată, la un storno.</param>
    public static string Build(RidelanceInvoiceOptions seller, IssuedInvoice invoice, IssuedInvoice? original = null)
    {
        ArgumentNullException.ThrowIfNull(seller);
        ArgumentNullException.ThrowIfNull(invoice);

        InvoiceAddress buyerAddress = InvoiceAddress.Create(invoice.ClientAddress, invoice.ClientCity, invoice.ClientCounty)
            ?? throw new InvalidOperationException("Factura nu are adresa clientului.");
        InvoiceAddress sellerAddress = InvoiceAddress.Create(seller.Street, seller.City, seller.County)
            ?? throw new InvalidOperationException("Adresa firmei din configurare e incompletă.");
        DateOnly issued = invoice.IssueDate ?? throw new InvalidOperationException("Factura nu are dată.");

        string total = Money(invoice.AmountBani);
        string unit = Money(Math.Abs(invoice.AmountBani));
        string quantity = invoice.AmountBani < 0 ? "-1" : "1";

        var root = new XElement(
            Ubl + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XElement(Cbc + "UBLVersionID", "2.1"),
            new XElement(Cbc + "CustomizationID", "urn:cen.eu:en16931:2017#compliant#urn:efactura.mfinante.ro:CIUS-RO:1.0.1"),
            new XElement(Cbc + "ID", InvoiceNumber(invoice)),
            new XElement(Cbc + "IssueDate", Date(issued)),
            new XElement(Cbc + "DueDate", Date(issued)),
            new XElement(Cbc + "InvoiceTypeCode", "380"),
            new XElement(Cbc + "DocumentCurrencyCode", invoice.Currency));

        if (original is not null)
        {
            root.Add(new XElement(
                Cac + "BillingReference",
                new XElement(
                    Cac + "InvoiceDocumentReference",
                    new XElement(Cbc + "ID", InvoiceNumber(original)),
                    original.IssueDate is { } originalDate ? new XElement(Cbc + "IssueDate", Date(originalDate)) : null)));
        }

        root.Add(
            new XElement(
                Cac + "AccountingSupplierParty",
                new XElement(
                    Cac + "Party",
                    Address(sellerAddress, seller.PostalCode),
                    // Neplătitor: CUI-ul fără „RO” și schema goală, nu „VAT”.
                    new XElement(Cac + "PartyTaxScheme", new XElement(Cbc + "CompanyID", seller.Cui), new XElement(Cac + "TaxScheme")),
                    LegalEntity(seller.CompanyName, seller.RegCom))),
            new XElement(
                Cac + "AccountingCustomerParty",
                new XElement(
                    Cac + "Party",
                    Address(buyerAddress, null),
                    LegalEntity(invoice.ClientName, invoice.ClientCif ?? AnonymousBuyer))),
            // 48 = card bancar.
            new XElement(Cac + "PaymentMeans", new XElement(Cbc + "PaymentMeansCode", "48")),
            new XElement(
                Cac + "TaxTotal",
                Amount("TaxAmount", "0.00", invoice.Currency),
                new XElement(
                    Cac + "TaxSubtotal",
                    Amount("TaxableAmount", total, invoice.Currency),
                    Amount("TaxAmount", "0.00", invoice.Currency),
                    new XElement(
                        Cac + "TaxCategory",
                        new XElement(Cbc + "ID", "O"),
                        new XElement(Cbc + "TaxExemptionReasonCode", "VATEX-EU-O"),
                        new XElement(Cbc + "TaxExemptionReason", "Furnizor neînregistrat în scopuri de TVA"),
                        VatScheme()))),
            new XElement(
                Cac + "LegalMonetaryTotal",
                Amount("LineExtensionAmount", total, invoice.Currency),
                Amount("TaxExclusiveAmount", total, invoice.Currency),
                Amount("TaxInclusiveAmount", total, invoice.Currency),
                Amount("PrepaidAmount", total, invoice.Currency),
                Amount("PayableAmount", "0.00", invoice.Currency)),
            new XElement(
                Cac + "InvoiceLine",
                new XElement(Cbc + "ID", "1"),
                // C62 = bucată.
                new XElement(Cbc + "InvoicedQuantity", new XAttribute("unitCode", "C62"), quantity),
                Amount("LineExtensionAmount", total, invoice.Currency),
                new XElement(
                    Cac + "Item",
                    new XElement(Cbc + "Name", Cut(invoice.Description, 100)),
                    new XElement(Cac + "ClassifiedTaxCategory", new XElement(Cbc + "ID", "O"), VatScheme())),
                new XElement(Cac + "Price", Amount("PriceAmount", unit, invoice.Currency))));

        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = true }))
        {
            new XDocument(root).Save(writer);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    public static string InvoiceNumber(IssuedInvoice invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        return $"{invoice.SeriesName}{invoice.Number}";
    }

    private static XElement Address(InvoiceAddress address, string? postalCode) =>
        new(
            Cac + "PostalAddress",
            new XElement(Cbc + "StreetName", Cut(address.Street, 150)),
            new XElement(Cbc + "CityName", Cut(address.City, 50)),
            string.IsNullOrWhiteSpace(postalCode) ? null : new XElement(Cbc + "PostalZone", postalCode),
            new XElement(Cbc + "CountrySubentity", address.CountyCode),
            new XElement(Cac + "Country", new XElement(Cbc + "IdentificationCode", "RO")));

    private static XElement LegalEntity(string name, string id) =>
        new(
            Cac + "PartyLegalEntity",
            new XElement(Cbc + "RegistrationName", Cut(name, 200)),
            new XElement(Cbc + "CompanyID", id));

    private static XElement VatScheme() => new(Cac + "TaxScheme", new XElement(Cbc + "ID", "VAT"));

    private static XElement Amount(string name, string value, string currency) =>
        new(Cbc + name, new XAttribute("currencyID", currency), value);

    private static string Money(long bani) => (bani / 100m).ToString("0.00", CultureInfo.InvariantCulture);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string Cut(string value, int length)
    {
        string trimmed = value.Trim();
        return trimmed.Length <= length ? trimmed : trimmed[..length];
    }
}
