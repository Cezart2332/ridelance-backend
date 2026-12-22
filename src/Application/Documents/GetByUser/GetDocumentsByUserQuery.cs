using Application.Abstractions.Messaging;
using Domain.Documents;

namespace Application.Documents.GetByUser;

public sealed record GetDocumentsByUserQuery(Guid UserId) : IQuery<List<DocumentSummary>>;

public sealed record DocumentSummary(
    Guid Id,
    string OriginalFileName,
    string ContentType,
    string Category,
    string Status,
    long FileSize,
    DateTime UploadedAtUtc,
    DateTime? ExpiresAtUtc,
    string AiStatus,
    string? AiSummary,
    string? AiDetectedType,
    DateTime? AiExtractedExpiresAtUtc,
    /// <summary>
    /// Un câmp citit prin OCR n-a trecut validatorul determinist (ex. CAEN ≠ 4933) sau are
    /// încredere prea mică. Documentul rămâne acceptat, dar intră în coada adminului.
    /// </summary>
    bool AiRequiresManualReview,
    /// <summary>Originea documentului: `UserUpload`, `Prefilled`, `Inherited`, `SystemGenerated`.</summary>
    string Origin = "UserUpload",
    /// <summary>
    /// Se arată șoferului în onboarding. Calculat pe server (RL-07) — frontendul filtrează
    /// exclusiv după el, fără reguli proprii.
    /// </summary>
    bool IsUserFacing = true,
    /// <summary>Motivul respingerii scris de un om (admin/contabil), cât timp e respins.</summary>
    string? ReviewNote = null,
    /// <summary>
    /// De ce merge documentul la admin, pe rânduri: fără ștampilă, PDF din Word, titular diferit
    /// de buletin. Omul vede primul rând; adminul pe toate.
    /// </summary>
    IReadOnlyList<string>? AiSuspicionReasons = null,
    /// <summary>Înlocuit (contractul unui mod de deținere părăsit, un act oficial reîncărcat): nu mai contează.</summary>
    bool IsSuperseded = false,
    /// <summary>Numărul documentului oficial, când îl are.</summary>
    string? DocumentNumber = null,
    /// <summary>Plata pe care o justifică documentul în contabilitate.</summary>
    DocumentExpense? Expense = null);

/// <param name="Settled">Plata e luată în calcul: documentul nu mai e de verificat.</param>
/// <param name="ReviewReason">De ce așteaptă plata un om, când nu e luată în calcul.</param>
public sealed record DocumentExpense(Guid LedgerEntryId, DateOnly Date, decimal Amount, string? Supplier, bool Settled, string? ReviewReason);
