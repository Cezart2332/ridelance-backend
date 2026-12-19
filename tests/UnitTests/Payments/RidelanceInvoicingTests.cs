using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using Application.Abstractions;
using Application.Abstractions.Anaf;
using Application.Abstractions.Services;
using Application.Accounting.Anaf;
using Application.Admin.Oblio;
using Application.Payments.Invoicing;
using Domain.Accounting;
using Domain.Companies;
using Domain.Documents;
using Domain.Payments;
using Domain.PfaRegistrations;
using Domain.PfaRegistrations.CompanyFormation;
using Domain.Users;
using Infrastructure.Accounting.Anaf;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Infrastructure.Invoicing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Payments;

/// <summary>Facturile RIDElance emise de noi: numere, client, XML, SPV, storno și email.</summary>
public sealed class RidelanceInvoicingTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());

    private readonly FakeInvoices _anaf = new();
    private readonly FakeEmail _email = new();
    private readonly FakeCompanies _companies = new();
    private readonly Guid _user = Guid.NewGuid();

    public RidelanceInvoicingTests()
    {
        _db.Users.Add(new User { Id = _user, Email = "ion@example.ro", FirstName = "Ion", LastName = "Popescu", Role = UserRole.Client });
        _db.PfaRegistrations.Add(new PfaRegistration
        {
            Id = Guid.NewGuid(), UserId = _user, FullName = "Ion Popescu", LegalName = "POPESCU ION PFA", Cui = "RO12345674",
            RegistryNumber = "F40/1/2025", Street = "Exemplu", Number = "1", City = "Sector 1", County = "București",
        });
        _db.AnafConnections.Add(new AnafConnection
        {
            Id = Guid.NewGuid(), UserId = _user, Status = AnafConnectionStatus.Active,
            AccessTokenProtected = "token", RefreshTokenProtected = "refresh",
            AccessExpiresAtUtc = DateTime.UtcNow.AddDays(80), RefreshExpiresAtUtc = DateTime.UtcNow.AddDays(300), ConnectedAtUtc = DateTime.UtcNow,
        });
        _db.SaveChanges();
    }

    public void Dispose() => _db.Dispose();

    // ---- emiterea ----

    [Fact]
    public async Task Numbers_are_consecutive_and_a_payment_gets_one_invoice()
    {
        Guid first = Payment();
        Guid second = Payment();

        (await Issuer().IssueForPaymentAsync(first, default))!.Number.ShouldBe("000001");
        (await Issuer().IssueForPaymentAsync(first, default)).ShouldBeNull();
        (await Issuer().IssueForPaymentAsync(second, default))!.Number.ShouldBe("000002");
        (await _db.IssuedInvoices.CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task The_series_starts_at_the_configured_number_and_ignores_oblio()
    {
        _db.IssuedInvoices.Add(new IssuedInvoice { Id = Guid.NewGuid(), SeriesName = "RLN", Number = "900", Status = IssuedInvoiceStatus.Issued });
        await _db.SaveChangesAsync();

        (await Issuer(new RidelanceInvoiceOptions { Series = "RLN", FirstNumber = 50 }).IssueForPaymentAsync(Payment(), default))!.SequenceNumber.ShouldBe(50);
    }

    [Theory]
    [InlineData(PaymentStatus.Failed, 13_900)]
    [InlineData(PaymentStatus.Succeeded, 0)]
    public async Task Only_collected_money_is_invoiced(PaymentStatus status, long bani)
    {
        (await Issuer().IssueForPaymentAsync(Payment(bani, status), default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_payment_already_invoiced_in_oblio_is_not_invoiced_again()
    {
        Guid payment = Payment();
        _db.IssuedInvoices.Add(new IssuedInvoice { Id = Guid.NewGuid(), PaymentRecordId = payment, Status = IssuedInvoiceStatus.Issued });
        await _db.SaveChangesAsync();

        (await Issuer().IssueForPaymentAsync(payment, default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_pfa_with_a_cui_is_invoiced_as_a_company()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (invoice.ClientName, invoice.ClientCif, invoice.SpvStatus).ShouldBe(("POPESCU ION PFA", "12345674", InvoiceSpvStatus.Pending));
    }

    [Fact]
    public async Task A_client_without_a_cui_is_a_person()
    {
        PfaRegistration pfa = await _db.PfaRegistrations.SingleAsync();
        pfa.Cui = null;
        await _db.SaveChangesAsync();

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (invoice.ClientName, invoice.ClientCif).ShouldBe(("Ion Popescu", null));
    }

    [Fact]
    public async Task A_fleet_is_invoiced_on_its_company()
    {
        User user = await _db.Users.SingleAsync();
        user.FleetOnboarding.Company = new FleetCompany("45678901", "FLOTA SRL", "Str. Lungă 2", "Cluj-Napoca", "Cluj", "J12/1/2020", true, null, null, null, null, null);
        await _db.SaveChangesAsync();

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (invoice.ClientName, invoice.ClientCif, invoice.ClientCity).ShouldBe(("FLOTA SRL", "45678901", "Cluj-Napoca"));
    }

    [Fact]
    public async Task A_missing_sector_is_taken_from_the_registry()
    {
        (await _db.PfaRegistrations.SingleAsync()).City = "București";
        await _db.SaveChangesAsync();
        _companies.Result = new CompanyLookupResult("12345674", "POPESCU ION PFA", "Calea Floreasca 169", "Sector 1 Mun. Bucureşti", "MUNICIPIUL BUCUREŞTI", "F40/1/2025", false);

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (invoice.ClientAddress, invoice.SpvStatus).ShouldBe(("Calea Floreasca 169", InvoiceSpvStatus.Pending));
    }

    [Fact]
    public async Task Without_an_address_the_invoice_leaves_anyway()
    {
        await WithoutPfaAddressAsync();
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Pending);

        await Dispatcher().RunSpvAsync(Now, default);

        // Liniuță unde nu știm și județul nostru: combinația pe care o acceptă validatorul ANAF.
        (string Cif, string Xml, bool Consumer, bool Test) upload = _anaf.Uploads.Single();
        upload.Consumer.ShouldBeTrue();
        Buyer(upload.Xml).ShouldBe(("-", "-", "RO-IF"));
        invoice.ClientAddress.ShouldBeNull();
    }

    [Theory]
    [InlineData(null, null, null, "-", "-", "RO-IF")]
    [InlineData("Str. A 1", null, null, "Str. A 1", "-", "RO-IF")]
    [InlineData(null, "Cluj-Napoca", "Cluj", "-", "Cluj-Napoca", "RO-CJ")]
    [InlineData(null, "București", null, "-", "SECTOR1", "RO-B")]
    [InlineData(null, "Sector 4", "București", "-", "SECTOR4", "RO-B")]
    [InlineData("Str. A 1", "Cluj-Napoca", "Cluj", "Str. A 1", "Cluj-Napoca", "RO-CJ")]
    public void What_is_known_of_the_address_is_kept(string? street, string? city, string? county, string line, string place, string code) =>
        InvoiceAddress.OrPlaceholder(street, city, county, "RO-IF").ShouldBe(new InvoiceAddress(line, place, code));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_invoice_stopped_earlier_without_an_address_is_released(bool withAccount)
    {
        await WithoutPfaAddressAsync();
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        invoice.SpvStatus = InvoiceSpvStatus.NeedsData;
        invoice.SpvNextAttemptAtUtc = Now.AddHours(1);
        invoice.UserId = withAccount ? _user : null;
        await _db.SaveChangesAsync();

        await Dispatcher().RunSpvAsync(Now, default);

        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Processing);
        _anaf.Uploads.Count.ShouldBe(1);
    }

    private static (string Street, string City, string County) Buyer(string xml)
    {
        XElement buyer = XDocument.Parse(xml).Descendants().Single(e => e.Name.LocalName == "AccountingCustomerParty");
        string Of(string name) => buyer.Descendants().Single(e => e.Name.LocalName == name).Value;
        return (Of("StreetName"), Of("CityName"), Of("CountrySubentity"));
    }

    [Fact]
    public async Task Without_a_pfa_address_the_home_address_from_the_id_card_is_used()
    {
        await WithoutPfaAddressAsync();
        IdCard(("DOMICILIU_JUDET", "Jud.CJ"), ("DOMICILIU_LOCALITATE", "Mun.Cluj-Napoca"), ("DOMICILIU_STRADA", "Str. Memorandumului"),
            ("DOMICILIU_NUMAR", "28"), ("DOMICILIU_APARTAMENT", "5"));

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (invoice.ClientAddress, invoice.ClientCity, invoice.ClientCounty, invoice.SpvStatus)
            .ShouldBe(("Str. Memorandumului nr. 28, ap. 5", "Mun.Cluj-Napoca", "Cluj", InvoiceSpvStatus.Pending));
    }

    [Fact]
    public async Task A_bucharest_id_card_keeps_its_sector()
    {
        await WithoutPfaAddressAsync();
        IdCard(("DOMICILIU_JUDET", "Sec.3"), ("DOMICILIU_LOCALITATE", "Mun.București"), ("DOMICILIU_STRADA", "Bd. Unirii"), ("DOMICILIU_NUMAR", "1"),
            ("DOMICILIU_BLOC", "A2"), ("DOMICILIU_ETAJ", "4"));

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        invoice.ClientAddress.ShouldBe("Bd. Unirii nr. 1, bl. A2, et. 4");
        InvoiceAddress.Create(invoice.ClientAddress, invoice.ClientCity, invoice.ClientCounty)
            .ShouldBe(new InvoiceAddress("Bd. Unirii nr. 1, bl. A2, et. 4", "SECTOR3", "RO-B"));
    }

    [Fact]
    public async Task The_address_corrected_in_the_formation_dossier_wins_over_the_ocr()
    {
        PfaRegistration pfa = await WithoutPfaAddressAsync();
        var request = new CompanyFormationRequest { Id = Guid.NewGuid(), PfaRegistrationId = pfa.Id };
        request.Solicitant.Domiciliu = new Adresa { Judet = "Iași", Localitate = "Iași", Strada = "Str. Lăpușneanu", Numar = "7" };
        _db.CompanyFormationRequests.Add(request);
        await _db.SaveChangesAsync();
        IdCard(("DOMICILIU_JUDET", "IS"), ("DOMICILIU_LOCALITATE", "Iași"), ("DOMICILIU_STRADA", "Str. Gresita"), ("DOMICILIU_NUMAR", "9"));

        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        invoice.ClientAddress.ShouldBe("Str. Lăpușneanu nr. 7");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_rejected_or_mismatched_id_card_gives_no_address(bool rejected, bool mismatch)
    {
        await WithoutPfaAddressAsync();
        Document card = IdCard(("DOMICILIU_JUDET", "CJ"), ("DOMICILIU_LOCALITATE", "Cluj-Napoca"), ("DOMICILIU_STRADA", "Str. A"), ("DOMICILIU_NUMAR", "1"));
        card.Status = rejected ? DocumentStatus.Rejected : card.Status;
        card.AiIdentityMismatch = mismatch;
        await _db.SaveChangesAsync();

        (await Issuer().IssueForPaymentAsync(Payment(), default))!.ClientAddress.ShouldBeNull();
    }

    [Fact]
    public async Task A_released_invoice_takes_the_address_read_meanwhile()
    {
        await WithoutPfaAddressAsync();
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        invoice.SpvStatus = InvoiceSpvStatus.NeedsData;
        await _db.SaveChangesAsync();

        IdCard(("DOMICILIU_JUDET", "CJ"), ("DOMICILIU_LOCALITATE", "Cluj-Napoca"), ("DOMICILIU_STRADA", "Str. A"), ("DOMICILIU_NUMAR", "1"));
        await Dispatcher().RunSpvAsync(Now, default);

        Buyer(_anaf.Uploads.Single().Xml).ShouldBe(("Str. A nr. 1", "Cluj-Napoca", "RO-CJ"));
    }

    private async Task<PfaRegistration> WithoutPfaAddressAsync()
    {
        PfaRegistration pfa = await _db.PfaRegistrations.SingleAsync();
        (pfa.Street, pfa.Number, pfa.City, pfa.County, pfa.Cui) = (null, null, null, null, null);
        await _db.SaveChangesAsync();
        return pfa;
    }

    private Document IdCard(params (string Key, string Value)[] fields)
    {
        var card = new Document { Id = Guid.NewGuid(), UserId = _user, Category = DocumentCategory.CarteIdentitate, OriginalFileName = "ci.jpg", ContentType = "image/jpeg" };
        _db.Documents.Add(card);
        foreach ((string key, string value) in fields)
        {
            _db.ExtractedFields.Add(new ExtractedField { Id = Guid.NewGuid(), DocumentId = card.Id, FieldKey = key, AiNormalizedValue = value });
        }

        _db.SaveChanges();
        return card;
    }

    // ---- adresa și XML-ul ----

    [Theory]
    [InlineData("Str. A 1", "Sector 3", "București", "SECTOR3", "RO-B")]
    [InlineData("Str. A 1", "Mun.București Sec.4", "București", "SECTOR4", "RO-B")]
    [InlineData("Str. A 1, Sectorul 6", "București", null, "SECTOR6", "RO-B")]
    [InlineData("Str. A 1", "Sector 1 Mun. Bucureşti", "MUNICIPIUL BUCUREŞTI", "SECTOR1", "RO-B")]
    [InlineData("Str. A 1", "Cluj-Napoca", "Jud. Cluj", "Cluj-Napoca", "RO-CJ")]
    [InlineData("Str. A 1", "Râmnicu Vâlcea", "VÂLCEA", "Râmnicu Vâlcea", "RO-VL")]
    [InlineData("Str. A 1", "Bistrița", "Bistrița-Năsăud", "Bistrița", "RO-BN")]
    [InlineData("Str. A 1", "Brănești", "RO-IF", "Brănești", "RO-IF")]
    public void Addresses_are_coded_for_efactura(string street, string city, string? county, string expectedCity, string code)
    {
        InvoiceAddress.Create(street, city, county).ShouldBe(new InvoiceAddress(street, expectedCity, code));
    }

    [Theory]
    [InlineData(null, "Cluj-Napoca", "Cluj")]
    [InlineData("Str. A 1", "București", "București")]
    [InlineData("Str. A 1", "Cluj-Napoca", null)]
    [InlineData("Str. A 1", null, "Cluj")]
    [InlineData("Str. A 1", "X", "Judet inventat")]
    public void An_address_anaf_would_refuse_is_incomplete(string? street, string? city, string? county)
    {
        InvoiceAddress.Create(street, city, county).ShouldBeNull();
    }

    [Fact]
    public async Task The_xml_has_no_vat_and_nothing_left_to_pay()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        var xml = XDocument.Parse(InvoiceUbl.Build(Settings(), invoice));

        Value(xml, "ID").ShouldBe("RLN000001");
        Value(xml, "TaxInclusiveAmount").ShouldBe("139.00");
        Value(xml, "PrepaidAmount").ShouldBe("139.00");
        Value(xml, "PayableAmount").ShouldBe("0.00");
        Value(xml, "TaxExemptionReasonCode").ShouldBe("VATEX-EU-O");
        xml.Descendants().Any(e => e.Name.LocalName == "Percent").ShouldBeFalse();
        xml.Descendants().Where(e => e.Name.LocalName == "CompanyID").Select(e => e.Value).ShouldBe(["51787316", "J2025034182001", "12345674"]);
    }

    [Fact]
    public async Task A_person_is_thirteen_zeros_on_the_consumer_route()
    {
        (await _db.PfaRegistrations.SingleAsync()).Cui = null;
        await _db.SaveChangesAsync();
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        XDocument.Parse(InvoiceUbl.Build(Settings(), invoice)).Descendants().Last(e => e.Name.LocalName == "CompanyID").Value.ShouldBe("0000000000000");
        (await Dispatcher().SendNowAsync(invoice.Id, default)).IsSuccess.ShouldBeTrue();
        _anaf.Uploads.Single().Consumer.ShouldBeTrue();
    }

    [Fact]
    public async Task The_pdf_is_generated_with_the_embedded_logo()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        new RidelanceInvoicePdf(Options.Create(Settings())).Render(invoice).AsSpan(0, 4).ToArray().ShouldBe("%PDF"u8.ToArray());
    }

    // ---- SPV ----

    [Fact]
    public async Task With_automatic_sending_off_nothing_leaves_until_the_admin_sends_it()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        await Dispatcher(Settings(sendToSpv: false)).RunSpvAsync(Now, default);
        _anaf.Uploads.ShouldBeEmpty();

        (await Dispatcher(Settings(sendToSpv: false)).SendNowAsync(invoice.Id, default)).IsSuccess.ShouldBeTrue();
        _anaf.Uploads.Single().Cif.ShouldBe("51787316");
        _anaf.Uploads.Single().Test.ShouldBeFalse();
    }

    [Fact]
    public async Task An_invoice_is_sent_once_then_checked_accepted_and_archived()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        await Dispatcher().RunSpvAsync(Now, default);
        (invoice.SpvStatus, invoice.SpvUploadId).ShouldBe((InvoiceSpvStatus.Processing, "up-1"));

        _anaf.State = new AnafUploadStatus(AnafUploadState.Processing);
        await Dispatcher().RunSpvAsync(Now.AddMinutes(2), default);
        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Processing);

        _anaf.State = new AnafUploadStatus(AnafUploadState.Accepted, "down-1");
        await Dispatcher().RunSpvAsync(Now.AddMinutes(10), default);
        await Dispatcher().RunSpvAsync(Now.AddMinutes(11), default);

        (invoice.SpvStatus, invoice.SentToSpv, invoice.SpvArchive is not null).ShouldBe((InvoiceSpvStatus.Accepted, true, true));
        _anaf.Uploads.Count.ShouldBe(1);
        (await Dispatcher().SendNowAsync(invoice.Id, default)).Error.ShouldBe(RidelanceInvoiceErrors.Locked);
    }

    [Fact]
    public async Task A_lost_answer_is_never_sent_again_by_itself()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        _anaf.Next = new AnafUpload(AnafUploadOutcome.Unknown, null, "timeout");

        await Dispatcher().RunSpvAsync(Now, default);
        await Dispatcher().RunSpvAsync(Now.AddDays(1), default);

        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Uncertain);
        _anaf.Uploads.Count.ShouldBe(1);

        (await Dispatcher().ConfirmInSpvAsync(invoice.Id, default)).IsSuccess.ShouldBeTrue();
        (invoice.SpvStatus, invoice.SentToSpv).ShouldBe((InvoiceSpvStatus.Accepted, true));
    }

    [Fact]
    public async Task A_send_interrupted_by_a_restart_becomes_uncertain()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        (invoice.SpvStatus, invoice.SpvSentAtUtc) = (InvoiceSpvStatus.Sending, Now);
        await _db.SaveChangesAsync();

        await Dispatcher().RunSpvAsync(Now.AddMinutes(5), default);
        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Sending);
        await Dispatcher().RunSpvAsync(Now.AddMinutes(11), default);

        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Uncertain);
        _anaf.Uploads.ShouldBeEmpty();
    }

    [Fact]
    public async Task When_anaf_is_unreachable_the_invoice_waits_and_tries_later()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        _anaf.Next = new AnafUpload(AnafUploadOutcome.NotSent, null, "HTTP 429");

        await Dispatcher().RunSpvAsync(Now, default);
        await Dispatcher().RunSpvAsync(Now.AddMinutes(1), default);
        _anaf.Uploads.Count.ShouldBe(1);

        _anaf.Next = null;
        await Dispatcher().RunSpvAsync(Now.AddMinutes(30), default);
        invoice.SpvStatus.ShouldBe(InvoiceSpvStatus.Processing);
    }

    [Fact]
    public async Task A_rejected_invoice_keeps_anafs_reason_and_can_be_fixed_and_resent()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        await Dispatcher().RunSpvAsync(Now, default);
        _anaf.State = new AnafUploadStatus(AnafUploadState.Rejected, "down-1");

        await Dispatcher().RunSpvAsync(Now.AddMinutes(5), default);
        await Dispatcher().RunSpvAsync(Now.AddMinutes(60), default);

        (invoice.SpvStatus, invoice.SpvError).ShouldBe((InvoiceSpvStatus.Rejected, "BR-RO-100 localitate gresita"));
        _anaf.Uploads.Count.ShouldBe(1);

        (await Dispatcher().SetAddressAsync(invoice.Id, "Str. Nouă 2", "Cluj-Napoca", "Cluj", default)).IsSuccess.ShouldBeTrue();
        (await Dispatcher().SendNowAsync(invoice.Id, default)).IsSuccess.ShouldBeTrue();
        _anaf.Uploads[^1].Xml.ShouldContain("RO-CJ");
        invoice.Number.ShouldBe("000001");
    }

    [Fact]
    public async Task An_incomplete_address_is_refused()
    {
        IssuedInvoice invoice = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (await Dispatcher().SetAddressAsync(invoice.Id, "Str. A 1", "București", "București", default)).Error.ShouldBe(RidelanceInvoiceErrors.AddressIncomplete);
    }

    // ---- stornarea ----

    [Fact]
    public async Task A_storno_is_a_negative_invoice_that_waits_for_the_original()
    {
        IssuedInvoice original = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        IssuedInvoice storno = (await Issuer().StornoAsync(original.Id, null, default)).Value;
        (storno.Number, storno.AmountBani, storno.Kind).ShouldBe(("000002", -13_900L, InvoiceKind.Storno));

        (await Dispatcher().SendNowAsync(storno.Id, default)).Error.ShouldBe(RidelanceInvoiceErrors.OriginalNotAccepted);
        original.SpvStatus = InvoiceSpvStatus.Accepted;
        await _db.SaveChangesAsync();
        (await Dispatcher().SendNowAsync(storno.Id, default)).IsSuccess.ShouldBeTrue();

        var xml = XDocument.Parse(_anaf.Uploads.Single().Xml);
        Value(xml, "InvoicedQuantity").ShouldBe("-1");
        Value(xml, "PriceAmount").ShouldBe("139.00");
        Value(xml, "TaxInclusiveAmount").ShouldBe("-139.00");
        xml.Descendants().Single(e => e.Name.LocalName == "InvoiceDocumentReference").Value.ShouldContain("RLN000001");
    }

    [Fact]
    public async Task An_invoice_is_reversed_once_and_its_payment_is_not_invoiced_again()
    {
        Guid payment = Payment();
        IssuedInvoice original = (await Issuer().IssueForPaymentAsync(payment, default))!;
        IssuedInvoice storno = (await Issuer().StornoAsync(original.Id, null, default)).Value;

        (await Issuer().StornoAsync(original.Id, null, default)).Error.ShouldBe(RidelanceInvoiceErrors.AlreadyStorno);
        (await Issuer().StornoAsync(storno.Id, null, default)).Error.ShouldBe(RidelanceInvoiceErrors.CannotStorno);
        (await Issuer().IssueForPaymentAsync(payment, default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_partial_storno_leaves_the_rest_to_be_reversed_later()
    {
        IssuedInvoice original = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        original.SpvStatus = InvoiceSpvStatus.Accepted;
        await _db.SaveChangesAsync();

        IssuedInvoice part = (await Issuer().StornoAsync(original.Id, 5_000, default)).Value;
        (part.Number, part.AmountBani).ShouldBe(("000002", -5_000L));
        part.Description.ShouldStartWith("Storno parțial RLN 000001");
        (await Issuer().StornoAsync(original.Id, 8_901, default)).Error.Description.ShouldContain("89,00 lei");

        // Fără alt clic: jobul trimite stornarea la ANAF.
        await Dispatcher().RunSpvAsync(Now, default);
        var xml = XDocument.Parse(_anaf.Uploads.Single().Xml);
        Value(xml, "InvoicedQuantity").ShouldBe("-1");
        Value(xml, "PriceAmount").ShouldBe("50.00");
        Value(xml, "TaxInclusiveAmount").ShouldBe("-50.00");
        xml.Descendants().Single(e => e.Name.LocalName == "InvoiceDocumentReference").Value.ShouldContain("RLN000001");

        (await Issuer().StornoAsync(original.Id, null, default)).Value.AmountBani.ShouldBe(-8_900);
        (await Issuer().StornoAsync(original.Id, 1, default)).Error.ShouldBe(RidelanceInvoiceErrors.AlreadyStorno);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    [InlineData(13_901)]
    public async Task A_storno_stays_within_the_invoice(long amountBani)
    {
        IssuedInvoice original = (await Issuer().IssueForPaymentAsync(Payment(), default))!;

        (await Issuer().StornoAsync(original.Id, amountBani, default)).Error.Code.ShouldBe("Invoice.StornoAmount");
        (await _db.IssuedInvoices.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task The_list_shows_how_much_was_reversed()
    {
        IssuedInvoice original = (await Issuer().IssueForPaymentAsync(Payment(), default))!;
        await Issuer().StornoAsync(original.Id, 5_000, default);

        List<IssuedInvoiceDto> list = (await new GetIssuedInvoicesQueryHandler(_db).Handle(new(), default)).Value;

        list.Single(i => i.Id == original.Id).StornoBani.ShouldBe(5_000);
        list.Single(i => i.Kind == "Storno").StornoBani.ShouldBe(0);
    }

    [Fact]
    public async Task An_oblio_invoice_is_not_touched()
    {
        var oblio = new IssuedInvoice { Id = Guid.NewGuid(), SeriesName = "OBL", Number = "1", Status = IssuedInvoiceStatus.Issued };
        _db.IssuedInvoices.Add(oblio);
        await _db.SaveChangesAsync();

        (await Issuer().StornoAsync(oblio.Id, null, default)).Error.ShouldBe(RidelanceInvoiceErrors.NotOurs);
        (await Dispatcher().SendNowAsync(oblio.Id, default)).Error.ShouldBe(RidelanceInvoiceErrors.NotOurs);
        await Dispatcher().SendEmailsAsync(default);
        _email.Sent.ShouldBeEmpty();
    }

    // ---- emailul ----

    [Fact]
    public async Task The_client_gets_the_pdf_once()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        await Issuer().IssueForPaymentAsync(Payment(), default);

        await Dispatcher().SendEmailsAsync(default);
        await Dispatcher().SendEmailsAsync(default);

        (string to, string file) = _email.Sent.Single();
        (to, file).ShouldBe(("ion@example.ro", "Factura_RLN_000001.pdf"));
    }

    [Fact]
    public async Task A_failing_email_stops_after_five_attempts()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        _email.Fail = true;
        await Issuer().IssueForPaymentAsync(Payment(), default);

        for (int i = 0; i < 8; i++)
        {
            await Dispatcher().SendEmailsAsync(default);
        }

        _email.Attempts.ShouldBe(5);
    }

    // ---- configurarea ----

    /// <summary>Fără nimic setat, sau cu valorile vechi din .env, facturarea și SPV-ul pornesc singure.</summary>
    [Fact]
    public void Invoicing_and_spv_are_on_without_settings()
    {
        RidelanceInvoiceOptions empty = Bind(new() { ["FirstNumber"] = "1" });
        (empty.Enabled, empty.Series, empty.SendToSpv, empty.Cui).ShouldBe((true, "RLN", true, "51787316"));

        RidelanceInvoiceOptions legacy = Bind(new() { ["Series"] = "", ["FirstNumber"] = "1", ["StartDate"] = "", ["SendToSpv"] = "false" });
        (legacy.Enabled, legacy.Series, legacy.StartDate, legacy.SendToSpv).ShouldBe((true, "RLN", null, true));
    }

    [Fact]
    public void Settings_are_read_from_the_environment()
    {
        RidelanceInvoiceOptions options = Bind(new() { ["Series"] = "RLN", ["FirstNumber"] = "10", ["StartDate"] = "2026-12-01", ["ManualSpv"] = "true" });

        (options.Enabled, options.FirstNumber, options.StartDate, options.SendToSpv).ShouldBe((true, 10, new DateOnly(2026, 12, 1), false));
    }

    private static RidelanceInvoiceOptions Bind(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build().Get<RidelanceInvoiceOptions>()!;

    // ---- răspunsurile ANAF ----

    [Theory]
    [InlineData("<header ExecutionStatus=\"0\" index_incarcare=\"3828\"/>", AnafUploadOutcome.Received)]
    [InlineData("<header ExecutionStatus=\"1\"><Errors errorMessage=\"Nu exista niciun CIF pentru care sa aveti drept\"/></header>", AnafUploadOutcome.Refused)]
    [InlineData("<html>eroare", AnafUploadOutcome.Unknown)]
    [InlineData("<header ExecutionStatus=\"0\"/>", AnafUploadOutcome.Unknown)]
    public void Upload_answers_are_read(string body, AnafUploadOutcome outcome)
    {
        AnafInvoiceClient.ParseUpload(body).Outcome.ShouldBe(outcome);
    }

    [Theory]
    [InlineData("<header stare=\"ok\" id_descarcare=\"1\"/>", AnafUploadState.Accepted)]
    [InlineData("<header stare=\"nok\" id_descarcare=\"1\"/>", AnafUploadState.Rejected)]
    [InlineData("<header stare=\"in prelucrare\"/>", AnafUploadState.Processing)]
    [InlineData("<header stare=\"XML cu erori nepreluat de sistem\"/>", AnafUploadState.Rejected)]
    public void Status_answers_are_read(string body, AnafUploadState state)
    {
        AnafInvoiceClient.ParseStatus(body).Value.State.ShouldBe(state);
    }

    [Fact]
    public void An_unexpected_status_is_a_failure_not_a_verdict()
    {
        AnafInvoiceClient.ParseStatus("<header><Errors errorMessage=\"limita\"/></header>").IsFailure.ShouldBeTrue();
        AnafInvoiceClient.ParseStatus("nu e xml").IsFailure.ShouldBeTrue();
    }

    private static string Value(XDocument xml, string name) => xml.Descendants().First(e => e.Name.LocalName == name).Value;

    private static RidelanceInvoiceOptions Settings(bool sendToSpv = true) => new() { Series = "RLN", ManualSpv = !sendToSpv };

    private Guid Payment(long bani = 13_900, PaymentStatus status = PaymentStatus.Succeeded)
    {
        var record = new PaymentRecord { Id = Guid.NewGuid(), UserId = _user, AmountBani = bani, Status = status, Description = "Abonament RIDElance PFAlone" };
        _db.PaymentRecords.Add(record);
        _db.SaveChanges();
        return record.Id;
    }

    private RidelanceInvoiceIssuer Issuer(RidelanceInvoiceOptions? settings = null) => new(_db, _companies, Options.Create(settings ?? Settings()));

    private RidelanceInvoiceDispatcher Dispatcher(RidelanceInvoiceOptions? settings = null)
    {
        IOptions<RidelanceInvoiceOptions> options = Options.Create(settings ?? Settings());
        var downloads = new FakeDownloads();
        // Tokenul e valabil, deci fișierele declarațiilor nu se ating.
        var anaf = new AnafEFacturaService(_db, downloads, new PlainSecrets(), null!, NullLogger<AnafEFacturaService>.Instance);
        return new RidelanceInvoiceDispatcher(
            _db, anaf, _anaf, downloads, new RidelanceInvoicePdf(options), Issuer(options.Value), _email, new PlainMjml(),
            new ConfigurationBuilder().Build(), options, NullLogger<RidelanceInvoiceDispatcher>.Instance);
    }

    private sealed class FakeInvoices : IAnafInvoiceClient
    {
        public List<(string Cif, string Xml, bool Consumer, bool Test)> Uploads { get; } = [];
        public AnafUpload? Next { get; set; }
        public AnafUploadStatus State { get; set; } = new(AnafUploadState.Processing);

        public Task<AnafUpload> UploadAsync(string accessToken, string cif, string xml, bool consumer, bool testEnvironment, CancellationToken cancellationToken)
        {
            Uploads.Add((cif, xml, consumer, testEnvironment));
            return Task.FromResult(Next ?? new AnafUpload(AnafUploadOutcome.Received, $"up-{Uploads.Count}"));
        }

        public Task<Result<AnafUploadStatus>> StatusAsync(string accessToken, string uploadId, bool testEnvironment, CancellationToken cancellationToken) =>
            Task.FromResult<Result<AnafUploadStatus>>(State);

        public Task<Result<IReadOnlyList<string>>> ValidateAsync(string xml, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success<IReadOnlyList<string>>([]));
    }

    private sealed class FakeDownloads : IAnafEFacturaClient
    {
        public bool IsConfigured => true;

        public Uri AuthorizeUrl(string state) => throw new NotSupportedException();

        public Task<Result<AnafTokens>> ExchangeCodeAsync(string code, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result<AnafTokens>> RefreshAsync(string refreshToken, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Result<EFacturaPage>> ListMessagesAsync(string accessToken, string cif, DateTime fromUtc, DateTime toUtc, int page, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Result<byte[]>> DownloadAsync(string accessToken, string messageId, CancellationToken cancellationToken) =>
            Task.FromResult<Result<byte[]>>(ErrorArchive());

        private static byte[] ErrorArchive()
        {
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                using var writer = new StreamWriter(archive.CreateEntry("1.xml").Open(), Encoding.UTF8);
                writer.Write("<header xmlns=\"mfp:anaf:dgti:efactura:mesajEroriFactuta:v1\"><Error errorMessage=\"BR-RO-100 localitate gresita\"/></header>");
            }

            return buffer.ToArray();
        }

        public Task<Result<byte[]>> ToPdfAsync(byte[] invoiceXml, bool creditNote, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class FakeEmail : IEmailService
    {
        public List<(string To, string File)> Sent { get; } = [];
        public bool Fail { get; set; }
        public int Attempts { get; private set; }

        public Task<Result> SendEmailAsync(string to, string subject, string htmlBody, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Result> SendEmailWithAttachmentsAsync(string to, string subject, string htmlBody, IReadOnlyList<EmailAttachmentContent> attachments, bool highPriority = false, CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (Fail)
            {
                return Task.FromResult(Result.Failure(Error.Problem("Email.Failed", "x")));
            }

            Sent.Add((to, attachments.Single().FileName));
            return Task.FromResult(Result.Success());
        }
    }

    private sealed class FakeCompanies : ICompanyLookupService
    {
        public CompanyLookupResult? Result { get; set; }

        public Task<CompanyLookupResult?> FindByCuiAsync(string cui, CancellationToken cancellationToken = default) => Task.FromResult(Result);
    }

    private sealed class PlainSecrets : Application.Abstractions.Security.ISecretProtector
    {
        public string Protect(string plainText) => plainText;

        public string Unprotect(string protectedText) => protectedText;
    }

    private sealed class PlainMjml : IMjmlRenderer
    {
        public string Render(string mjml) => mjml;
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
