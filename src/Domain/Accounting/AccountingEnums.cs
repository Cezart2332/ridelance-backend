using System.Text.Json.Serialization;
using SharedKernel;

namespace Domain.Accounting;

// Enumerările modulului de contabilitate PFA (spec contabilitate §3). În baza de date se stochează
// ca text (numele C#); în API ies ca UPPER_SNAKE_CASE, exact ca în contractul TypeScript.

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<Platform>))]
public enum Platform
{
    Bolt = 0,
    Uber = 1,
}

/// <summary>§3.1</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<PlatformDocumentStatus>))]
public enum PlatformDocumentStatus
{
    Uploaded = 0,
    Extracting = 1,
    ExtractionFailed = 2,
    NeedsReview = 3,
    PendingConfirmation = 4,
    Confirmed = 5,
    Locked = 6,
}

/// <summary>Clasificarea documentului; vine din extracție.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<PlatformDocumentType>))]
public enum PlatformDocumentType
{
    Unknown = 0,
    CommissionInvoice = 1,
    PlatformReport = 2,
}

/// <summary>§3.2</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DeclarationStatus>))]
public enum DeclarationStatus
{
    NotApplicable = 0,
    BlockedMissingDocuments = 1,
    BlockedNeedsReview = 2,
    Draft = 3,
    Generated = 4,
    ValidationFailed = 5,
    Validated = 6,
    ReadyToSign = 7,
#pragma warning disable CA1720 // „Signed” e statusul din contract (SIGNED), nu tipul numeric.
    Signed = 8,
#pragma warning restore CA1720
    Submitted = 9,
    /// <summary>ANAF a dat recipisa validă (spec declarații: <c>ReceiptValid</c>).</summary>
    Accepted = 10,

    /// <summary>Recipisa ANAF e cu erori (<c>ReceiptError</c>): apare la „Necesită atenție”.</summary>
    Rejected = 11,

    /// <summary>Depusă, cu indexul de încărcare ANAF; recipisa se așteaptă din SPV.</summary>
    IndexReceived = 12,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DeclarationType>))]
public enum DeclarationType
{
    D100 = 0,
    D301 = 1,
    D390 = 2,

    /// <summary>Informativă anuală pe beneficiarii nerezidenți (spec declarații F30–F32).</summary>
    D207 = 3,

    /// <summary>Informativă anuală pe beneficiarii rezidenți, doar cu chirie de la persoane fizice (F40–F43).</summary>
    D205 = 4,

    /// <summary>Declarația unică: impozitul anual și CAS/CASS (F50–F55).</summary>
    D212 = 5,
}

/// <summary>Grupele de declarații: lunarele se calculează din luna fiscală, anualele din anul închis.</summary>
public static class DeclarationTypes
{
    public static readonly IReadOnlyList<DeclarationType> Monthly = [DeclarationType.D100, DeclarationType.D301, DeclarationType.D390];

    public static readonly IReadOnlyList<DeclarationType> Annual = [DeclarationType.D207, DeclarationType.D205, DeclarationType.D212];

    public static bool IsAnnual(DeclarationType type) => Annual.Contains(type);
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DeclarationVersionKind>))]
public enum DeclarationVersionKind
{
    Initial = 0,
    Rectificative = 1,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<ValidationLevel>))]
public enum ValidationLevel
{
    Ridelance = 0,
    Xsd = 1,
    Anaf = 2,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<D100RuleCode>))]
public enum D100RuleCode
{
    D100CommissionNonresident = 0,

    /// <summary>DE CONFIRMAT: dezactivată până la confirmarea regulii (Decizii, pct. 5).</summary>
    D100RentIndividual = 1,
}

/// <summary>§3.3</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<LedgerSource>))]
public enum LedgerSource
{
    Bank = 0,
    Uber = 1,
    Bolt = 2,
    Oblio = 3,
    Upload = 4,
    CashZ = 5,
    Manual = 6,

    /// <summary>Factura primită prin RO e-Factura, plătită (spec flux contabil R04).</summary>
    EFactura = 7,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<LedgerTransactionType>))]
public enum LedgerTransactionType
{
    Income = 0,
    Expense = 1,
    Transfer = 2,
    OwnerContribution = 3,
    Loan = 4,
    Tax = 5,
    Other = 6,

    /// <summary>Bani scoși de titular din PFA (utilizare venit, R40): plată în RJIP, nu cheltuială.</summary>
    OwnerWithdrawal = 7,

    /// <summary>Transfer între conturile PFA-ului (R43): ambele capete în RJIP, fără efect fiscal.</summary>
    InternalTransfer = 8,

    /// <summary>
    /// Payout-ul net Uber/Bolt înainte de reconciliere (R20): nu e venit. Cât timp e
    /// <see cref="ReconciliationStatus.NeedsReconciliation"/>, nu apare în RJIP sau REF.
    /// </summary>
    PlatformSettlement = 9,
}

/// <summary>Canalul prin care s-au mișcat banii (spec flux contabil §4, <c>EntryChannel</c>).</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<PaymentMethod>))]
public enum PaymentMethod
{
    Bank = 0,
    Cash = 1,

