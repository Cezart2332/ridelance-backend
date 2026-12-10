using System.IO.Compression;
using System.Text;
using Application.Accounting.Anaf;
using Domain.Accounting;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>
/// Facturile curselor emise de Fonoa și, înainte, de Oblio: totalul real (nu „de plată”, care e 0 la
/// cursele plătite în aplicație) și recunoașterea lor, pentru „Facturi curse”. XML-urile au forma celor
/// reale din SPV, cu datele schimbate.
/// </summary>
public sealed class EFacturaRideInvoiceTests
{
    private const string Cui = "12345674";
    private const string Anonymous = "0000000000000";

    /// <summary>Forma facturii Fonoa din SPV: pasager fără identificator, 29,90 lei deja plătiți.</summary>
    internal const string RideInvoice = """
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2" xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2" xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2" xmlns:ccts="urn:un:unece:uncefact:documentation:2" xmlns:ext="urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2">
          <cbc:UBLVersionID>2.1</cbc:UBLVersionID>
          <cbc:ID>45</cbc:ID>
          <cbc:IssueDate>2026-11-28</cbc:IssueDate>
          <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
          <cbc:TaxPointDate>2026-11-28</cbc:TaxPointDate>
          <cbc:DocumentCurrencyCode>RON</cbc:DocumentCurrencyCode>
          <cac:AccountingSupplierParty><cac:Party>
            <cac:PartyIdentification><cbc:ID>12345674</cbc:ID></cac:PartyIdentification>
            <cac:PartyTaxScheme><cbc:CompanyID>12345674</cbc:CompanyID><cac:TaxScheme></cac:TaxScheme></cac:PartyTaxScheme>
            <cac:PartyLegalEntity><cbc:RegistrationName>POPESCU ION PFA</cbc:RegistrationName></cac:PartyLegalEntity>
          </cac:Party></cac:AccountingSupplierParty>
          <cac:AccountingCustomerParty><cac:Party>
            <cac:PartyLegalEntity><cbc:RegistrationName>Ana Pasager</cbc:RegistrationName><cbc:CompanyID>0000000000000</cbc:CompanyID></cac:PartyLegalEntity>
          </cac:Party></cac:AccountingCustomerParty>
          <cac:PaymentMeans><cbc:PaymentMeansCode>31</cbc:PaymentMeansCode></cac:PaymentMeans>
          <cac:TaxTotal><cbc:TaxAmount currencyID="RON">0.00</cbc:TaxAmount></cac:TaxTotal>
          <cac:LegalMonetaryTotal>
            <cbc:LineExtensionAmount currencyID="RON">35.10</cbc:LineExtensionAmount>
            <cbc:TaxExclusiveAmount currencyID="RON">29.90</cbc:TaxExclusiveAmount>
            <cbc:TaxInclusiveAmount currencyID="RON">29.90</cbc:TaxInclusiveAmount>
            <cbc:AllowanceTotalAmount currencyID="RON">5.20</cbc:AllowanceTotalAmount>
            <cbc:PrepaidAmount currencyID="RON">29.90</cbc:PrepaidAmount>
            <cbc:PayableAmount currencyID="RON">0.00</cbc:PayableAmount>
          </cac:LegalMonetaryTotal>
          <cac:InvoiceLine>
            <cbc:ID>1</cbc:ID>
            <cbc:InvoicedQuantity unitCode="E48">1.00</cbc:InvoicedQuantity>
            <cbc:LineExtensionAmount currencyID="RON">35.10</cbc:LineExtensionAmount>
            <cac:Item><cbc:Description>Tarif de călătorie</cbc:Description><cbc:Name>Tarif de călătorie</cbc:Name></cac:Item>
            <cac:Price><cbc:PriceAmount currencyID="RON">35.10</cbc:PriceAmount></cac:Price>
          </cac:InvoiceLine>
        </Invoice>
        """;

