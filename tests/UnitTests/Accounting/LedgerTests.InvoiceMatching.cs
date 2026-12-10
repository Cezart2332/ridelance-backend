using Application.Accounting.Ledger;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Plan registre, faza 2: plățile din bancă se leagă singure de facturile e-Factura, după furnizor și sumă.</summary>
public sealed partial class LedgerTests
{
    [Fact]
    public async Task Payment_matches_the_invoice_by_the_payee_iban()
    {
        EFacturaMessage invoice = Invoice("F-10", "Alfa Distributie SRL", null, 450m, new DateOnly(2026, 10, 1));
        invoice.PayeeIbans = "RO49AAAA1B31007593840000";
        await _db.SaveChangesAsync();
        Transaction(-450m, null, "OP 77", new DateOnly(2026, 10, 5), iban: "RO49 AAAA 1B31 0075 9384 0000");

        await Import();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        (payment.EFacturaMessageId, payment.ReconciliationStatus).ShouldBe(((Guid?)invoice.Id, ReconciliationStatus.Matched));
        (await _db.EFacturaMessages.SingleAsync()).PaymentStatus.ShouldBe(InvoicePaymentStatus.Paid);
    }

    [Fact]
    public async Task Payment_matches_the_invoice_by_the_supplier_cui_in_the_details()
    {
        EFacturaMessage invoice = Invoice("F-11", "Beta Consult SRL", "RO11223344", 820m, new DateOnly(2026, 10, 1));
        Transaction(-820m, "PLATA ONLINE", "Plata CUI 11223344", new DateOnly(2026, 10, 6));

        await Import();

        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBe(invoice.Id);
    }

    [Fact]
    public async Task Payment_matches_the_invoice_by_the_supplier_name()
    {
        EFacturaMessage invoice = Invoice("F-12", "Service Auto SRL", null, 1200m, new DateOnly(2026, 10, 1));
        Transaction(-1200m, "SERVICE AUTO SRL", "Plata", new DateOnly(2026, 10, 7));

        await Import();

        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBe(invoice.Id);
    }

    /// <summary>600 = 300 + 300, fără numărul facturii în detalii: fiecare tranșă la data ei, legată de aceeași factură.</summary>
    [Fact]
    public async Task Installments_to_the_same_supplier_cover_the_invoice()
    {
        EFacturaMessage invoice = Invoice("F-13", "Service Auto SRL", "RO11223344", 600m, new DateOnly(2026, 10, 1));
        Transaction(-300m, "SERVICE AUTO SRL", "Rata 1", new DateOnly(2026, 10, 3));
        Transaction(-300m, "SERVICE AUTO SRL", "Rata 2", new DateOnly(2026, 10, 10));

        await Import();

        List<LedgerEntry> payments = await _db.LedgerEntries.OrderBy(e => e.Date).ToListAsync();
        payments.Select(p => (p.Date, p.EFacturaMessageId, p.ReconciliationStatus)).ShouldBe(
        [
            (new DateOnly(2026, 10, 3), (Guid?)invoice.Id, ReconciliationStatus.Partial),
            (new DateOnly(2026, 10, 10), (Guid?)invoice.Id, ReconciliationStatus.Matched),
        ]);
        EFacturaMessage paid = await _db.EFacturaMessages.SingleAsync();
        (paid.PaidAmount, paid.PaymentStatus).ShouldBe((600m, InvoicePaymentStatus.Paid));
    }

    /// <summary>Două facturi de 715 lei la același furnizor: nu se ghicește, plata rămâne de ales.</summary>
    [Fact]
    public async Task Two_possible_invoices_become_a_question_not_a_match()
    {
        Invoice("OR-1", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 9, 5));
        Invoice("OR-2", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 10, 5));
        Transaction(-715m, "ORANGE ROMANIA SA", "Plata factura", new DateOnly(2026, 10, 12));

        IReadOnlyList<LedgerImportResult> results = await Import();

        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBeNull();
        results.SelectMany(r => r.Notes).ShouldHaveSingleItem().ShouldContain("2 facturi posibile");
    }

    /// <summary>Plata sosită înaintea facturii se leagă la importul de după factură: aceeași legătură.</summary>
    [Fact]
    public async Task The_link_is_the_same_whether_the_invoice_or_the_payment_comes_first()
    {
        Transaction(-450m, "ALFA DISTRIBUTIE SRL", "OP", new DateOnly(2026, 10, 5));
        await Import();
        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBeNull();

        EFacturaMessage invoice = Invoice("F-14", "Alfa Distributie SRL", null, 450m, new DateOnly(2026, 10, 1));
        IReadOnlyList<LedgerImportResult> results = await Import();
        IReadOnlyList<LedgerImportResult> again = await Import();

        results.Single(r => r.Source == LedgerSource.EFactura).Updated.ShouldBe(1);
        again.Sum(r => r.Created + r.Updated).ShouldBe(0);
        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBe(invoice.Id);
    }

    /// <summary>Facturile emise pentru curse nu se sincronizează cu registrele: nici încasare, nici legătură.</summary>
    [Fact]
    public async Task Ride_invoices_never_reach_the_registers()
    {
        EFacturaMessage sent = Invoice("RLN-1", "Ion Popescu PFA", "12345674", 29.90m, new DateOnly(2026, 10, 1));
        (sent.Kind, sent.IsRideInvoice) = (EFacturaMessageKind.Sent, true);
        EFacturaMessage received = Invoice("FON-1", "Fonoa", null, 45m, new DateOnly(2026, 10, 1));
        received.IsRideInvoice = true;
        await _db.SaveChangesAsync();
        Transaction(-45m, "FONOA", "Plata", new DateOnly(2026, 10, 3));

        await Import();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        payment.EFacturaMessageId.ShouldBeNull();
        (await _db.EFacturaMessages.AllAsync(m => m.PaymentStatus == InvoicePaymentStatus.Unpaid)).ShouldBeTrue();
    }
}
