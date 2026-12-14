using Application.Accounting;
using Application.Accounting.Ledger;
using Shouldly;
using Xunit;

namespace UnitTests.Accounting;

/// <summary>Clasificarea după contrapartidă (spec flux contabil R20, R40–R43).</summary>
public sealed class CounterpartyRulesTests
{
    private static readonly PfaIdentity Ion = new(["Ion Popescu", "Popescu Ion-Andrei"], new HashSet<string>(StringComparer.Ordinal) { "RO49••••0002" });
    private static readonly AccountingOptions Options = new();

    private static CounterpartyKind Classify(decimal amount, string? name, string? iban = null, string? details = null) =>
        CounterpartyRules.Classify(amount, name, iban, details, Ion, Options);

    [Theory]
    [InlineData("POPESCU ION")]
    [InlineData("Ion Popescu")]
    [InlineData("  popescu   ion ")]
    public void R40_OwnerNameInAnyOrderAndCaseIsTheOwner(string name) =>
        Classify(-2000, name).ShouldBe(CounterpartyKind.OwnerWithdrawal);

    /// <summary>Fără nume de contrapartidă, titularul se recunoaște din detalii, și cu numele prescurtat de bancă.</summary>
    [Theory]
    [InlineData(-200, "To Ion Popescu", CounterpartyKind.OwnerWithdrawal)]
    [InlineData(630, "From Ion P", CounterpartyKind.OwnerContribution)]
    [InlineData(630, "From I Popescu", CounterpartyKind.OwnerContribution)]
    [InlineData(630, "From Ion", CounterpartyKind.None)]
    [InlineData(630, "From Ion M", CounterpartyKind.None)]
    public void R40_R41_TheOwnerInTheDetails(int amount, string details, CounterpartyKind kind) =>
        Classify(amount, null, details: details).ShouldBe(kind);

    /// <summary>QA 7: titularul „Ionescu Andrei-Victor” (prenume compus) e „To Victor Ionescu” și „From Victor I”.</summary>
    [Theory]
    [InlineData(-200, null, "To Victor Ionescu", CounterpartyKind.OwnerWithdrawal)]
    [InlineData(-600, null, "TO VICTOR IONESCU", CounterpartyKind.OwnerWithdrawal)]
    [InlineData(630, "Victor Ionescu", "From Victor I", CounterpartyKind.OwnerContribution)]
    [InlineData(630, null, "From Victor I", CounterpartyKind.OwnerContribution)]
    [InlineData(630, null, "From Maria Ionescu", CounterpartyKind.None)]
    public void QA7_ACompoundFirstNameOwnerIsRecognised(int amount, string? name, string details, CounterpartyKind kind) =>
        CounterpartyRules.Classify(amount, name, null, details, new(["IONESCU ANDREI-VICTOR", "testr test"], new HashSet<string>()), Options).ShouldBe(kind);

    [Theory]
    [InlineData("www.ghiseul.ro/mfinante", CounterpartyKind.Tax)]
    [InlineData("Company Free plan fee", CounterpartyKind.BankFee)]
    [InlineData("Comision administrare cont 07/2026", CounterpartyKind.BankFee)]
    public void R42_GhiseulAndBankFeesFromTheDetails(string details, CounterpartyKind kind) =>
        Classify(-50, null, details: details).ShouldBe(kind);

    [Fact]
    public void NameKey_IgnoresMonthlyReferences() =>
        CounterpartyRules.NameKey(null, "Plan fee 07/2026 ref 123").ShouldBe(CounterpartyRules.NameKey(null, "Plan fee 08/2026 ref 456"));

    [Fact]
    public void R41_MoneyFromTheOwnerIsAContribution() =>
        Classify(2000, "Popescu Ion").ShouldBe(CounterpartyKind.OwnerContribution);

    [Theory]
    [InlineData("Popescu Ion PFA")]
    [InlineData("POPESCU ION PERSOANA FIZICA AUTORIZATA")]
    public void R43_TheOwnersPfaNameIsAnotherPfaAccount(string name) =>
        Classify(-500, name).ShouldBe(CounterpartyKind.InternalTransfer);

    [Fact]
    public void R43_AnOwnIbanIsAnInternalTransferWhateverTheName() =>
        Classify(-500, "Oricine", "RO49 BTRL 0000 0000 0000 0002").ShouldBe(CounterpartyKind.InternalTransfer);

