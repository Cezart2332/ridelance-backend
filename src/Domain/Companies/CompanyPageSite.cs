namespace Domain.Companies;

/// <summary>
/// Site-ul construit de firmă: blocurile, în ordinea lor, și stilul în care se desenează.
/// </summary>
/// <remarks>
/// Lipsa lui (<c>null</c> pe <see cref="CompanyPageContent.Site"/>) înseamnă o pagină de dinainte de
/// constructor: se afișează cu aranjamentul clasic.
///
/// Stă în același jsonb cu restul conținutului, deci trece fără nimic în plus prin ciornă, verificare
/// și copia aprobată.
/// </remarks>
public sealed class CompanyPageSite
{
    /// <summary>Template-ul de la care s-a pornit; <c>zero</c> când firma a început de la o pagină goală.</summary>
    public string Template { get; set; } = "clasic";

    public CompanyPageStyle Style { get; set; } = new();

    public List<CompanyPageBlock> Blocks { get; set; } = [];
}

/// <summary>Cum arată tot site-ul, în afara culorilor. Fiecare valoare e o cheie cunoscută de frontend.</summary>
/// <remarks>
/// Serverul verifică doar forma cheii, nu și lista: valorile ajung numai în nume de clase CSS, iar o
/// cheie necunoscută se afișează ca varianta implicită. Listele stau în <c>src/components/company/site/style.ts</c>.
/// </remarks>
public sealed class CompanyPageStyle
{
    public string Font { get; set; } = "expresiv";
    public string Corners { get; set; } = "rotunjit";
    public string Buttons { get; set; } = "colt";
    public string Cards { get; set; } = "contur";
    public string Spacing { get; set; } = "normal";
    public string Width { get; set; } = "lat";
    public string Titles { get; set; } = "simplu";
    public string Align { get; set; } = "stanga";
    public string Nav { get; set; } = "bara";
    public string Pattern { get; set; } = "fara";
}

/// <summary>
/// Un bloc al site-ului.
/// </summary>
/// <remarks>
/// Blocurile din <see cref="CompanyPageBlocks.Bound"/> își iau conținutul din câmpurile paginii
/// (descriere, avantaje, program, locație), nu de aici: o singură sursă pentru textul pe care îl
/// citesc și Google, și administrarea. Restul au conținutul în ele.
/// </remarks>
public sealed class CompanyPageBlock
{
    /// <summary>Unic în pagină; e și ancora din adresă.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Din <see cref="CompanyPageBlocks.All"/>.</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Aranjamentul blocului.</summary>
    public string Variant { get; set; } = string.Empty;

    /// <summary>Fundalul benzii: <c>fara</c>, <c>suprafata</c>, <c>accent</c>, <c>contrast</c>.</summary>
    public string Tone { get; set; } = "fara";

    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;

    /// <summary>Doar imagini din biblioteca firmei (<see cref="CompanyPageContent.Images"/>).</summary>
#pragma warning disable CA1056
    public string? ImageUrl { get; set; }

    public string ButtonLabel { get; set; } = string.Empty;

    /// <summary>Din <see cref="CompanyPageBlocks.ButtonTargets"/>.</summary>
    public string ButtonTarget { get; set; } = string.Empty;

    /// <summary>Adresa, când <see cref="ButtonTarget"/> e <c>link</c>. Numai https.</summary>
    public string? ButtonUrl { get; set; }
#pragma warning restore CA1056

    public List<CompanyPageBlockItem> Items { get; set; } = [];

    /// <summary>Ascuns de firmă: rămâne în editor, nu ajunge în versiunea publicată.</summary>
    public bool Hidden { get; set; }
}

/// <summary>Un element dintr-un bloc: o cifră, un pas, un tarif, o recenzie sau o fotografie.</summary>
public sealed class CompanyPageBlockItem
{
    public string Title { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
#pragma warning disable CA1056
    public string? ImageUrl { get; set; }
#pragma warning restore CA1056
}

/// <summary>Tipurile de blocuri. Sincronizate cu <c>src/components/company/site/blocks.ts</c>.</summary>
public static class CompanyPageBlocks
{
    /// <summary>Apar cel mult o dată: conținutul lor e un câmp al paginii.</summary>
    public static readonly IReadOnlySet<string> Bound = new HashSet<string>(StringComparer.Ordinal)
    {
        "hero", CompanyPageSections.About, CompanyPageSections.Highlights, "flota",
        CompanyPageSections.Schedule, CompanyPageSections.Faq, CompanyPageSections.Location, "contact",
    };

    /// <summary>Scrise liber, oricâte.</summary>
    public static readonly IReadOnlySet<string> Free = new HashSet<string>(StringComparer.Ordinal)
    {
        "text", "galerie", "cifre", "pasi", "recenzii", "tarife", "banner",
    };

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(Bound.Concat(Free), StringComparer.Ordinal);

    public static readonly IReadOnlySet<string> ButtonTargets = new HashSet<string>(StringComparer.Ordinal)
    {
        "flota", "contact", "locatie", "telefon", "whatsapp", "link",
    };
}
