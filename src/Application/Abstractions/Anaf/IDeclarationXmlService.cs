using Application.Accounting.Contracts;
using Domain.Accounting;

namespace Application.Abstractions.Anaf;

/// <summary>
/// Datele de identificare ale PFA-ului din antetul declarației și cine o depune: împuternicitul
/// RIDElance sau, dacă depune singur (PFAlone) ori lipsește împuternicirea, titularul.
/// </summary>
/// <param name="Iban">Contul (D301). Nu se păstrează în snapshot, doar în XML-ul criptat.</param>
/// <param name="VatCode">
/// Codul de TVA art. 317 (<c>RO51321900</c>), din Setări contabilitate; poate diferi de „RO” + CUI.
/// D301 și D390 cer „codul de înregistrare în scopuri de TVA”, deci acesta, nu CUI-ul.
/// </param>
/// <param name="Representative">Împuternicitul; <c>null</c> = depune titularul.</param>
/// <param name="MissingMandate">Ce lipsește ca să depună împuternicitul; <c>null</c> dacă nu lipsește nimic.</param>
public sealed record AnafTaxpayer(
    string Cui,
    string Name,
    string Address,
    string DeclarantLastName,
    string DeclarantFirstName,
    string DeclarantFunction,
    string? BankName,
    string? Iban,
    string? VatCode = null,
    AnafRepresentative? Representative = null,
    string? MissingMandate = null)
{
    /// <summary>Nota din istoricul declarației: de ce a ieșit pe titular, pe lângă textul dat.</summary>
    public string? NoteWith(string? text)
    {
        if (MissingMandate is null)
        {
            return text;
        }

        string holder = $"Generată pe titular. Pentru depunerea prin împuternicit: {MissingMandate}";
        return string.IsNullOrWhiteSpace(text) ? holder : $"{text.Trim()} {holder}";
    }
}

/// <summary>
/// Împuternicitul care depune. D100 îl are cu datele lui (secțiunea C); D301 și D390 nu au unde, acolo
/// apare doar ca declarant, cu funcția de împuternicit.
/// </summary>
/// <param name="Cif">CNP-ul împuternicitului.</param>
public sealed record AnafRepresentative(string Cif, string Name, string Address, string? Phone, string? Email);

/// <summary>O linie a declarației, cu documentul din care vine (D301: numărul și data facturii).</summary>
public sealed record AnafDeclarationLine(
    string? DocumentNumber,
    DateOnly? DocumentDate,
    decimal AmountInCurrency,
    string Currency,
    decimal? ExchangeRate,
    decimal Base,
    decimal Value,
    string SupplierName,
    string SupplierCountry,
    string SupplierVatId);

/// <summary>Tot ce intră în XML-ul unei versiuni de declarație.</summary>
/// <param name="Amount">Totalul versiunii (de plată; D390: 0).</param>
/// <param name="ObligationCode">Codul de obligație din regula perioadei (D100: <c>634</c>); D390 e informativă, fără cod.</param>
/// <param name="BudgetCode">Codul bugetar din regula perioadei.</param>
/// <param name="DueDate">Termenul din regula perioadei.</param>
public sealed record AnafDeclarationInput(
    DeclarationType Type,
    string Period,
    bool Rectificative,
    AnafTaxpayer Taxpayer,
    IReadOnlyList<AnafDeclarationLine> Lines,
    decimal Amount,
    string? ObligationCode,
    string? BudgetCode,
    DateOnly DueDate);

/// <summary>
/// XML-ul declarațiilor ANAF (spec contabilitate B4): un mapper per declarație și per versiune de
/// schemă, plus validarea XSD. Versiunea schemei vine din <see cref="AnafDeclarationSchema"/>,
/// aleasă după perioada declarației.
/// </summary>
public interface IDeclarationXmlService
{
    bool Supports(DeclarationType type, string schemaVersion);

    /// <summary>XML-ul, UTF-8. Aruncă pentru o schemă fără mapper (verifică întâi <see cref="Supports"/>).</summary>
    byte[] Build(string schemaVersion, AnafDeclarationInput input);

    /// <summary>
    /// Nivelul 1, partea de XML: citește XML-ul înapoi și îl compară cu datele (sume, linii,
    /// sume de control ANAF). Listă goală = conform.
    /// </summary>
    IReadOnlyList<ValidationMessage> VerifyContent(string schemaVersion, AnafDeclarationInput input, byte[] xml);

    /// <summary>Nivelul 2: validarea cu XSD-ul oficial. Erorile sunt puse pe câmp.</summary>
    IReadOnlyList<ValidationMessage> ValidateSchema(string xsdPath, byte[] xml);
}