    [Theory]
    [InlineData("Trezoreria Operativă Brașov", null)]
    [InlineData("DGRFP BRASOV", null)]
    [InlineData("Plata", "RO12TREZ1315069XXX012345")]
    public void R42_TreasuryAndAnafAreTaxPayments(string name, string? iban) =>
        Classify(-1500, name, iban).ShouldBe(CounterpartyKind.Tax);

    [Fact]
    public void R20_PlatformPayoutIsASettlementOnlyWhenIncoming()
    {
        Classify(4650, "BOLT OPERATIONS OU").ShouldBe(CounterpartyKind.PlatformSettlement);
        Classify(-20, "BOLT OPERATIONS OU").ShouldBe(CounterpartyKind.None);
    }

    [Theory]
    [InlineData("Popescu")]
    [InlineData("Popescu Ion Auto SRL")]
    [InlineData("Ionescu Maria")]
    [InlineData("PANAFINA SRL")]
    public void Others_AreNotClassifiedByCounterparty(string name) =>
        Classify(-100, name).ShouldBe(CounterpartyKind.None);

    [Fact]
    public void Merchants_AreNormalizedWithoutDiacriticsAndLegalForms() =>
        CounterpartyRules.NormalizeMerchant("Spălătoria Țăndărei S.R.L.").ShouldBe("SPALATORIA TANDAREI");

    /// <summary>Gabor, 24.11.2026: taxa A.R.R. plătită la un IBAN de Trezorerie e o cheltuială, nu un impozit.</summary>
    [Fact]
    public void PublicFeesPaidThroughTheTreasuryAreNotTaxes()
    {
        Classify(-416, "A.R.R.Agentia Teritoriala Bucuresti", "RO12TREZ7005069XXX000123", "Tranzactie efectuata prin George Banking BCR").ShouldBe(CounterpartyKind.None);
        CounterpartyRules.IsTaxAuthority("A.R.R.Agentia Teritoriala Bucuresti", "RO12TREZ7005069XXX000123", Options).ShouldBeFalse();
        Classify(-416, "Trezoreria Sector 1", "RO12TREZ7005069XXX000123").ShouldBe(CounterpartyKind.Tax);
        Classify(-416, null, "RO12TREZ7005069XXX000123").ShouldBe(CounterpartyKind.Tax);
    }

    /// <summary>Comisioanele BCR, oricum s-ar numi; plata cu cardul care pomenește „Comision 0 RON” nu e comision.</summary>
    [Theory]
    [InlineData("Comision Procesare prin sistem de compensare a platilor interbancare de mica valoare", CounterpartyKind.BankFee)]
    [InlineData("Comision transmitere card debit business prin curier", CounterpartyKind.BankFee)]
    [InlineData("Incasare comision restant cont: 2511.A01.0.1234567.0076.ROL.1", CounterpartyKind.BankFee)]
    [InlineData("Tranzactie comerciant - Tranz Nr card XXXXXX1401, Suma platita 17.66 RON. Comision 0 RON. Locatie MIMIB893", CounterpartyKind.None)]
    public void BankFeesStartWithComision(string details, CounterpartyKind kind) =>
        Classify(-3.49m, null, details: details).ShouldBe(kind);

    /// <summary>Banii de la o rudă (același nume de familie) nu sunt venit: se propune aportul, de confirmat.</summary>
    [Fact]
    public void MoneyFromARelativeIsAFamilyTransfer()
    {
        Classify(400, "IONELA POPESCU").ShouldBe(CounterpartyKind.FamilyTransfer);
        BankClassifications.FromKind(CounterpartyKind.FamilyTransfer).ShouldBe(Domain.Accounting.BankClassification.OwnerContribution);
        Classify(400, "MARIA IONESCU").ShouldBe(CounterpartyKind.None);
        Classify(-400, "IONELA POPESCU").ShouldBe(CounterpartyKind.None);
    }

    [Fact]
    public void TheSameMerchantWrittenWithOrWithoutSpaces() =>
        CounterpartyRules.SimilarMerchant("A.R.R.Agentia Teritoriala Bucuresti", "A.R.R. Agentia Teritoriala Bucuresti").ShouldBeTrue();
}
