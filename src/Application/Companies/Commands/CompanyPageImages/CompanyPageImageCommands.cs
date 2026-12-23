using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Companies.Page;
using Domain.Companies;
using Microsoft.EntityFrameworkCore;
using SharedKernel;

namespace Application.Companies.Commands.CompanyPageImages;

/// <summary>
/// Adaugă o fotografie în biblioteca site-ului. Întoarce biblioteca întreagă.
/// </summary>
/// <remarks>
/// Nu trimite pagina la verificare: fotografia nu se vede nicăieri până n-o pune omul într-un bloc și
/// nu salvează.
/// </remarks>
public sealed record UploadCompanyPageImageCommand(Stream FileStream, string ContentType) : ICommand<IReadOnlyList<string>>;

/// <summary>Scoate o fotografie din bibliotecă, dacă nu e folosită în pagină.</summary>
#pragma warning disable CA1054, CA1056
public sealed record DeleteCompanyPageImageCommand(string Url) : ICommand<IReadOnlyList<string>>;
#pragma warning restore CA1054, CA1056

internal sealed class UploadCompanyPageImageCommandHandler(IApplicationDbContext context, IUserContext userContext)
    : ICommandHandler<UploadCompanyPageImageCommand, IReadOnlyList<string>>
{
    public const int MaxImages = 40;
    private const long MaxSizeBytes = 5 * 1024 * 1024;

    // Fără SVG, ca la cover: servit de pe domeniul nostru, ar putea conține script.
    private static readonly Dictionary<string, string> AllowedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["image/png"] = ".png",
        ["image/jpeg"] = ".jpg",
        ["image/webp"] = ".webp",
    };

    public async Task<Result<IReadOnlyList<string>>> Handle(UploadCompanyPageImageCommand command, CancellationToken cancellationToken)
    {
        if (!AllowedTypes.TryGetValue(command.ContentType, out string? extension))
        {
            return Problem("CompanyPageImage.InvalidType", "Format acceptat: PNG, JPG sau WEBP.");
        }

        if (command.FileStream.Length > MaxSizeBytes)
        {
            return Problem("CompanyPageImage.TooLarge", "Fișierul depășește 5 MB.");
        }

        CompanyProfile? profile = await context.CompanyProfiles
            .SingleOrDefaultAsync(p => p.UserId == userContext.UserId, cancellationToken);
        if (profile is null)
        {
            return Problem("CompanyPageImage.NoProfile", "Salvează întâi datele firmei, apoi încarcă fotografia.");
        }

        if (profile.PageContent.Images.Count >= MaxImages)
        {
            return Problem("CompanyPageImage.TooMany", $"Poți avea cel mult {MaxImages} de fotografii. Șterge una nefolosită.");
        }

        string directory = Path.Combine("uploads", "companies");
        Directory.CreateDirectory(directory);
        string name = $"{Guid.NewGuid()}{extension}";
        command.FileStream.Seek(0, SeekOrigin.Begin);
        await using (FileStream target = File.Create(Path.Combine(directory, name)))
        {
            await command.FileStream.CopyToAsync(target, cancellationToken);
        }

        profile.PageContent.Images.Add($"/uploads/companies/{name}");
        await context.SaveChangesAsync(cancellationToken);
        return Result.Success<IReadOnlyList<string>>(profile.PageContent.Images);
    }

    private static Result<IReadOnlyList<string>> Problem(string code, string message) =>
        Result.Failure<IReadOnlyList<string>>(Error.Problem(code, message));
}

internal sealed class DeleteCompanyPageImageCommandHandler(IApplicationDbContext context, IUserContext userContext)
    : ICommandHandler<DeleteCompanyPageImageCommand, IReadOnlyList<string>>
{
    public async Task<Result<IReadOnlyList<string>>> Handle(DeleteCompanyPageImageCommand command, CancellationToken cancellationToken)
    {
        CompanyProfile? profile = await context.CompanyProfiles
            .SingleOrDefaultAsync(p => p.UserId == userContext.UserId, cancellationToken);
        if (profile is null || !profile.PageContent.Images.Contains(command.Url))
        {
            // Ce nu există e deja șters; o adresă străină nu ajunge niciodată la fișiere.
            return Result.Success<IReadOnlyList<string>>(profile?.PageContent.Images ?? []);
        }

        if (CompanySiteSanitizer.ImagesOf(profile.PageContent.Site)
            .Concat(CompanySiteSanitizer.ImagesOf(profile.PublishedPage.Content.Site))
            .Contains(command.Url))
        {
            return Result.Failure<IReadOnlyList<string>>(Error.Problem(
                "CompanyPageImage.InUse",
                "Fotografia e folosită în pagină. Scoate-o întâi din bloc și salvează."));
        }

        profile.PageContent.Images.Remove(command.Url);
        await context.SaveChangesAsync(cancellationToken);
        CompanyUploads.DeleteIfOurs(command.Url);
        return Result.Success<IReadOnlyList<string>>(profile.PageContent.Images);
    }
}
