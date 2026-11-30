using SharedKernel;

namespace Application.Abstractions.Anaf;

public enum AnafUploadOutcome
{
    /// <summary>ANAF a primit fișierul și a dat un index de încărcare.</summary>
    Received,

    /// <summary>ANAF a refuzat fișierul: nu e în SPV.</summary>
    Refused,

    /// <summary>Cererea sigur n-a ajuns sau a fost amânată; se poate retrimite fără risc.</summary>
    NotSent,

    /// <summary>Răspunsul s-a pierdut: poate a ajuns, poate nu.</summary>
    Unknown,
}

public sealed record AnafUpload(AnafUploadOutcome Outcome, string? UploadId = null, string? Error = null);

public enum AnafUploadState
{
    Processing,
    Accepted,
    Rejected,
}

public sealed record AnafUploadStatus(AnafUploadState State, string? DownloadId = null, string? Error = null);

/// <summary>Trimiterea facturilor în RO e-Factura, prin OAuth, și validarea publică a XML-ului.</summary>
public interface IAnafInvoiceClient
{
    /// <param name="consumer">Client persoană fizică: ruta B2C.</param>
    /// <param name="testEnvironment">Mediul de test ANAF, fără efect fiscal.</param>
    Task<AnafUpload> UploadAsync(string accessToken, string cif, string xml, bool consumer, bool testEnvironment, CancellationToken cancellationToken);

    Task<Result<AnafUploadStatus>> StatusAsync(string accessToken, string uploadId, bool testEnvironment, CancellationToken cancellationToken);

    /// <summary>Validatorul public: nu cere token și nu trimite nimic. Gol = XML corect.</summary>
    Task<Result<IReadOnlyList<string>>> ValidateAsync(string xml, CancellationToken cancellationToken);
}
