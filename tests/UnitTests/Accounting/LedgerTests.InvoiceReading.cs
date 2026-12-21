using Application.Abstractions.Ai;
using Application.Abstractions.Services;
using Application.Accounting.Contracts;
using Application.Accounting.Ledger;
using Domain.Accounting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Plățile cu cardul ale unui PFA real (nume schimbate la client): factura din SPV se leagă și se citește singură.</summary>
public sealed partial class LedgerTests
{
    private static string Card(string amount, string place, string at) =>
        $"Tranzactie comerciant - Tranz: Nr card 510161XXXXXX0887, Ref 905070980623, Suma platita {amount} RON. Comision: 0 RON. Locatie: {place} BUCURESTI. Data_Ora: {at}";

    private sealed class FakeAi(Func<AiTextRequest, InvoiceReading?> answer) : IAiTextGenerator
    {
        public List<AiTextRequest> Requests { get; } = [];

        public Task<Result<T>> GenerateAsync<T>(AiTextRequest request, CancellationToken cancellationToken) where T : class
        {
            Requests.Add(request);
            return Task.FromResult(answer(request) is T value ? Result.Success(value) : Result.Failure<T>(Error.Failure("Ai.Down", "indisponibil")));
        }
    }

    private sealed class FakeCompanies(string? caen) : ICompanyLookupService
    {
        public int Calls { get; private set; }

        public Task<CompanyLookupResult?> FindByCuiAsync(string cui, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult<CompanyLookupResult?>(new CompanyLookupResult(cui, "Firma", null, null, null, null, true, Caen: caen));
        }
    }

    private async Task<IReadOnlyCollection<Guid>> Read(FakeAi ai, FakeCompanies? companies = null) =>
        await new InvoiceReader(_db, ai, companies ?? new FakeCompanies("4752"), NullLogger<InvoiceReader>.Instance).ReadPendingAsync(null, 50, CancellationToken.None);

    private async Task<LedgerEntry> Paid(EFacturaMessage invoice) => await _db.LedgerEntries.SingleAsync(e => e.EFacturaMessageId == invoice.Id);

    /// <summary>Cazul raportat: ZEUS SERVICE (case de marcat) și MJD PRESTIGE (service auto), plătite cu cardul.</summary>
    [Fact]
    public async Task Card_payments_find_their_invoices_and_the_items_say_what_they_are()
    {
        EFacturaMessage first = Invoice("ZEUS626048", "S.C. ZEUS  SERVICE SRL", "RO9843830", 440m, new DateOnly(2026, 12, 9));
        EFacturaMessage second = Invoice("ZEUS229722", "S.C. ZEUS  SERVICE SRL", "RO9843830", 318.84m, new DateOnly(2026, 12, 10));
        EFacturaMessage car = Invoice("MJD202601365", "M.J.D. PRESTIGE EXIM SRL", "RO6386505", 1034.97m, new DateOnly(2026, 12, 3));
        second.ItemsText = "REGISTRU SPECIAL · CARTE DE INTERVENTIE · Abonament anual 120 la SEDIUL ZEUS · Servicii transmitere date GPRS - 12 luni · ROLE TH 57/15";
        car.ItemsText = "CURATAT INSTALATIE RACIRE · INLOCUIT ANTIGEL · cod art. 83932-61M00-0CB, den:LICHID RACIRE (ANTIGEL)";
        await _db.SaveChangesAsync();
        Transaction(-440m, null, Card("440", "30150131 RO ZEUS SERVICE SRL", "09-12-2026 10:23:07"), new DateOnly(2026, 12, 10));
        Transaction(-318.84m, null, Card("318.84", "30150131 RO ZEUS SERVICE SRL", "10-12-2026 15:11:23"), new DateOnly(2026, 12, 11));
        Transaction(-1034.97m, null, Card("1034.97", "206FF102 RO MJD PRESTIGE T.MAG", "03-12-2026 15:34:13"), new DateOnly(2026, 12, 4));

        await Import();

        (await Paid(first)).ReconciliationStatus.ShouldBe(ReconciliationStatus.Matched);
        (await Paid(second)).Category.ShouldBe("CASH_REGISTER");
        LedgerEntry service = await Paid(car);
        (service.Category, service.Status).ShouldBe(("CAR_SERVICE", LedgerEntryStatus.AutoImported));
        LedgerSupport.RefDeductible(service).ShouldNotBeNull().ShouldBeGreaterThan(0m);

        IReadOnlyList<LedgerImportResult> again = await Import();
        again.Sum(r => r.Created + r.Updated).ShouldBe(0);
    }

    [Fact]
    public async Task An_unknown_pos_name_is_linked_by_an_exact_uneven_amount_but_never_by_a_round_one()
    {
        EFacturaMessage uneven = Invoice("T-1", "Tehnic Invest Total SRL", null, 87.43m, new DateOnly(2026, 12, 3));
        EFacturaMessage round = Invoice("P-1", "Primul Pas Curat SRL", null, 100m, new DateOnly(2026, 12, 3));
        EFacturaMessage fuel = Invoice("X-1", "Alt Furnizor SRL", null, 55.55m, new DateOnly(2026, 12, 3));
        Transaction(-87.43m, null, Card("87.43", "1 RO LA ELECTRICIANUL", "03-12-2026 10:00:00"), new DateOnly(2026, 12, 4));
        Transaction(-100m, null, Card("100", "2 RO CHIOSC GARA", "03-12-2026 10:00:00"), new DateOnly(2026, 12, 4));
        Transaction(-55.55m, null, Card("55.55", "3 RO LUKO", "03-12-2026 10:00:00"), new DateOnly(2026, 12, 4));

        await Import();

        (await Paid(uneven)).Amount.ShouldBe(-87.43m);
        (await _db.LedgerEntries.AnyAsync(e => e.EFacturaMessageId == round.Id || e.EFacturaMessageId == fuel.Id)).ShouldBeFalse();
    }

