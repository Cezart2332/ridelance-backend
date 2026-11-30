using Application.Abstractions.Anaf;
using Application.Abstractions.Data;
using Application.Accounting.Documents;
using Application.Accounting.Months;
using Application.PfaRegistrations.Onboarding.AnafMandate;
using Domain.Accounting;
using Domain.PfaRegistrations;
using Microsoft.EntityFrameworkCore;

namespace Application.Accounting.Declarations;

/// <summary>Omul RIDElance care depune și împuternicirea clientului care îi dă dreptul.</summary>
internal sealed record AnafMandate(
    string LastName,
    string FirstName,
    AnafRepresentative Representative,
    string ActLabel,
    DateOnly ActDate,
    Guid DocumentId);

/// <summary>
/// Depunerea prin împuternicit, aceeași la toate declarațiile (D700, D100, D301, D390): datele omului
/// RIDElance vin din configurarea serverului (<c>AnafMandatar</c>, aceleași ca pe împuternicire), iar
/// actul din împuternicirea generată la onboarding.
/// </summary>
/// <remarks>
/// Semnătura clientului pe împuternicire NU e o condiție aici: semnarea e alt pas al onboardingului,
/// cu ritmul lui. Dacă lipsesc date, declarația nu așteaptă după ele: iese pe titular, iar ce lipsește
/// se scrie în istoricul ei.
/// </remarks>
internal static class AnafRepresentation
{
    /// <summary>Calitatea în care semnează omul RIDElance.</summary>
    public const string Function = "IMPUTERNICIT";

    /// <summary>Împuternicitul, sau ce lipsește (<c>lipsesc …</c>).</summary>
    public static async Task<(AnafMandate? Mandate, string? Missing)> FindAsync(
        IApplicationDbContext db, AnafMandatarOptions mandatar, Guid pfaId, CancellationToken cancellationToken)
    {
        List<string> missing = [];
        void Require(string? value, string what)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(what);
            }
        }

        Require(mandatar.LastName, "numele împuternicitului (ANAF_MANDATAR_LAST_NAME)");
        Require(mandatar.FirstName, "prenumele împuternicitului (ANAF_MANDATAR_FIRST_NAME)");
        Require(mandatar.Cnp, "CNP-ul împuternicitului (ANAF_MANDATAR_CNP)");
        Require(mandatar.Domicile, "domiciliul împuternicitului (ANAF_MANDATAR_DOMICILE)");
        string? phone = string.IsNullOrWhiteSpace(mandatar.Phone) ? null : new string([.. mandatar.Phone.Where(char.IsDigit)]);
        if (phone is { Length: not 10 })
        {
            missing.Add("telefonul împuternicitului trebuie să aibă 10 cifre (ANAF_MANDATAR_PHONE)");
        }

        var act = await db.OnboardingSignatureDocuments.AsNoTracking()
            .Where(d => d.Packet.PfaRegistrationId == pfaId && d.Type == SignatureDocumentType.PowerOfAttorneyAnaf)
            .Select(d => new { d.Label, d.DocumentId })
            .FirstOrDefaultAsync(cancellationToken);
        DateTime? issuedAt = act?.DocumentId is { } documentId
            ? await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.IssuedAtUtc ?? d.UploadedAtUtc).FirstOrDefaultAsync(cancellationToken)
            : null;
        if (act is null || string.IsNullOrWhiteSpace(act.Label) || act.DocumentId is null || issuedAt is null)
        {
            missing.Add("împuternicirea ANAF a clientului (nu a fost generată)");
        }

        if (missing.Count > 0)
        {
            return (null, $"lipsesc {string.Join("; ", missing)}.");
        }

        string lastName = mandatar.LastName!.Trim();
        string firstName = mandatar.FirstName!.Trim();
        var representative = new AnafRepresentative(
            mandatar.Cnp!.Trim(),
            string.Join(' ', lastName, firstName),
            mandatar.Domicile!.Trim(),
            phone,
            string.IsNullOrWhiteSpace(mandatar.Email) ? null : mandatar.Email.Trim());
        return (
            new AnafMandate(
                lastName,
                firstName,
                representative,
                act!.Label!,
                DateOnly.FromDateTime(AccountingPeriod.ToRomania(issuedAt!.Value)),
                act.DocumentId!.Value),
            null);
    }
}
