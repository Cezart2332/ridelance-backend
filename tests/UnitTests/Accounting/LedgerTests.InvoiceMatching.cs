using Application.Abstractions.Ai;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Application.Accounting.Registers;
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

    /// <summary>
    /// Chiria săptămânală are mereu aceeași sumă: plata din 15.12 merge la factura din 15.12, nu întreabă.
    /// Facturile mai mari ale aceluiași furnizor nu contează cât timp există una cu suma exactă.
    /// </summary>
    [Fact]
    public async Task Payment_of_a_recurring_amount_goes_to_the_invoice_nearest_in_time()
    {
        Invoice("VMS 63270", "Vehicle Management Systems SRL", "RO33445566", 1000m, new DateOnly(2026, 10, 20));
        Invoice("VMS 64062", "Vehicle Management Systems SRL", "RO33445566", 1000m, new DateOnly(2026, 11, 9));
        Invoice("VMS 64731", "Vehicle Management Systems SRL", "RO33445566", 715m, new DateOnly(2026, 11, 30));
        Invoice("VMS 65267", "Vehicle Management Systems SRL", "RO33445566", 715m, new DateOnly(2026, 12, 8));
        EFacturaMessage same = Invoice("VMS 65536", "Vehicle Management Systems SRL", "RO33445566", 715m, new DateOnly(2026, 12, 15));
        Transaction(-715m, "VEHICLE MANAGEMENT SYSTEMS SRL", "Plata", new DateOnly(2026, 12, 15));

        await Import();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        (payment.EFacturaMessageId, payment.ReconciliationStatus).ShouldBe(((Guid?)same.Id, ReconciliationStatus.Matched));
        same.PaymentStatus.ShouldBe(InvoicePaymentStatus.Paid);
    }

    /// <summary>Fiecare plată la factura ei, indiferent câte sunt deschise deodată.</summary>
    [Fact]
    public async Task Weekly_payments_pair_with_the_weekly_invoices()
    {
        EFacturaMessage first = Invoice("V-1", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 1));
        EFacturaMessage second = Invoice("V-2", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 8));
        EFacturaMessage third = Invoice("V-3", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 15));
        foreach (int day in new[] { 2, 8, 16 })
        {
            Transaction(-715m, "VEHICLE MANAGEMENT SYSTEMS SRL", "Plata", new DateOnly(2026, 12, day));
        }

        await Import();

        (await _db.LedgerEntries.OrderBy(e => e.Date).Select(e => e.EFacturaMessageId).ToListAsync()).ShouldBe([first.Id, second.Id, third.Id]);
    }

    /// <summary>Numărul facturii scris în plată bate data.</summary>
    [Fact]
    public async Task The_invoice_number_in_the_details_beats_the_date()
    {
        EFacturaMessage older = Invoice("VMS 64731", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 11, 30));
        Invoice("VMS 65536", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 15));
        Transaction(-715m, "VEHICLE MANAGEMENT SYSTEMS SRL", "Fact VMS 64731", new DateOnly(2026, 12, 15));

        await Import();

        (await _db.LedgerEntries.SingleAsync()).EFacturaMessageId.ShouldBe(older.Id);
    }

    /// <summary>Chiria mașinii, recunoscută din articolul facturii: categorie și deductibilitate auto, fără clic.</summary>
    [Theory]
    [InlineData("100_PERCENT", 715)]
    [InlineData("50_PERCENT", 357.5)]
    public async Task The_rent_on_the_invoice_makes_the_payment_a_deductible_car_rental(string setting, decimal deductible)
    {
        (await _db.PfaAccountingSettings.SingleAsync(s => s.PfaRegistrationId == _pfa)).ValueJson = $"\"{setting}\"";
        EFacturaMessage invoice = Invoice("VMS 65536", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 15));
        invoice.ItemsText = "Prestări servicii închiriere auto fără șofer · Inchiriere autoturism Toyota Corolla conform contract auto";
        await _db.SaveChangesAsync();
        Transaction(-715m, "VEHICLE MANAGEMENT SYSTEMS SRL", "Plata", new DateOnly(2026, 12, 15));

        await Import();

        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();
        (payment.Category, payment.DeductibleAmount, payment.VehicleRelated).ShouldBe(("CAR_RENTAL", (decimal?)deductible, true));
    }

    /// <summary>Facturile legate înainte de citirea articolelor își primesc categoria la următorul import; alegerea omului rămâne.</summary>
    [Fact]
    public async Task Already_linked_payments_get_the_category_later_but_a_human_choice_stays()
    {
        EFacturaMessage rent = Invoice("V-1", "Vehicle Management Systems SRL", null, 715m, new DateOnly(2026, 12, 1));
        EFacturaMessage other = Invoice("A-1", "Alfa Distributie SRL", null, 90m, new DateOnly(2026, 12, 1));
        Transaction(-715m, "VEHICLE MANAGEMENT SYSTEMS SRL", "Plata", new DateOnly(2026, 12, 1));
        Transaction(-90m, "ALFA DISTRIBUTIE SRL", "Plata", new DateOnly(2026, 12, 1));
        await Import();
        LedgerEntry rentPayment = await _db.LedgerEntries.SingleAsync(e => e.EFacturaMessageId == rent.Id);
        LedgerEntry chosen = await _db.LedgerEntries.SingleAsync(e => e.EFacturaMessageId == other.Id);
        rentPayment.Category.ShouldBeNull();
        (await Update(chosen.Id, """{"category":"PHONE"}""", "Abonament")).IsSuccess.ShouldBeTrue();
        rent.ItemsText = other.ItemsText = "Inchiriere autoturism";
        await _db.SaveChangesAsync();

        await Import();

        (rentPayment.Category, chosen.Category).ShouldBe(("CAR_RENTAL", "PHONE"));
        rentPayment.DeductibleAmount.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("Prestari servicii inchiriere auto fara sofer", "CAR_RENTAL")]
    [InlineData("Chirie autoturism, include RCA si CASCO", "CAR_RENTAL")]
    [InlineData("Chirie spatiu birou", null)]
    [InlineData("Motorină EFIX", "FUEL")]
    [InlineData("Servicii contabilitate noiembrie", "ACCOUNTING")]
    [InlineData("Revizie + polita RCA", null)]
    [InlineData("Laptop", null)]
    [InlineData(null, null)]
    public void Invoice_items_name_the_category(string? items, string? category) => InvoiceCategories.Of(items).ShouldBe(category);

    /// <summary>Două facturi de 715 lei din aceeași zi, la același furnizor: nu se ghicește, plata rămâne de ales.</summary>
    [Fact]
    public async Task Two_possible_invoices_become_a_question_not_a_match()
    {
        Invoice("OR-1", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 10, 5));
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

    /// <summary>
    /// Faza 4: plata cu două facturi posibile apare în „De rezolvat” cu întrebarea exactă și facturile de ales;
    /// răspunsul o leagă imediat, iar rândul RJIP deschide factura.
    /// </summary>
    [Fact]
    public async Task The_admin_chooses_the_invoice_and_the_rjip_row_opens_it()
    {
        Invoice("OR-1", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 10, 5));
        EFacturaMessage october = Invoice("OR-2", "Orange Romania SA", "RO9010105", 715m, new DateOnly(2026, 10, 5));
        Transaction(-715m, "ORANGE ROMANIA SA", "Plata factura", new DateOnly(2026, 10, 12));
        await Import();
        LedgerEntry payment = await _db.LedgerEntries.SingleAsync();

        RegisterExceptionsDto queue = (await new GetRegisterExceptionsQueryHandler(_db).Handle(new GetRegisterExceptionsQuery(_pfa, 2026), CancellationToken.None)).Value;
        RegisterExceptionGroupDto group = queue.Groups.ShouldHaveSingleItem();
        group.Kind.ShouldBe(RegisterExceptionKind.InvoiceToChoose);
        RegisterExceptionItemDto item = group.Items.ShouldHaveSingleItem();
        item.Reason.ShouldBe("Plata de 715,00 lei din 12.10.2026 către Orange Romania SA: 2 facturi posibile. Care factură a fost plătită?");
        item.Invoices!.Select(i => i.Number).ShouldBe(["OR-1", "OR-2"]);

        var link = new LinkPaymentToInvoiceCommandHandler(_db, new FixedUser(_accountant));
        (await link.Handle(new LinkPaymentToInvoiceCommand(payment.Id, october.Id), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        (await link.Handle(new LinkPaymentToInvoiceCommand(payment.Id, october.Id), CancellationToken.None)).Error.Code.ShouldBe("Accounting.InvoiceLinkNotPayment");

        (await new GetRegisterExceptionsQueryHandler(_db).Handle(new GetRegisterExceptionsQuery(_pfa, 2026), CancellationToken.None)).Value.Total.ShouldBe(0);
        RjipRow row = (await new GetRjipQueryHandler(_db).Handle(new GetRjipQuery(_pfa, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)), CancellationToken.None))
            .Value.Rows.ShouldHaveSingleItem();
        (row.Source, row.Exception).ShouldBe((new RjipDocumentRef(RjipDocumentKind.EFactura, october.Id), (RegisterExceptionKind?)null));
    }

    /// <summary>Plata fără nicio factură are motivul concret, nu doar „document lipsă”.</summary>
    [Fact]
    public async Task A_payment_without_any_invoice_says_why()
    {
        Transaction(-80m, "MAGAZIN PIESE SRL", "Plata card", new DateOnly(2026, 10, 12));
        await Import();

        RegisterExceptionItemDto item = (await new GetRegisterExceptionsQueryHandler(_db).Handle(new GetRegisterExceptionsQuery(_pfa, 2026), CancellationToken.None))
            .Value.Groups.SelectMany(g => g.Items).ShouldHaveSingleItem();
        item.Reason.ShouldContain("MAGAZIN PIESE SRL");
    }

    /// <summary>Faza 0: automatizarea e doar pentru PFA Full; un PFAlone își ține singur evidența.</summary>
    [Fact]
    public async Task A_pfa_alone_gets_no_automatic_entries()
    {
        _db.UserSubscriptions.Add(new Domain.Payments.UserSubscription
        {
            Id = Guid.NewGuid(),
            UserId = _user,
            Plan = Domain.Payments.SubscriptionPlan.PfaAlone,
            Status = Domain.Payments.SubscriptionStatus.Active,
        });
        await _db.SaveChangesAsync();
        Invoice("F-20", "Service Auto SRL", null, 300m, new DateOnly(2026, 10, 1));
        Transaction(-300m, "SERVICE AUTO SRL", "Plata", new DateOnly(2026, 10, 3));
        Transaction(1850m, "BOLT OPERATIONS OU", "Payout", new DateOnly(2026, 10, 5));

        IReadOnlyList<LedgerImportResult> results = await Import();

        results.ShouldBeEmpty();
        (await _db.LedgerEntries.AnyAsync()).ShouldBeFalse();
        (await _db.EFacturaMessages.SingleAsync()).PaymentStatus.ShouldBe(InvoicePaymentStatus.Unpaid);
        (await new ListLedgerImportPfasQueryHandler(_db).Handle(new ListLedgerImportPfasQuery("2026-10"), CancellationToken.None)).Value.ShouldNotContain(_pfa);
    }

    /// <summary>Reimportul extrasului, al facturilor și al Z-urilor lasă RJIP-ul și REF-ul identice.</summary>
    [Fact]
    public async Task Reimporting_everything_leaves_the_registers_unchanged()
    {
        Invoice("F-21", "Service Auto SRL", "RO11223344", 600m, new DateOnly(2026, 10, 1));
        Transaction(-300m, "SERVICE AUTO SRL", "Rata 1", new DateOnly(2026, 10, 3));
        Transaction(-300m, "SERVICE AUTO SRL", "Rata 2", new DateOnly(2026, 10, 10));
        Transaction(2235.35m, "BOLT OPERATIONS OU", "Payout", new DateOnly(2026, 10, 12));
        Transaction(-250m, "OMV PETROM SA", "Plata card", new DateOnly(2026, 10, 13));
        _receipts.Z = new ZReportReading(Day, "125", 420m);
        await Import();
        (await UploadZ()).IsSuccess.ShouldBeTrue();

        async Task<(RjipView Rjip, RefView Ref)> Registers() => (
            (await new GetRjipQueryHandler(_db).Handle(new GetRjipQuery(_pfa, new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31)), CancellationToken.None)).Value,
            (await new Application.Accounting.FiscalRegister.GetRefQueryHandler(_db).Handle(new Application.Accounting.FiscalRegister.GetRefQuery(_pfa, 2026), CancellationToken.None)).Value);
        (RjipView rjip, RefView fiscal) = await Registers();

        IReadOnlyList<LedgerImportResult> again = await Import();
        (await UploadZ()).IsFailure.ShouldBeTrue();

        again.Sum(r => r.Created + r.Updated).ShouldBe(0);
        (RjipView rjipAfter, RefView fiscalAfter) = await Registers();
        rjipAfter.MonthTotals.ShouldBe(rjip.MonthTotals);
        rjipAfter.Rows.Select(r => (r.LedgerEntryId, r.CashIn, r.CashOut, r.BankIn, r.BankOut)).ShouldBe(rjip.Rows.Select(r => (r.LedgerEntryId, r.CashIn, r.CashOut, r.BankIn, r.BankOut)));
        fiscalAfter.Rows.Select(r => r.Value).ShouldBe(fiscal.Rows.Select(r => r.Value));
        rjip.MonthTotals.ShouldHaveSingleItem().ShouldBe(new RjipMonthTotal("2026-10", 420m, 0m, 2235.35m, 850m));
    }
}
