using Application.Abstractions.Authentication;
using Application.Companies.Commands.CompanyPageImages;
using Application.Companies.Page;
using Application.Companies.Queries.GetPublicCompany;
using Domain.Companies;
using Infrastructure.Database;
using Infrastructure.DomainEvents;
using Microsoft.EntityFrameworkCore;
using SharedKernel;
using Shouldly;
using Xunit;

namespace UnitTests.Companies;

/// <summary>Site-ul construit bloc cu bloc: ce se salvează, ce se publică și ce nu iese niciodată.</summary>
public sealed class CompanySiteTests
{
    private const string Mine = "/uploads/companies/a.jpg";
    private const string Foreign = "/uploads/companies/b.jpg";

    private static CompanyPageBlock Block(string type, string id = "", string title = "") => new() { Id = id, Type = type, Title = title };

    private static CompanyPageSite Site(params CompanyPageBlock[] blocks) => new() { Template = "zero", Blocks = [.. blocks] };

    private static Result<CompanyPageSite> Clean(params CompanyPageBlock[] blocks) => CompanySiteSanitizer.Sanitize(Site(blocks), [Mine]);

    [Fact]
    public void Blocurile_Isi_Pastreaza_Ordinea_Si_Primesc_Ancore_Unice()
    {
        CompanyPageSite site = Clean(
            Block("text", "text-1", "Unu"), Block("hero", "altceva"), Block("text", "text-1", "Doi"), Block("text", "contact"), Block("contact")).Value;

        site.Blocks.Select(b => b.Id).ShouldBe(["text-1", "hero", "text-2", "text-3", "contact"]);
        site.Blocks.Select(b => b.Title).ShouldBe(["Unu", "", "Doi", "", ""]);
    }

    [Fact]
    public void Blocurile_Necunoscute_Si_Dublurile_Celor_Unice_Se_Scot() =>
        Clean(Block("flota"), Block("script"), Block("flota")).Value.Blocks.Count.ShouldBe(1);

    [Fact]
    public void O_Pagina_Fara_Blocuri_Sau_Cu_Prea_Multe_Se_Refuza()
    {
        Clean().Error.Code.ShouldBe("CompanyPage.EmptySite");
        Clean(Block("script")).Error.Code.ShouldBe("CompanyPage.EmptySite");
        Clean([.. Enumerable.Range(0, 25).Select(_ => Block("text"))]).Error.Code.ShouldBe("CompanyPage.TooManyBlocks");
    }

    [Fact]
    public void Doar_Fotografiile_Firmei_Ajung_In_Pagina()
    {
        CompanyPageBlock gallery = Block("galerie");
        gallery.ImageUrl = "https://alt-server.test/x.jpg";
        gallery.Items = [new() { ImageUrl = Mine }, new() { ImageUrl = Foreign }, new() { ImageUrl = Foreign, Title = "Rămâne textul" }];

        CompanyPageBlock clean = Clean(gallery).Value.Blocks.Single();
        clean.ImageUrl.ShouldBeNull();
        clean.Items.Select(i => (i.ImageUrl, i.Title)).ShouldBe([(Mine, ""), (null, "Rămâne textul")]);
    }