    /// <summary>Forma facturii Oblio din Bolt, către pasager.</summary>
    private const string OblioInvoice = """
        <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2" xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2" xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2">
        <!--generata cu oblio-->
        <cbc:ID>3959739-RO11260002</cbc:ID>
        <cbc:IssueDate>2026-11-24</cbc:IssueDate>
        <cbc:DueDate>2026-11-24</cbc:DueDate>
        <cbc:Note>Factura Bolt : 3959739-RO1126 2</cbc:Note>
        <cbc:DocumentCurrencyCode>RON</cbc:DocumentCurrencyCode>
        <cac:AccountingSupplierParty><cac:Party>
          <cac:PartyIdentification><cbc:ID>12345674</cbc:ID></cac:PartyIdentification>
          <cac:PartyTaxScheme><cbc:CompanyID>12345674</cbc:CompanyID><cac:TaxScheme/></cac:PartyTaxScheme>
          <cac:PartyLegalEntity><cbc:RegistrationName>POPESCU ION PFA</cbc:RegistrationName><cbc:CompanyID>F2025000000008</cbc:CompanyID></cac:PartyLegalEntity>
        </cac:Party></cac:AccountingSupplierParty>
        <cac:AccountingCustomerParty><cac:Party>
          <cac:PartyIdentification><cbc:ID>0000000000000</cbc:ID></cac:PartyIdentification>
          <cac:PartyLegalEntity><cbc:RegistrationName>Ana P</cbc:RegistrationName><cbc:CompanyID>0000000000000</cbc:CompanyID></cac:PartyLegalEntity>
        </cac:Party></cac:AccountingCustomerParty>
        <cac:TaxTotal><cbc:TaxAmount currencyID="RON">0.00</cbc:TaxAmount></cac:TaxTotal>
        <cac:LegalMonetaryTotal>
          <cbc:TaxInclusiveAmount currencyID="RON">109.90</cbc:TaxInclusiveAmount>
          <cbc:PrepaidAmount currencyID="RON">109.90</cbc:PrepaidAmount>
          <cbc:PayableAmount currencyID="RON">0.00</cbc:PayableAmount>
        </cac:LegalMonetaryTotal>
        <cac:InvoiceLine>
          <cbc:ID>1</cbc:ID>
          <cbc:InvoicedQuantity unitCode="H87">1.0000</cbc:InvoicedQuantity>
          <cac:Item><cbc:Name>Tariful pentru servicii de transport</cbc:Name></cac:Item>
        </cac:InvoiceLine>
        </Invoice>
        """;

    private static EFacturaInvoice Read(string xml) => EFacturaXml.Read(Encoding.UTF8.GetBytes(xml))!;

    private static EFacturaClassification Classify(string xml, EFacturaMessageKind kind = EFacturaMessageKind.Sent, string cui = Cui) =>
        EFacturaRides.Classify(kind, Read(xml), cui);

    private static string To(string xml, string name, string cif) => xml
        .Replace("Ana P<", $"{name}<", StringComparison.Ordinal)
        .Replace("Ana Pasager<", $"{name}<", StringComparison.Ordinal)
        .Replace(Anonymous, cif, StringComparison.Ordinal);

    /// <summary>Conturile din <c>PaymentMeans</c>, fără spații: după ele se leagă plata din bancă de factură.</summary>
    [Fact]
    public void The_payee_ibans_are_read_from_the_payment_means()
    {
        string xml = OblioInvoice.Replace(
            "<cac:TaxTotal>",
            "<cac:PaymentMeans><cbc:PaymentMeansCode>30</cbc:PaymentMeansCode><cac:PayeeFinancialAccount><cbc:ID>ro49 aaaa 1b31 0075 9384 0000</cbc:ID></cac:PayeeFinancialAccount></cac:PaymentMeans>" +
            "<cac:PaymentMeans><cbc:PaymentMeansCode>42</cbc:PaymentMeansCode><cac:PayeeFinancialAccount><cbc:ID>RO49AAAA1B31007593840000</cbc:ID></cac:PayeeFinancialAccount></cac:PaymentMeans>" +
            "<cac:TaxTotal>",
            StringComparison.Ordinal);

        Read(xml).PayeeIbans.ShouldBe(["RO49AAAA1B31007593840000"]);
        Read(OblioInvoice).PayeeIbans.ShouldBeEmpty();
    }

    [Fact]
    public void The_total_is_the_invoice_total_not_what_is_left_to_pay()
    {
        EFacturaInvoice invoice = Read(RideInvoice);

        invoice.Total.ShouldBe(29.90m);
        invoice.Prepaid.ShouldBe(29.90m);
        invoice.ItemNames!.ShouldContain("Tarif de călătorie");
    }

    [Fact]
    public void A_fonoa_invoice_is_a_ride_without_a_known_platform() =>
        Classify(RideInvoice).ShouldBe(new EFacturaClassification(EFacturaOrigin.Fonoa, true, null));

