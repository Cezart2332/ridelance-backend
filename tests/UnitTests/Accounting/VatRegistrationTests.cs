using System.Text;
using Application.Abstractions.Anaf;
using Application.Abstractions.Authentication;
using Application.Accounting;
using Application.Accounting.Contracts;
using Application.Accounting.Declarations;
using Application.Accounting.Months;
using Application.Accounting.Pfas;
using Application.Accounting.VatRegistration;
using Domain.Accounting;
using Domain.Documents;
using Domain.PfaRegistrations;
using Domain.Users;
using Infrastructure.Accounting.Anaf;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>
/// Cererea D700 pentru codul de TVA art. 317: generată din datele PFA-ului când clientul răspunde
/// „Nu” în onboarding, verificată cu validatorul ANAF, aprobată de contabil, închisă cu codul primit.
/// </summary>
public sealed class VatRegistrationTests : IDisposable
{
    /// <summary>XML-ul trecut de validatorul ANAF oficial (D700Validator J5.0.3), cu PDF generat.</summary>
    private const string AcceptedByAnaf =
        """<D700 xmlns="mfp:anaf:dgti:d700:declaratie:v4" an="2026" luna="9" nume_decl="POPESCU" pren_decl="ION" func_decl="TITULAR" totalPlata_A="1" felD="2" cif="12345674" den="POPESCU ION PFA" dec_inreg="070" Bifa_III="0" Bifa_A="0" Bifa_B="1" Bifa_C="0" Bifa_D="0" Bifa_E="0" Bifa_F="0" Bifa_G="0" Bifa_B1="0" Bifa_B2="0" Bifa_B3="0" Bifa_B4="0" Bifa_B5="0" Bifa_B6="1" Bifa_B7="0" Bifa_B8="0" Bifa_6b="1" Bifa_6b_abc="1" Bifa1_6b="1" Bifa_6b_inreg="3" />""";

