namespace Application.Accounting;

/// <summary>Ce curs se folosește pentru o factură în valută. DE CONFIRMAT (spec §6 pct. 4).</summary>
public enum ExchangeRateDateRule
{
    /// <summary>Ultimul curs publicat în ziua facturii sau înainte.</summary>
    SameDayOrPrevious = 0,

    /// <summary>Ultimul curs publicat strict înainte de ziua facturii.</summary>
    PreviousPublication = 1,
}

/// <summary>Rotunjirea la nivel de declarație. DE CONFIRMAT, per tip de declarație (spec §6 pct. 5).</summary>
public enum DeclarationRounding
{
    /// <summary>Două zecimale, ca liniile.</summary>
    None = 0,

    /// <summary>Lei întregi (rotunjire comercială).</summary>
    WholeLei = 1,
}

/// <summary>Cum se corectează un D100 depus. DE CONFIRMAT (spec §6 pct. 6, B5).</summary>
public enum D100CorrectionProcedure
{
    /// <summary>Declarația rectificativă D710. Generatorul XML D710 nu există încă (lipsește schema).</summary>
    D710 = 0,

    /// <summary>Un D100 nou pentru aceeași perioadă (schema D100 nu are marcaj de rectificativă).</summary>
    D100 = 1,
}

/// <summary>
/// Cum apare în RJIP o plată cu card sau cont neconectat (canal <c>MANUAL</c>, spec flux contabil Q1):
/// banii n-au trecut prin casa sau contul PFA-ului. DE CONFIRMAT.
/// </summary>
public enum ManualChannelMapping
{
    /// <summary>Aport titular în numerar urmat de plata în numerar: soldul de casă nu iese negativ.</summary>
    OwnerContributionAndCash = 0,

    /// <summary>Doar plata, în coloana de numerar.</summary>
    Cash = 1,

    /// <summary>Doar plata, în coloana de bancă.</summary>
    Bank = 2,
}

/// <summary>
/// Configurarea modulului de contabilitate (secțiunea <c>Accounting</c>). Pragurile verificărilor
/// și regulile DE CONFIRMAT stau aici, nu în cod (spec §0 pct. 3).
/// </summary>
public sealed class AccountingOptions
{
    public const string SectionName = "Accounting";

    /// <summary>Monedele acceptate de <c>CURRENCY_ALLOWED</c>.</summary>
    public IList<string> AllowedCurrencies { get; init; } = ["RON", "EUR"];

    /// <summary><c>SETTLEMENT_CORRELATION</c>: comisionul, ca procent din venit, e între aceste limite.</summary>
    public decimal SettlementMinPercent { get; init; } = 10;

    public decimal SettlementMaxPercent { get; init; } = 30;


    /// <summary>Procedura de corecție D100 pentru rectificative. DE CONFIRMAT.</summary>
    public D100CorrectionProcedure D100CorrectionProcedure { get; init; } = D100CorrectionProcedure.D710;

    /// <summary>Plățile cu card sau cont neconectat în RJIP (Q1). DE CONFIRMAT.</summary>
    public ManualChannelMapping ManualChannelMapping { get; init; } = ManualChannelMapping.OwnerContributionAndCash;

    /// <summary>
    /// Contrapartidele plăților de taxe (R42), pe textul normalizat (majuscule, fără diacritice) al
    /// numelui și detaliilor. IBAN-urile Trezoreriei (<c>RO..TREZ..</c>) se recunosc oricum.
    /// </summary>
    public string TaxCounterpartyPattern { get; init; } = @"\b(TREZORERIA|TREZORERIE|ANAF|DGRFP|AJFP|BUGETUL DE STAT|BUGET DE STAT|IMPOZIT|CONTRIBUTII|GHISEUL|MFINANTE)\b";

    /// <summary>
    /// Comisioanele băncii, pe textul normalizat al plății: administrarea contului și orice operațiune care
    /// începe cu „Comision” sau „Încasare comision” (BCR: „Comision procesare…”, „Comision transmitere card…”).
    /// Plata cu cardul care doar menționează „Comision 0 RON” la mijloc nu e comision.
    /// </summary>
    public string BankFeePattern { get; init; } = @"\b(PLAN FEE|ACCOUNT FEE|MONTHLY FEE|SUBSCRIPTION FEE|MAINTENANCE FEE|COMISION ADMINISTRARE|TAXA ADMINISTRARE|COMISION ADMINISTRARE CONT|ABONAMENT CONT)\b|^(INCASARE )?COMISION\b";

    /// <summary>
    /// Instituțiile publice care încasează taxe și tarife prin Trezorerie, dar nu sunt ANAF (A.R.R., R.A.R.,
    /// primării, DRPCIV, ONRC): plata la ele e o cheltuială a activității, nu un impozit. Pe numele normalizat
    /// (fără puncte: „A.R.R.Agentia” devine „ARRAGENTIA”).
    /// </summary>
    public string PublicFeeCounterpartyPattern { get; init; } = @"(\bARR|AGENTIA TERITORIALA|AUTORITATEA RUTIERA|\bRAR\b|REGISTRUL AUTO|PRIMARIA|\bDRPCIV|\bDGPCI|\bONRC\b|REGISTRUL COMERTULUI|\bCNAIR\b|\bISCTR\b)";

    /// <summary>
    /// Contrapartidele bancare ale platformelor (expresii regulate pe numele plătitorului și pe
    /// detaliile plății), după codul platformei (<c>BOLT</c>, <c>UBER</c>).
    /// </summary>
    public IDictionary<string, string> PlatformCounterpartyPatterns { get; init; } = new Dictionary<string, string>
    {
        ["BOLT"] = "BOLT",
        ["UBER"] = "UBER",
    };

    /// <summary>Toleranța de date la potrivirea payout-urilor cu raportul lunii (± zile după sfârșitul lunii).</summary>
    public int PayoutMatchDays { get; init; } = 7;

    /// <summary>Zilele în care se caută încasarea unei facturi Oblio după emitere.</summary>
    public int InvoiceMatchDays { get; init; } = 60;

    /// <summary>Toleranța de date la potrivirea unui bon cu plata din bancă (± zile; spec flux contabil Q2, R36).</summary>
    public int ExpenseMatchDays { get; init; } = 3;

    /// <summary>
    /// După câte zile un document încărcat fără plată găsită în extras devine întrebarea „Cum a fost plătit?”
    /// (plan registre §3.4). Până atunci așteaptă plata și nu intră în RJIP.
    /// </summary>
    public int UnpaidDocumentDays { get; init; } = 5;


    /// <summary>Modelul pentru extracție; gol = modelul implicit OpenRouter.</summary>
    public string? ExtractionModel { get; init; }

    /// <summary>
    /// Versiunea promptului, salvată pe fiecare extracție. v3: rezumatul Bolt se citește pe componente
    /// (tarif, alte venituri, rambursări), iar brutul îl adună codul.
    /// </summary>
    public string ExtractionPromptVersion { get; init; } = "accounting-extraction-v3";

    /// <summary>Dimensiunea maximă a unui PDF încărcat.</summary>
    public long MaxUploadBytes { get; init; } = 25 * 1024 * 1024;
}