    /// <summary>
    /// Card sau cont bancar neconectat (R34, R35): nu există tranzacție în contul conectat. Cum apare
    /// în RJIP e configurabil (<c>Accounting:ManualChannelMapping</c>, întrebarea Q1).
    /// </summary>
    Manual = 2,
}

/// <summary>Starea de plată a unei facturi primite prin e-Factura (spec flux contabil R03–R04b).</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<InvoicePaymentStatus>))]
public enum InvoicePaymentStatus
{
    Unpaid = 0,
    PartiallyPaid = 1,
    Paid = 2,
}

/// <summary>
/// Cât de sigur e legată o înregistrare de documentele și banii ei (spec flux contabil §4). Starea
/// de lucru (verificat, blocat) rămâne în <see cref="LedgerEntryStatus"/>.
/// </summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<ReconciliationStatus>))]
public enum ReconciliationStatus
{
    /// <summary>Legată sigur de document și/sau plată.</summary>
    Matched = 0,

    /// <summary>Plată parțială a unei facturi (R04b).</summary>
    Partial = 1,

    /// <summary>Fără document găsit (R01, R02).</summary>
    Unmatched = 2,

    /// <summary>Potrivire ambiguă, CUI străin, diferență de sume: decide un om (R12, R23, R25, R33).</summary>
    NeedsReview = 3,

    /// <summary>
    /// Payout de platformă fără descompunere în venit brut și comision (R20, R22). Nu există încă în
    /// registre: RJIP și REF îl exclud, iar luna nu se poate închide.
    /// </summary>
    NeedsReconciliation = 4,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DeductibilityType>))]
public enum DeductibilityType
{
    [JsonStringEnumMemberName("100_PERCENT")]
    Percent100 = 0,

    [JsonStringEnumMemberName("50_PERCENT")]
    Percent50 = 1,

    NonDeductible = 2,

    /// <summary>Amortizare și alte cazuri speciale: DE CONFIRMAT, nu prin procentul auto.</summary>
    SpecialRule = 3,

    /// <summary>Protocol: suma întreagă, dar cel mult 2% pe an din baza anului (art. 68 alin. (5) lit. b)); plafonul se aplică în REF.</summary>
    AnnualLimit = 4,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<LedgerEntryStatus>))]
public enum LedgerEntryStatus
{
    AutoImported = 0,
    NeedsReview = 1,
    Verified = 2,
    Locked = 3,
}

/// <summary>§3.4</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<CashRegisterStatus>))]
public enum CashRegisterStatus
{
    NotRequiredCurrentConfiguration = 0,
    Pending = 1,
    InVerification = 2,
    Active = 3,
}

/// <summary>§3.5</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<AccountingPeriodStatus>))]
public enum AccountingPeriodStatus
{
    Open = 0,
    Closed = 1,
}

/// <summary>§3.6</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<RefStatus>))]
public enum RefStatus
{
    Current = 0,
    Final = 1,
    Intermediate = 2,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<EngagementStatus>))]
public enum EngagementStatus
{
    Active = 0,
    Inactive = 1,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<AssetStatus>))]
public enum AssetStatus
{
    /// <summary>Complet (clasă, durată, punere în funcțiune) și în folosință.</summary>
    Active = 0,
    Disposed = 1,

    /// <summary>Decis ca activ, dar fără clasă, durată sau punere în funcțiune.</summary>
    PendingClassification = 2,
    FullyDepreciated = 3,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<BackgroundJobStatus>))]
public enum BackgroundJobStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    Failed = 3,
}

[JsonConverter(typeof(UpperSnakeCaseEnumConverter<BackgroundJobType>))]
public enum BackgroundJobType
{
    ProcessPeriod = 0,
    GenerateDeclarations = 1,
    ValidateDeclarations = 2,
    HandoverPackage = 3,
}

/// <summary>Starea unui PFA pe o lună, după pre-check (B3). Alimentează statisticile lunii.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<PfaMonthStatus>))]
public enum PfaMonthStatus
{
    NotProcessed = 0,
    Ready = 1,
    NeedsReview = 2,
    MissingDocuments = 3,
}

/// <summary>Verificările deterministe de pe documentele platformă (B1).</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DocumentCheckCode>))]
public enum DocumentCheckCode
{
    AmountInText = 0,
    Arithmetic = 1,
    SupplierKnown = 2,
    VatIdFormat = 3,
    PeriodMatch = 4,
    NotDuplicate = 5,
    NotAlreadyDeclared = 6,
    CurrencyAllowed = 7,
    SettlementCorrelation = 8,
}

/// <summary>Acțiunea propusă lângă o verificare picată.</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DocumentCheckAction>))]
public enum DocumentCheckAction
{
    AddSupplier = 0,
}

/// <summary>Acțiunile din <c>POST /declaration-versions/{id}/transitions</c> (§4.4).</summary>
[JsonConverter(typeof(UpperSnakeCaseEnumConverter<DeclarationAction>))]
public enum DeclarationAction
{
    Validate = 0,
    MarkSigned = 1,
    MarkSubmitted = 2,
    MarkRejected = 3,
    Regenerate = 4,

    /// <summary>Indexul de încărcare ANAF, după depunere (nota = indexul).</summary>
    RecordIndex = 5,
}