    private readonly ApplicationDbContext _db = new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
        new Events());

    private readonly MemoryFiles _files = new();
    private readonly FakeAnafValidator _anaf = new();
    private readonly Guid _accountant = Guid.NewGuid();
    private readonly Guid _pfa;
    private readonly Guid _mandate;

    public VatRegistrationTests()
    {
        _db.Users.Add(new User { Id = _accountant, Email = "contabil@ridelance.ro", FirstName = "Contabil", LastName = "RIDElance", Role = UserRole.Contabil });
        var user = new User { Id = Guid.NewGuid(), Email = "ion@ridelance.ro", FirstName = "Ion", LastName = "Popescu", Role = UserRole.Client };
        var pfa = new PfaRegistration
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            User = user,
            FullName = "Ion Popescu",
            LegalName = "POPESCU ION PFA",
            Cui = "12345674",
            AssignedContabilId = _accountant,
        };
        _pfa = pfa.Id;
        _db.PfaRegistrations.Add(pfa);
        _db.PfaFiscalProfiles.Add(new PfaFiscalProfile
        {
            Id = Guid.NewGuid(),
            PfaRegistrationId = pfa.Id,
            VatAnswer = VatAnswer.No,
            VatRegistrationKind = VatRegistrationKind.None,
            SpecialVatCodeStatus = PfaSpecialVatCodeStatus.No,
        });
        _db.AnafDeclarationSchemas.Add(new AnafDeclarationSchema
        {
            Id = Guid.NewGuid(),
            DeclarationType = DeclarationType.D100,
            Version = "v2-20220224",
            ValidatorVersion = "2026-09",
            ValidFrom = new DateOnly(2025, 1, 1),
        });
        _db.SaveChanges();
        _mandate = AnafMandateTestData.SeedAsync(_db, _files, pfa.Id, user.Id).GetAwaiter().GetResult();
    }

    public void Dispose() => _db.Dispose();

    /// <summary>Secțiunea III: împuternicitul RIDElance, cu actul lui, iar declarantul e tot el.</summary>
    [Fact]
    public async Task The_request_is_filed_by_the_ridelance_representative()
    {
        VatRegistrationRequest request = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;

        System.Xml.Linq.XElement root = System.Xml.Linq.XDocument.Parse(Xml(request)).Root!;
        string? Value(string name) => (string?)root.Attribute(name);
        // Repr1 = 1 e „împuternicit” în PDF-ul ANAF (2 bifează „reprezentant legal”).
        (Value("Bifa_III"), Value("Repr1")).ShouldBe(("1", "1"));
        (Value("nume_decl"), Value("pren_decl"), Value("func_decl")).ShouldBe(("Ionescu", "Maria", "IMPUTERNICIT"));
        (Value("nr_actR"), Value("data_actR")).ShouldBe(("123", "01.09.2026"));
        (Value("denR"), Value("cifR")).ShouldBe(("Ionescu Maria", "2800101410015"));
        Value("adresaR").ShouldBe("Str. Exemplu nr. 1, Bucuresti, sector 1");
        (Value("telR"), Value("emailR")).ShouldBe(("0722123456", "maria@ridelance.ro"));
        // PFA-ul rămâne contribuabilul.
        (Value("cif"), Value("den")).ShouldBe(("12345674", "POPESCU ION PFA"));
    }

    /// <summary>Împuternicirea semnată pleacă la validator ca arhivă atașată declarației.</summary>
    [Fact]
    public async Task The_signed_mandate_is_attached_to_the_declaration()
    {
        VatRegistrationRequest request = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;

        (await Service().ValidateAsync(request.Id, _accountant, CancellationToken.None)).Value.Status.ShouldBe(VatRegistrationStatus.ReadyForReview);

        using var archive = new System.IO.Compression.ZipArchive(new MemoryStream(_anaf.Attachments.ShouldHaveSingleItem()));
        System.IO.Compression.ZipArchiveEntry entry = archive.Entries.ShouldHaveSingleItem();
        entry.Name.ShouldBe(AnafMandateTestData.FileName);
        using var content = new MemoryStream();
        await using Stream opened = await entry.OpenAsync();
        await opened.CopyToAsync(content);
        content.ToArray().ShouldBe(AnafMandateTestData.Pdf);
    }

    /// <summary>Declarațiile lunare: tot împuternicitul, dar cine e pe PFAlone și le depune singur rămâne titular.</summary>
    [Fact]
    public async Task Monthly_declarations_are_filed_by_the_representative_except_for_self_managed_pfas()
    {
        var files = new DeclarationFiles(_db, new AnafDeclarationXmlService(), _files, new PlainSecrets(), AnafMandateTestData.Mandatar());

        Application.Abstractions.Anaf.AnafTaxpayer full = (await files.DeclarantAsync(_pfa, CancellationToken.None))!;
        (full.DeclarantLastName, full.DeclarantFirstName, full.DeclarantFunction).ShouldBe(("Ionescu", "Maria", "IMPUTERNICIT"));
        full.Representative!.Cif.ShouldBe("2800101410015");
        (full.Cui, full.Name).ShouldBe(("12345674", "POPESCU ION PFA"));
        full.NoteWith(null).ShouldBeNull();

        OnboardingSignatureDocument slot = await _db.OnboardingSignatureDocuments.SingleAsync(d => d.DocumentId == _mandate);
        _db.OnboardingSignatureDocuments.Remove(slot);
        await _db.SaveChangesAsync();
        Application.Abstractions.Anaf.AnafTaxpayer withoutAct = (await files.DeclarantAsync(_pfa, CancellationToken.None))!;
        withoutAct.DeclarantFunction.ShouldBe("TITULAR");
        withoutAct.Representative.ShouldBeNull();
        withoutAct.NoteWith("Corecție.").ShouldBe(
            "Corecție. Generată pe titular. Pentru depunerea prin împuternicit: lipsesc împuternicirea ANAF a clientului (nu a fost generată).");

        Guid userId = await _db.PfaRegistrations.Where(p => p.Id == _pfa).Select(p => p.UserId).SingleAsync();
        _db.UserSubscriptions.Add(new Domain.Payments.UserSubscription
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Plan = Domain.Payments.SubscriptionPlan.PfaAlone,
            Status = Domain.Payments.SubscriptionStatus.Active,
        });
        await _db.SaveChangesAsync();
        Application.Abstractions.Anaf.AnafTaxpayer alone = (await files.DeclarantAsync(_pfa, CancellationToken.None))!;
        alone.DeclarantFunction.ShouldBe("TITULAR");
        alone.MissingMandate.ShouldBeNull();
    }

    /// <summary>Semnătura clientului nu ține cererea pe loc; doar lipsa împuternicirii o oprește.</summary>
    [Fact]
    public async Task An_unsigned_mandate_does_not_block_the_request_but_a_missing_one_does()
    {
        OnboardingSignatureDocument slot = await _db.OnboardingSignatureDocuments.SingleAsync(d => d.DocumentId == _mandate);
        slot.IsSigned = false;
        slot.SignedAtUtc = null;
        await _db.SaveChangesAsync();

        VatRegistrationRequest unsigned = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;
        (unsigned.Status, unsigned.MissingData).ShouldBe((VatRegistrationStatus.Generated, (string?)null));
        Xml(unsigned).ShouldContain("nr_actR=\"123\"");

        _db.OnboardingSignatureDocuments.Remove(slot);
        await _db.SaveChangesAsync();
        // Fără împuternicire deloc, cererea tot se generează: pe titular, cu nota despre ce lipsește.
        VatRegistrationRequest missing = (await Service().GenerateAsync(_pfa, null, CancellationToken.None)).Value;
        (missing.Status, missing.MissingData).ShouldBe((VatRegistrationStatus.Generated,
            (string?)"Generată pe titular. Pentru depunerea prin împuternicit: lipsesc împuternicirea ANAF a clientului (nu a fost generată)."));
        string onHolder = Xml(missing);
        onHolder.ShouldContain("Bifa_III=\"0\"");
        onHolder.ShouldContain("func_decl=\"TITULAR\"");
        onHolder.ShouldNotContain("Repr1");
    }

    /// <summary>Datele împuternicitului vin din configurarea serverului; cele lipsă sunt numite cu variabila lor.</summary>
    [Fact]
    public async Task Missing_representative_settings_are_named()
    {
        IOptions<Application.PfaRegistrations.Onboarding.AnafMandate.AnafMandatarOptions> options = AnafMandateTestData.Mandatar();
        options.Value.LastName = null;
        options.Value.Cnp = " ";
        options.Value.Phone = "0722";
        var files = new DeclarationFiles(_db, new AnafDeclarationXmlService(), _files, new PlainSecrets(), AnafMandateTestData.Mandatar());
        var settings = new UpdatePfaSettingsCommandHandler(_db, new FixedUser(_accountant), Options.Create(new AccountingOptions()));
        var service = new VatRegistrationService(_db, files, new D700Xml(), _anaf, settings, options);

        VatRegistrationRequest waiting = (await service.EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;

        // Nu oprește nimic: cererea iese pe titular și spune ce variabile lipsesc.
        waiting.Status.ShouldBe(VatRegistrationStatus.Generated);
        waiting.MissingData.ShouldBe(
            "Generată pe titular. Pentru depunerea prin împuternicit: lipsesc numele împuternicitului (ANAF_MANDATAR_LAST_NAME); " +
            "CNP-ul împuternicitului (ANAF_MANDATAR_CNP); telefonul împuternicitului trebuie să aibă 10 cifre (ANAF_MANDATAR_PHONE).");
    }

    [Theory]
    [InlineData("ANAF-000123", "123")]
    [InlineData("ANAF-000001", "1")]
    [InlineData("12/2026", "12/2026")]
    [InlineData("IMPUTERNICIRE-FARA-NUMAR", "FARA-NUMAR")]
    public void The_act_number_is_the_plain_number_of_the_mandate(string label, string expected) =>
        VatRegistrationService.ActNumber(label).ShouldBe(expected);

    [Fact]
    public void The_xml_is_the_one_accepted_by_the_ANAF_validator()
    {
        byte[] xml = new D700Xml().Build(new D700Content("2026-09", "12345674", "POPESCU ION PFA", "Popescu", "Ion", "TITULAR"));

        System.Xml.Linq.XElement built = System.Xml.Linq.XDocument.Parse(Encoding.UTF8.GetString(xml)).Root!;
        var accepted = System.Xml.Linq.XElement.Parse(AcceptedByAnaf);
        built.Name.ShouldBe(accepted.Name);
        built.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => $"{a.Name.LocalName}={a.Value.ToUpperInvariant()}")
            .ShouldBe(accepted.Attributes().Where(a => !a.IsNamespaceDeclaration).Select(a => $"{a.Name.LocalName}={a.Value}"));
    }

    [Fact]
    public async Task F01_F02_No_generates_the_D700_from_the_pfa_data_once()
    {
        VatRegistrationRequest request = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;

        request.Status.ShouldBe(VatRegistrationStatus.Generated);
        string xml = Xml(request);
        xml.ShouldContain("cif=\"12345674\"");
        xml.ShouldContain("den=\"POPESCU ION PFA\"");
        xml.ShouldContain("Bifa_6b_inreg=\"3\"");

        VatRegistrationRequest again = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;
        again.Id.ShouldBe(request.Id);
        again.XmlDocumentId.ShouldBe(request.XmlDocumentId);
        (await _db.VatRegistrationRequests.CountAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task Without_a_cui_it_waits_and_generates_once_the_cui_exists()
    {
        PfaRegistration pfa = await _db.PfaRegistrations.SingleAsync(p => p.Id == _pfa);
        pfa.Cui = null;
        await _db.SaveChangesAsync();

        VatRegistrationRequest waiting = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;
        waiting.Status.ShouldBe(VatRegistrationStatus.WaitingForData);
        waiting.MissingData.ShouldBe("Lipsește CUI-ul PFA-ului.");
        waiting.XmlDocumentId.ShouldBeNull();

        pfa.Cui = "12345674";
        await _db.SaveChangesAsync();
        VatRegistrationRequest generated = (await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value;
        generated.Id.ShouldBe(waiting.Id);
        generated.Status.ShouldBe(VatRegistrationStatus.Generated);
        generated.MissingData.ShouldBeNull();
    }

    [Fact]
    public async Task F03_TheCodeIsActiveOnlyAfterSubmissionAndTheFiscalVectorProof()
    {
        VatRegistrationService service = Service();
        Guid id = (await service.EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value.Id;

        VatRegistrationRequest validated = (await service.ValidateAsync(id, _accountant, CancellationToken.None)).Value;
        validated.Status.ShouldBe(VatRegistrationStatus.ReadyForReview);
        validated.PdfDocumentId.ShouldNotBeNull();
        _anaf.OtherCalls.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            call => call.Type.ShouldBe("D700"),
            call => call.Version.ShouldBe("2026-09"));

        (await service.TransitionAsync(id, VatRegistrationStatus.Approved, null, _accountant, CancellationToken.None)).Value.Status.ShouldBe(VatRegistrationStatus.Approved);
        (await service.GenerateAsync(_pfa, _accountant, CancellationToken.None)).Error.ShouldBe(VatRegistrationErrors.Locked);
        var certificate = new VatCertificateFile("certificat.pdf", "application/pdf", "%PDF-1.4 certificat"u8.ToArray());

        // F03: nu înainte de depunere și nu fără dovada din vectorul fiscal.
        (await service.RegisterAsync(id, "RO12345674", new DateOnly(2026, 10, 1), certificate, _accountant, CancellationToken.None))
            .Error.Code.ShouldBe("VatRegistration.WrongStatus");
        (await service.TransitionAsync(id, VatRegistrationStatus.Submitted, null, _accountant, CancellationToken.None)).Value.Status.ShouldBe(VatRegistrationStatus.Submitted);
        (await service.RegisterAsync(id, "RO12345674", new DateOnly(2026, 10, 1), null, _accountant, CancellationToken.None))
            .Error.ShouldBe(VatRegistrationErrors.CertificateRequired);

        VatRegistrationRequest registered = (await service.RegisterAsync(id, "ro 1234 5674", new DateOnly(2026, 10, 1), certificate, _accountant, CancellationToken.None)).Value;
        registered.Status.ShouldBe(VatRegistrationStatus.Registered);
        registered.VatCode.ShouldBe("RO12345674");

        PfaAccountingSetting code = await _db.PfaAccountingSettings.SingleAsync(s => s.PfaRegistrationId == _pfa && s.Key == PfaAccountingSettingKeys.Art317VatCode);
        code.ValueJson.ShouldBe("\"RO12345674\"");
        code.ValidFrom.ShouldBe(new DateOnly(2026, 10, 1));
        (await _db.PfaAccountingSettings.SingleAsync(s => s.PfaRegistrationId == _pfa && s.Key == PfaAccountingSettingKeys.Art317)).ValueJson.ShouldBe("true");

        PfaFiscalProfile profile = await _db.PfaFiscalProfiles.SingleAsync(p => p.PfaRegistrationId == _pfa);
        profile.SpecialVatCodeStatus.ShouldBe(PfaSpecialVatCodeStatus.Yes);
        profile.VatRegistrationKind.ShouldBe(VatRegistrationKind.SpecialArticle317);
        profile.SpecialVatCodeDocumentId.ShouldBe(registered.CertificateDocumentId);
        (await _db.Documents.SingleAsync(d => d.Id == registered.CertificateDocumentId)).Category.ShouldBe(DocumentCategory.CertificatTvaIntracomunitar);
    }

    [Fact]
    public async Task Anaf_errors_fail_the_validation_and_a_rejection_needs_a_reason()
    {
        VatRegistrationService service = Service();
        Guid id = (await service.EnsureRequestedAsync(_pfa, null, CancellationToken.None)).Value.Id;
        _anaf.RespondOther = (_, _) => new AnafValidatorResult(false, [new AnafValidatorMessage("R7.2", "CUI invalid", "cif", null)], [], "E", null, 900, "test");

        VatRegistrationRequest failed = (await service.ValidateAsync(id, _accountant, CancellationToken.None)).Value;
        failed.Status.ShouldBe(VatRegistrationStatus.ValidationFailed);
        failed.PdfDocumentId.ShouldBeNull();
        failed.ValidationJson!.ShouldContain("cif: CUI invalid");
        (await service.TransitionAsync(id, VatRegistrationStatus.Approved, null, _accountant, CancellationToken.None)).IsFailure.ShouldBeTrue();

        (await service.TransitionAsync(id, VatRegistrationStatus.Rejected, " ", _accountant, CancellationToken.None)).Error.ShouldBe(VatRegistrationErrors.ReasonRequired);
        VatRegistrationRequest rejected = (await service.TransitionAsync(id, VatRegistrationStatus.Rejected, "Nume greșit", _accountant, CancellationToken.None)).Value;
        rejected.RejectionReason.ShouldBe("Nume greșit");

        // Respinsă: se regenerează din datele corectate.
        (await service.GenerateAsync(_pfa, _accountant, CancellationToken.None)).Value.Status.ShouldBe(VatRegistrationStatus.Generated);
    }

    [Fact]
    public async Task The_list_shows_the_latest_request_of_the_accountants_clients()
    {
        await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None);

        IReadOnlyList<VatRegistrationDto> mine = (await new ListVatRegistrationsQueryHandler(_db, new FixedUser(_accountant))
            .Handle(new ListVatRegistrationsQuery(), CancellationToken.None)).Value;
        VatRegistrationDto row = mine.ShouldHaveSingleItem();
        row.ClientName.ShouldBe("POPESCU ION PFA");
        row.Status.ShouldBe(VatRegistrationStatus.Generated);
        row.HasXml.ShouldBeTrue();

        var other = Guid.NewGuid();
        _db.Users.Add(new User { Id = other, Email = "alt@ridelance.ro", FirstName = "Alt", LastName = "Contabil", Role = UserRole.Contabil });
        await _db.SaveChangesAsync();
        (await new ListVatRegistrationsQueryHandler(_db, new FixedUser(other)).Handle(new ListVatRegistrationsQuery(), CancellationToken.None)).Value.ShouldBeEmpty();
    }

    /// <summary>F04: procesarea lunii pe un PFA fără art. 317 activ oprește D301/D390 și creează task-ul D700.</summary>
    [Fact]
    public async Task F04_ProcessingAMonthWithoutArt317CreatesTheD700Task()
    {
        _db.PfaAccountingEngagements.Add(new PfaAccountingEngagement { Id = Guid.NewGuid(), PfaRegistrationId = _pfa, StartDate = new DateOnly(2026, 1, 1), Status = EngagementStatus.Active });
        _db.TaxRules.AddRange(Application.Accounting.Tax.TaxRuleSeed.Rules);
        await _db.SaveChangesAsync();
        var files = new DeclarationFiles(_db, new AnafDeclarationXmlService(), _files, new PlainSecrets(), AnafMandateTestData.Mandatar());
        var validator = new DeclarationValidator(_db, new AnafDeclarationXmlService(), _anaf, files, Options.Create(new AccountingOptions()));

        JobRef job = (await new StartMonthJobCommandHandler(_db, new FixedUser(_accountant))
            .Handle(new StartMonthJobCommand(BackgroundJobType.ProcessPeriod, "2026-09", _pfa), CancellationToken.None)).Value;
        (await new RunMonthJobCommandHandler(_db, new NoExtraction(), files, validator, Service()).Handle(new RunMonthJobCommand(job.JobId), CancellationToken.None))
            .IsSuccess.ShouldBeTrue();

        (await _db.PfaMonthChecks.SingleAsync()).ReasonsJson.ShouldContain("art. 317");
        (await _db.VatRegistrationRequests.SingleAsync(r => r.PfaRegistrationId == _pfa)).Status.ShouldBe(VatRegistrationStatus.Generated);
    }

    [Fact]
    public async Task A_pfa_without_a_request_gets_null_not_an_error()
    {
        Result<VatRegistrationDto?> none = await new GetPfaVatRegistrationQueryHandler(_db).Handle(new GetPfaVatRegistrationQuery(_pfa), CancellationToken.None);
        none.IsSuccess.ShouldBeTrue();
        none.Value.ShouldBeNull();

        await Service().EnsureRequestedAsync(_pfa, null, CancellationToken.None);
        (await new GetPfaVatRegistrationQueryHandler(_db).Handle(new GetPfaVatRegistrationQuery(_pfa), CancellationToken.None)).Value!.Status.ShouldBe(VatRegistrationStatus.Generated);
    }

    private sealed class NoExtraction : Application.Abstractions.Messaging.ICommandHandler<Application.Accounting.Documents.RunPlatformDocumentExtractionCommand>
    {
        public Task<Result> Handle(Application.Accounting.Documents.RunPlatformDocumentExtractionCommand command, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Success());
    }

    private VatRegistrationService Service()
    {
        var files = new DeclarationFiles(_db, new AnafDeclarationXmlService(), _files, new PlainSecrets(), AnafMandateTestData.Mandatar());
        var settings = new UpdatePfaSettingsCommandHandler(_db, new FixedUser(_accountant), Options.Create(new AccountingOptions()));
        return new VatRegistrationService(_db, files, new D700Xml(), _anaf, settings, AnafMandateTestData.Mandatar());
    }

    private string Xml(VatRegistrationRequest request)
    {
        Document document = _db.Documents.Single(d => d.Id == request.XmlDocumentId);
        return Encoding.UTF8.GetString(_files.Files[document.EncryptedFilePath]);
    }

    private sealed class FixedUser(Guid id) : IUserContext
    {
        public Guid UserId => id;
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