    /// <summary>Factura emisă a doua zi după plata cu cardul e tot a ei.</summary>
    [Fact]
    public async Task An_invoice_issued_right_after_the_payment_is_linked()
    {
        EFacturaMessage invoice = Invoice("Z-1", "S.C. ZEUS SERVICE SRL", null, 440m, new DateOnly(2026, 12, 11));
        Transaction(-440m, "ZEUS SERVICE SRL", "Plata", new DateOnly(2026, 12, 9));

        await Import();

        (await Paid(invoice)).Date.ShouldBe(new DateOnly(2026, 12, 9));
    }

    [Fact]
    public async Task The_ai_verdict_replaces_a_guess_from_the_name_and_the_rules_give_the_percent()
    {
        EFacturaMessage invoice = Invoice("ZEUS1", "ZEUS SERVICE AUTO SRL", "RO9843830", 440m, new DateOnly(2026, 12, 9));
        invoice.ItemsText = "Casa marcat DP-25X";
        invoice.CustomerName = "ION POPESCU PFA";
        await _db.SaveChangesAsync();
        Transaction(-440m, "ZEUS SERVICE AUTO SRL", "Plata", new DateOnly(2026, 12, 9));
        await Import();
        var ai = new FakeAi(_ => new InvoiceReading { Category = "accounting", Summary = " Casă de marcat ", Activity = "Case de marcat", Confidence = 0.95 });
        var companies = new FakeCompanies("4752");

        (await Read(ai, companies)).ShouldBe([_pfa]);
        await Import();

        LedgerEntry payment = await Paid(invoice);
        (payment.Category, payment.DeductibleAmount).ShouldBe(("ACCOUNTING", (decimal?)440m));
        LedgerEntryDto shown = (await View(LedgerView.Linked)).ShouldHaveSingleItem();
        (shown.InvoiceSummary, shown.SupplierActivity).ShouldBe(("Casă de marcat", "Case de marcat"));

        // Pleacă furnizorul, articolele și CAEN-ul; clientul nu. O factură se citește o singură dată.
        string prompt = ai.Requests.ShouldHaveSingleItem().UserPrompt;
        prompt.ShouldContain("4752");
        prompt.ShouldContain("Casa marcat DP-25X");
        prompt.ShouldNotContain("POPESCU");
        prompt.ShouldNotContain("NON_RECOVERABLE_VAT");
        (await Read(ai, companies)).ShouldBeEmpty();
        companies.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task A_meal_is_personal_and_not_deductible()
    {
        EFacturaMessage invoice = Invoice("M-1", "Premier Restaurants Romania SRL", "RO6200000", 63.5m, new DateOnly(2026, 12, 9));
        invoice.ItemsText = "Meniu Big Mac";
        await _db.SaveChangesAsync();
        Transaction(-63.5m, "PREMIER RESTAURANTS ROMANIA SRL", "Plata", new DateOnly(2026, 12, 9));
        await Read(new FakeAi(_ => new InvoiceReading { Category = "PERSONAL", Summary = "Meniu fast-food", Confidence = 0.99 }));

        await Import();

        LedgerEntry payment = await Paid(invoice);
        (payment.Category, LedgerSupport.RefDeductible(payment)).ShouldBe(("PERSONAL", (decimal?)0m));
    }

    [Theory]
    [InlineData("INVENTATA", 0.99)]
    [InlineData("ACCOUNTING", 0.5)]
    public async Task An_unknown_or_unsure_category_is_not_applied(string category, double confidence)
    {
        EFacturaMessage invoice = Invoice("U-1", "Orizont Nou SRL", null, 440m, new DateOnly(2026, 12, 9));
        invoice.ItemsText = "Diverse";
        await _db.SaveChangesAsync();
        Transaction(-440m, "ORIZONT NOU SRL", "Plata", new DateOnly(2026, 12, 9));
        await Read(new FakeAi(_ => new InvoiceReading { Category = category, Summary = "Diverse", Confidence = confidence }));

        await Import();

        (await Paid(invoice)).Category.ShouldBeNull();
    }

    [Fact]
    public async Task The_category_chosen_by_a_person_is_never_replaced()
    {
        EFacturaMessage invoice = Invoice("H-1", "Orizont Nou SRL", null, 440m, new DateOnly(2026, 12, 9));
        invoice.ItemsText = "Diverse";
        await _db.SaveChangesAsync();
        Transaction(-440m, "ORIZONT NOU SRL", "Plata", new DateOnly(2026, 12, 9));
        await Import();
        LedgerEntry payment = await Paid(invoice);
        (await Update(payment.Id, """{"category":"PHONE"}""", "Așa e corect")).IsSuccess.ShouldBeTrue();
        await Read(new FakeAi(_ => new InvoiceReading { Category = "ACCOUNTING", Summary = "Contabilitate", Confidence = 0.99 }));

        await Import();

        payment.Category.ShouldBe("PHONE");
    }

    [Fact]
    public async Task A_failing_ai_is_retried_three_times_then_left_alone()
    {
        Invoice("F-1", "Orizont Nou SRL", null, 440m, new DateOnly(2026, 12, 9)).ItemsText = "Diverse";
        await _db.SaveChangesAsync();
        var ai = new FakeAi(_ => null);

        for (int pass = 0; pass < 5; pass++)
        {
            (await Read(ai)).ShouldBeEmpty();
        }

        ai.Requests.Count.ShouldBe(3);
    }
}
