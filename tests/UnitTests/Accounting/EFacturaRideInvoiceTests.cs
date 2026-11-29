using System.Text;
using Application.Accounting.Anaf;
using Domain.Accounting;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>
/// Facturile curselor emise de Fonoa în numele PFA-ului: totalul real (nu „de plată”, care e 0 la
/// cursele plătite în aplicație) și recunoașterea lor, pentru „Facturi curse”.
/// </summary>
public sealed class EFacturaRideInvoiceTests
{
    /// <summary>Forma facturii Fonoa din SPV: pasager fără identificator, 29,90 lei deja plătiți.</summary>
    internal const string RideInvoice = """
        <?xml version="1.0" encoding="UTF-8"?>
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                 xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                 xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
          <cbc:ID>45</cbc:ID>
          <cbc:IssueDate>2026-11-28</cbc:IssueDate>
          <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
          <cbc:DocumentCurrencyCode>RON</cbc:DocumentCurrencyCode>
          <cac:AccountingSupplierParty><cac:Party>
            <cac:PartyLegalEntity><cbc:RegistrationName>DIAMANTIS D KONSTANTINOS PFA</cbc:RegistrationName><cbc:CompanyID>52031387</cbc:CompanyID></cac:PartyLegalEntity>
          </cac:Party></cac:AccountingSupplierParty>
          <cac:AccountingCustomerParty><cac:Party>
            <cac:PartyLegalEntity><cbc:RegistrationName>Tala Marae</cbc:RegistrationName><cbc:CompanyID>0000000000000</cbc:CompanyID></cac:PartyLegalEntity>
          </cac:Party></cac:AccountingCustomerParty>
          <cac:TaxTotal><cbc:TaxAmount currencyID="RON">0.00</cbc:TaxAmount></cac:TaxTotal>
          <cac:LegalMonetaryTotal>
            <cbc:LineExtensionAmount currencyID="RON">29.90</cbc:LineExtensionAmount>
            <cbc:TaxExclusiveAmount currencyID="RON">29.90</cbc:TaxExclusiveAmount>
            <cbc:TaxInclusiveAmount currencyID="RON">29.90</cbc:TaxInclusiveAmount>
            <cbc:PrepaidAmount currencyID="RON">29.90</cbc:PrepaidAmount>
            <cbc:PayableAmount currencyID="RON">0.00</cbc:PayableAmount>
          </cac:LegalMonetaryTotal>
          <cac:InvoiceLine>
            <cbc:ID>1</cbc:ID>
            <cbc:InvoicedQuantity unitCode="E48">1.00</cbc:InvoicedQuantity>
            <cbc:LineExtensionAmount currencyID="RON">29.90</cbc:LineExtensionAmount>
            <cac:Item><cbc:Description>Tarif de călătorie</cbc:Description><cbc:Name>Tarif de călătorie</cbc:Name></cac:Item>
            <cac:Price><cbc:PriceAmount currencyID="RON">29.90</cbc:PriceAmount></cac:Price>
          </cac:InvoiceLine>
        </Invoice>
        """;

    private static EFacturaInvoice Read(string xml) => EFacturaXml.Read(Encoding.UTF8.GetBytes(xml))!;

    [Fact]
    public void The_total_is_the_invoice_total_not_what_is_left_to_pay()
    {
        EFacturaInvoice invoice = Read(RideInvoice);

        invoice.Total.ShouldBe(29.90m);
        invoice.Prepaid.ShouldBe(29.90m);
        invoice.ItemNames!.ShouldContain("Tarif de călătorie");
    }

    [Fact]
    public void A_sent_fonoa_invoice_is_a_ride_invoice()
    {
        EFacturaRides.IsRide(EFacturaMessageKind.Sent, Read(RideInvoice)).ShouldBeTrue();
    }

    [Fact]
    public void A_received_invoice_is_never_a_ride_invoice()
    {
        EFacturaRides.IsRide(EFacturaMessageKind.Received, Read(RideInvoice)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Tarif de cltorie")]
    [InlineData("Tarif de calatorie")]
    [InlineData("Cursă Uber")]
    [InlineData("Trip fare")]
    public void The_ride_line_is_recognised_even_without_diacritics(string item)
    {
        string xml = RideInvoice
            .Replace("Tarif de călătorie", item, StringComparison.Ordinal)
            .Replace("0000000000000", "RO12345674", StringComparison.Ordinal);

        EFacturaRides.IsRide(EFacturaMessageKind.Sent, Read(xml)).ShouldBeTrue();
    }

    /// <summary>O factură emisă unei firme, pentru altceva decât o cursă, rămâne în e-Factura.</summary>
    [Fact]
    public void An_invoice_to_a_company_for_something_else_stays_in_efactura()
    {
        string xml = RideInvoice
            .Replace("Tarif de călătorie", "Servicii de consultanță", StringComparison.Ordinal)
            .Replace("0000000000000", "RO12345674", StringComparison.Ordinal);

        EFacturaRides.IsRide(EFacturaMessageKind.Sent, Read(xml)).ShouldBeFalse();
    }
}
