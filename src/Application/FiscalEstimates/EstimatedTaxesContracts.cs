namespace Application.FiscalEstimates;

public sealed record EstimatedTaxComponentResponse(
    string Component,
    string Status,
    decimal? Amount,
    string? ReasonCode,
    IReadOnlyList<string> MissingInputs,
    /// <summary>Doar pentru admin/contabilitate.</summary>
    IReadOnlyDictionary<string, object?>? Breakdown);

public sealed record EstimatedReserveResponse(
    string Status,
    decimal? Total,
    decimal? Weekly,
    decimal? AnnualEstimated,
    IReadOnlyList<string> Missing,
    string? ReasonCode,
    decimal? ExistingReserve,
    bool ExistingReserveAssumedZero,
    decimal RecordedTaxPayments);

public sealed record EstimatedProjectionResponse(
    decimal NetRealized,
    decimal? NetAnnualEstimated,
    decimal? WeeklyAverage,
    decimal WeeksUsed,
    decimal WeeksRemaining,
    /// <summary>Perioada fără date, estimată din media săptămânală; <c>null</c> = acoperire completă.</summary>
    string? UncoveredPeriod,
    decimal UncoveredWeeks);

/// <summary>
/// O coloană din „Cât să pui deoparte”: ce s-a încasat și taxele lui. Netul e după comision și cheltuieli.
/// </summary>
/// <param name="Vat">TVA-ul intracomunitar, pe comisionul platformelor.</param>
/// <param name="CassMinimumBase">Baza minimă legală a CASS, când netul e sub ea; altfel <c>null</c>.</param>
/// <param name="NonResidentTax">Impozitul nerezidenților, pe comisionul Bolt.</param>
public sealed record EstimatedTaxesColumnResponse(
    decimal Income,
    decimal Expenses,
    decimal Net,
    decimal? Cas,
    decimal? Cass,
    decimal? IncomeTax,
    decimal? Vat,
    decimal? Total,
    decimal? CassMinimumBase,
    decimal? NonResidentTax = null);

/// <summary>Cifrele contabile de până azi, din fișa contabilă: fără API și fără proiecție.</summary>
public sealed record AccountingFiguresResponse(decimal? GrossIncome, decimal Expenses, decimal? NetIncome);

/// <summary>
/// Plafoanele anului față de cifrele PFA-ului: încasările de până acum față de plafonul de scutire
/// TVA, netul anual estimat față de plafoanele CAS (12 și 24 de salarii minime).
/// </summary>
public sealed record EstimatedThresholdsResponse(
    decimal IncomeYtd,
    decimal? NetAnnualEstimated,
    decimal VatThreshold,
    decimal? Cas12,
    decimal? Cas24);

public sealed record EstimatedTaxesRunSummary(
    Guid Id,
    DateTime CreatedAtUtc,
    string Status,
    bool Stale,
    int ProfileRevision,
    string? RuleVersion,
    DateOnly AsOf);

/// <summary>
/// Răspunsul „Taxe estimate” (spec §11.1). Cu profilul necompletat: doar <c>Locked</c> și statusul
/// profilului, nimic altceva.
/// </summary>
public sealed record EstimatedTaxesResponse(
    int TaxYear,
    bool Locked,
    string? ProfileStatus,
    DateOnly? AsOf = null,
    string? Status = null,
    bool Stale = false,
    EstimatedReserveResponse? Reserve = null,
    IReadOnlyList<EstimatedTaxComponentResponse>? Components = null,
    IReadOnlyList<string>? Warnings = null,
    EstimatedProjectionResponse? Projection = null,
    // Doar pentru admin/contabilitate.
    int? ProfileRevision = null,
    string? RuleVersion = null,
    Guid? FinancialSnapshotId = null,
    IReadOnlyList<EstimatedTaxesRunSummary>? Runs = null,
    EstimatedThresholdsResponse? Thresholds = null,
    AccountingFiguresResponse? Accounting = null,
    // Doar pentru PFA: la ce a încasat până azi și dacă lucrează la fel până la 31 decembrie.
    EstimatedTaxesColumnResponse? ToDate = null,
    EstimatedTaxesColumnResponse? FullYear = null,
    // Doar pentru PFA: taxele lunare, reale pe lunile încheiate, și cumulatul lor.
    MonthlyTaxesResponse? Monthly = null);
