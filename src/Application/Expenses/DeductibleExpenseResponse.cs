using Application.Accounting.Ledger;

namespace Application.Expenses;

/// <param name="DocumentStatus">
/// Verificarea documentului de către RIDElance: `Pending`, `Verified`, `Rejected`. Separat de
/// <paramref name="Status"/>, care e confirmarea utilizatorului și singura care decide dacă
/// cheltuiala intră în profitul real estimat.
/// </param>
public sealed record DeductibleExpenseResponse(
    Guid Id,
    Guid DocumentId,
    Guid UserId,
    Guid PfaRegistrationId,
    string CatalogCategory,
    string ItemName,
    string DeductibleLabel,
    decimal? AmountRon,
    int Year,
    int Month,
    string DocumentStatus,
    string OriginalFileName,
    long FileSize,
    DateTime UploadedAtUtc,
    DateTime CreatedAtUtc,
    Guid CreatedByUserId,
    DateOnly? ExpenseDate,
    string? SupplierName,
    decimal? VatAmount,
    string Currency,
    string? DocumentTypeLabel,
    string Source,
    string Status,
    Guid? LedgerEntryId = null,
    decimal? DeductibleAmount = null,
    string? PaymentMethod = null,
    DateOnly? PaymentDate = null,
    /// <summary>De ce a respins contabilul documentul. Doar cât e respins.</summary>
    string? DocumentReviewNote = null,
    ExpenseReading? Reading = null,
    DuplicateOf? Duplicate = null,
    /// <summary>Notă justificativă: explică un bon, nu e o plată.</summary>
    bool IsNote = false,
    /// <summary>Bonul de care e legată nota.</summary>
    Guid? AnnexOfDocumentId = null,
    /// <summary>Bonurile propuse pentru o notă nelegată.</summary>
    IReadOnlyList<NoteReceipt>? Receipts = null,
    /// <summary>Nota legată de acest bon.</summary>
    Guid? NoteDocumentId = null,
    /// <summary>Plătit cu cardul: așteaptă tranzacția din bancă și se leagă singur de ea.</summary>
    bool AwaitingPayment = false);
