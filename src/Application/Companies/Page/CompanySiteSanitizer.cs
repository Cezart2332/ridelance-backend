using System.Text.RegularExpressions;
using Domain.Companies;
using SharedKernel;

namespace Application.Companies.Page;

/// <summary>
/// Curăță blocurile și stilul site-ului construit de firmă.
/// </summary>
/// <remarks>
/// Aceeași împărțire ca în <see cref="CompanyPageSanitizer"/>: ce e greșeală de client se repară
/// tăcut, ce ar pierde munca omului (prea multe blocuri, o adresă care nu e https) se refuză cu mesaj.
/// </remarks>
internal static partial class CompanySiteSanitizer
{
    public const int MaxBlocks = 24;
    public const int MaxItems = 12;

    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex Key();

    /// <param name="site">Site-ul trimis de editor.</param>
    /// <param name="images">
    /// Biblioteca firmei. O imagine din afara ei se scoate: altfel pagina ar putea arăta fișierul
    /// altei firme sau o adresă de pe alt server, pe care n-o mai putem verifica după aprobare.
    /// </param>
    public static Result<CompanyPageSite> Sanitize(CompanyPageSite site, IReadOnlyCollection<string> images)
    {
        List<CompanyPageBlock> blocks = site.Blocks ?? [];
        if (blocks.Count == 0)
        {
            return Problem("CompanyPage.EmptySite", "Adaugă cel puțin un bloc în pagină.");
        }

        if (blocks.Count > MaxBlocks)
        {
            return Problem("CompanyPage.TooManyBlocks", $"Poți avea cel mult {MaxBlocks} de blocuri.");
        }

        CompanyPageStyle style = site.Style ?? new CompanyPageStyle();
        var fallback = new CompanyPageStyle();
        var clean = new CompanyPageSite
        {
            Template = KeyOr(site.Template, "clasic"),
            Style = new CompanyPageStyle
            {
                Font = KeyOr(style.Font, fallback.Font),
                Corners = KeyOr(style.Corners, fallback.Corners),
                Buttons = KeyOr(style.Buttons, fallback.Buttons),
                Cards = KeyOr(style.Cards, fallback.Cards),
                Spacing = KeyOr(style.Spacing, fallback.Spacing),
                Width = KeyOr(style.Width, fallback.Width),
                Titles = KeyOr(style.Titles, fallback.Titles),
                Align = KeyOr(style.Align, fallback.Align),
                Nav = KeyOr(style.Nav, fallback.Nav),
                Pattern = KeyOr(style.Pattern, fallback.Pattern),
            },
        };

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (CompanyPageBlock block in blocks)
        {
            string type = block.Type ?? string.Empty;
            bool bound = CompanyPageBlocks.Bound.Contains(type);
            if (!CompanyPageBlocks.All.Contains(type) || bound && !ids.Add(type))
            {
                continue;
            }

            if ((block.Items?.Count ?? 0) > MaxItems)
            {
                return Problem("CompanyPage.TooManyItems", $"Poți avea cel mult {MaxItems} elemente într-un bloc.");
            }

            string target = CompanyPageBlocks.ButtonTargets.Contains(block.ButtonTarget ?? string.Empty) ? block.ButtonTarget! : string.Empty;
            string? url = null;
            if (target == "link")
            {
                url = CompanyPageSanitizer.CleanText(block.ButtonUrl, 300);
                if (url is not null && !IsHttps(url))
                {
                    return Problem("CompanyPage.InvalidLink", "Adresa butonului trebuie să înceapă cu https://.");
                }
            }

            clean.Blocks.Add(new CompanyPageBlock
            {
                Id = bound ? type : FreeId(block.Id, type, ids),
                Type = type,
                Variant = KeyOr(block.Variant, string.Empty),
                Tone = KeyOr(block.Tone, "fara"),
                Title = Line(block.Title, 120),
                Text = CompanyPageSanitizer.CleanText(block.Text, 2000) ?? string.Empty,
                ImageUrl = Owned(block.ImageUrl, images),
                ButtonLabel = Line(block.ButtonLabel, 40),
                ButtonTarget = target,
                ButtonUrl = url,
                Items = [.. (block.Items ?? [])
                    .Select(item => new CompanyPageBlockItem
                    {
                        Title = Line(item.Title, 120),
                        Text = CompanyPageSanitizer.CleanText(item.Text, 600) ?? string.Empty,
                        Value = Line(item.Value, 40),
                        ImageUrl = Owned(item.ImageUrl, images),
                    })
                    .Where(item => item.Title.Length + item.Text.Length + item.Value.Length > 0 || item.ImageUrl is not null)],
                Hidden = block.Hidden,
            });
        }

        return clean.Blocks.Count == 0
            ? Problem("CompanyPage.EmptySite", "Adaugă cel puțin un bloc în pagină.")
            : Result.Success(clean);
    }

    /// <summary>Imaginile folosite de un site, ca să nu se șteargă din bibliotecă una care se vede.</summary>
    public static IEnumerable<string> ImagesOf(CompanyPageSite? site) =>
        (site?.Blocks ?? []).SelectMany(b => b.Items.Select(i => i.ImageUrl).Append(b.ImageUrl)).OfType<string>();

    private static string FreeId(string? id, string type, HashSet<string> taken)
    {
        // Numele tipurilor legate sunt rezervate: „contact” e ancora blocului de contact.
        if (id is { Length: <= 40 } && Key().IsMatch(id) && !CompanyPageBlocks.Bound.Contains(id) && taken.Add(id))
        {
            return id;
        }

        int number = 1;
        while (!taken.Add($"{type}-{number}"))
        {
            number++;
        }

        return $"{type}-{number}";
    }

    private static string KeyOr(string? value, string fallback) =>
        value is { Length: > 0 and <= 24 } && Key().IsMatch(value) ? value : fallback;

    private static string Line(string? value, int maxLength) =>
        (CompanyPageSanitizer.CleanText(value, maxLength) ?? string.Empty).Replace('\n', ' ');

    private static string? Owned(string? url, IReadOnlyCollection<string> images) =>
        url is not null && images.Contains(url) ? url : null;

    private static bool IsHttps(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? parsed) && parsed.Scheme == Uri.UriSchemeHttps;

    private static Result<CompanyPageSite> Problem(string code, string message) =>
        Result.Failure<CompanyPageSite>(Error.Problem(code, message));
}