    [Fact]
    public void An_oblio_invoice_to_the_passenger_is_a_bolt_ride() =>
        Classify(OblioInvoice).ShouldBe(new EFacturaClassification(EFacturaOrigin.Oblio, true, RidePlatform.Bolt));

    [Fact]
    public void An_oblio_invoice_to_bolt_itself_is_a_bolt_ride() =>
        Classify(To(OblioInvoice, "BOLT OPERATIONS OU", "RO42717800"))
            .ShouldBe(new EFacturaClassification(EFacturaOrigin.Oblio, true, RidePlatform.Bolt));

    /// <summary>Pasagerul care a cerut factură pe firmă: nota platformei rămâne.</summary>
    [Fact]
    public void An_oblio_ride_to_a_company_is_still_a_ride() =>
        Classify(To(OblioInvoice, "FIRMA SRL", "RO11201891")).IsRide.ShouldBeTrue();

    [Fact]
    public void An_invoice_made_by_hand_in_oblio_stays_in_efactura()
    {
        string xml = OblioInvoice
            .Replace("<cbc:Note>Factura Bolt : 3959739-RO1126 2</cbc:Note>", string.Empty, StringComparison.Ordinal)
            .Replace("Tariful pentru servicii de transport", "Transport persoane București – Ploiești", StringComparison.Ordinal);

        Classify(xml).ShouldBe(new EFacturaClassification(EFacturaOrigin.Oblio, false, null));
        Classify(To(xml, "FIRMA SRL", "RO11201891")).IsRide.ShouldBeFalse();
    }

    /// <summary>ANAF poate da factura altfel decât „trimisă”; contează furnizorul.</summary>
    [Fact]
    public void The_supplier_decides_not_the_anaf_message_type()
    {
        Classify(RideInvoice, EFacturaMessageKind.Received).IsRide.ShouldBeTrue();
        Classify(RideInvoice, EFacturaMessageKind.Received, "11201891").ShouldBe(EFacturaClassification.None);
        Classify(RideInvoice, EFacturaMessageKind.Error).IsRide.ShouldBeFalse();
    }

    [Theory]
    [InlineData("Tarif de cltorie")]
    [InlineData("Tarif de calatorie")]
    public void The_fonoa_line_is_recognised_even_without_diacritics(string item)
    {
        string xml = To(RideInvoice, "FIRMA SRL", "RO11201891").Replace("Tarif de călătorie", item, StringComparison.Ordinal);

        Classify(xml).IsRide.ShouldBeTrue();
    }

    /// <summary>Un alt program: doar către un pasager și doar dacă articolul e al unei curse.</summary>
    [Theory]
    [InlineData("Cursă Uber", true)]
    [InlineData("Transport persoane", false)]
    [InlineData("Servicii de consultanță", false)]
    public void Without_a_known_program_the_item_must_be_a_ride(string item, bool ride)
    {
        string xml = RideInvoice
            .Replace("<cbc:ID>45</cbc:ID>", "<cbc:ID>ABC45</cbc:ID>", StringComparison.Ordinal)
            .Replace("Tarif de călătorie", item, StringComparison.Ordinal);

        Classify(xml).ShouldBe(new EFacturaClassification(EFacturaOrigin.Unknown, ride, null));
        Classify(To(xml, "FIRMA SRL", "RO11201891")).IsRide.ShouldBeFalse();
    }

    [Fact]
    public void An_invoice_issued_from_the_app_is_never_a_ride()
    {
        string xml = OblioInvoice.Replace("generata cu oblio", EFacturaRides.OwnMarker, StringComparison.Ordinal);

        Classify(xml).ShouldBe(new EFacturaClassification(EFacturaOrigin.Ridelance, false, null));
    }

    [Fact]
    public void Invoices_are_found_in_a_zip_of_zips_without_the_signatures()
    {
        byte[] one = AnafEFacturaTests.Zip(RideInvoice);
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (Stream nested = archive.CreateEntry("spv.zip").Open())
            {
                nested.Write(one);
            }

            using Stream plain = archive.CreateEntry("oblio.xml").Open();
            plain.Write(Encoding.UTF8.GetBytes(OblioInvoice));
        }

        EFacturaArchive.Xmls("export.zip", buffer.ToArray()).Count.ShouldBe(2);
        EFacturaArchive.Xmls("stricat.zip", "nu e arhiva"u8.ToArray()).ShouldBeEmpty();
        EFacturaXml.MainXml(EFacturaArchive.Wrap(Encoding.UTF8.GetBytes(OblioInvoice))).ShouldNotBeNull();
    }
}