    [Theory]
    [InlineData("https://firma.ro/oferta", true)]
    [InlineData("http://firma.ro", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("firma.ro", false)]
    public void Butonul_Duce_Doar_La_O_Adresa_Https(string address, bool valid)
    {
        CompanyPageBlock banner = Block("banner");
        (banner.ButtonTarget, banner.ButtonUrl) = ("link", address);
        Clean(banner).IsSuccess.ShouldBe(valid);
    }

    [Fact]
    public void Cheile_De_Stil_Stricate_Cad_Pe_Implicit()
    {
        CompanyPageSite site = Site(Block("hero"));
        site.Style.Font = "\"><script>";
        site.Style.Nav = "centrat";
        CompanyPageSite clean = CompanySiteSanitizer.Sanitize(site, []).Value;
        (clean.Style.Font, clean.Style.Nav).ShouldBe(("expresiv", "centrat"));
    }

    /// <summary>Aplicația veche salvează textele fără să știe de blocuri.</summary>
    [Fact]
    public void O_Salvare_Fara_Site_Nu_Sterge_Site_Ul_Si_Nici_Biblioteca()
    {
        var current = new CompanyPageContent { Site = Site(Block("hero")), Images = [Mine] };
        CompanyPageContent clean = CompanyPageSanitizer.SanitizeContent(new CompanyPageContent { Images = [Foreign] }, current).Value;
        clean.Site.ShouldBe(current.Site);
        clean.Images.ShouldBe([Mine]);
    }

    /// <summary>Ce nu mai are bloc în pagină, sau a fost oprit din administrare, nu pleacă nici în răspuns.</summary>
    [Fact]
    public async Task Pagina_Publica_Trimite_Doar_Ce_Se_Vede()
    {
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new Events());
        var profile = new CompanyProfile
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            LegalName = "Tuki Go SRL",
            Slug = "tuki-go",
            PublicDescription = "Text fără bloc.",
            PageContent = new CompanyPageContent
            {
                Faq = [new() { Question = "Î?", Answer = "R." }],
                Site = Site(Block("hero"), Block("intrebari"), Block("text", "text-1", "Oprit"), Block("tarife", "tarife-1", "Tarife")),
            },
        };
        CompanyPageReview.Approve(profile, Guid.NewGuid(), note: null, blockedSections: ["text"]);
        db.CompanyProfiles.Add(profile);
        await db.SaveChangesAsync();

        PublicCompanyDto page = (await new GetPublicCompanyQueryHandler(db).Handle(new GetPublicCompanyQuery("tuki-go"), CancellationToken.None)).Value;

        page.PublicDescription.ShouldBeNull();
        page.Content.Faq.Count.ShouldBe(1);
        page.Content.Site!.Blocks.Select(b => b.Type).ShouldBe(["hero", "intrebari", "tarife"]);
    }

    [Fact]
    public async Task O_Fotografie_Folosita_In_Pagina_Nu_Se_Sterge()
    {
        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, new Events());
        var user = new FixedUser(Guid.NewGuid());
        var photo = new CompanyPageBlock { Id = "text-1", Type = "text", ImageUrl = Mine };
        db.CompanyProfiles.Add(new CompanyProfile
        {
            Id = Guid.NewGuid(), UserId = user.UserId, LegalName = "Tuki Go SRL", Slug = "tuki-go",
            PageContent = new CompanyPageContent { Images = [Mine, "/uploads/companies/nefolosita-test.jpg"], Site = Site(photo) },
        });
        await db.SaveChangesAsync();
        var handler = new DeleteCompanyPageImageCommandHandler(db, user);

        (await handler.Handle(new DeleteCompanyPageImageCommand(Mine), CancellationToken.None)).Error.Code.ShouldBe("CompanyPageImage.InUse");
        (await handler.Handle(new DeleteCompanyPageImageCommand("/uploads/companies/nefolosita-test.jpg"), CancellationToken.None)).Value.ShouldBe([Mine]);
    }

    private sealed class FixedUser(Guid id) : IUserContext
    {
        public Guid UserId => id;
    }

    private sealed class Events : IDomainEventsDispatcher
    {
        public Task DispatchAsync(IEnumerable<IDomainEvent> domainEvents, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    [Fact]
    public void Aprobarea_Publica_O_Copie_Fara_Blocurile_Ascunse_Si_Fara_Biblioteca()
    {
        var hidden = new CompanyPageBlock { Id = "text-1", Type = "text", Title = "Ascuns", Hidden = true };
        var profile = new CompanyProfile
        {
            LegalName = "Tuki Go SRL",
            PageContent = new CompanyPageContent { Site = Site(Block("hero", "hero", "Titlu"), hidden), Images = [Mine] },
        };

        CompanyPageReview.SubmitForReview(profile);
        profile.PageModeration.Status.ShouldBe(CompanyPageReviewStatus.Pending);
        CompanyPageReview.Approve(profile, Guid.NewGuid(), note: null, blockedSections: ["text", "flota"]);
        profile.PageContent.Site!.Blocks[0].Title = "Schimbat după aprobare";

        profile.PageModeration.BlockedSections.ShouldBe(["text"]);
        profile.PublishedPage.Content.Site!.Blocks.Select(b => b.Title).ShouldBe(["Titlu"]);
        profile.PublishedPage.Content.Images.ShouldBeEmpty();
        profile.PageContent.Site.Blocks.Count.ShouldBe(2);
    }
}
