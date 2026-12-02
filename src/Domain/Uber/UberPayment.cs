using Domain.PfaRegistrations;
using Domain.Users;
using SharedKernel;

namespace Domain.Uber;

/// <summary>
/// O tranzacție din raportul Uber de plăți pe comandă (<c>payments_order</c>): câștigul unei curse,
/// o ajustare de tarif, un bonus. Are ora exactă și UUID-ul cursei, deci încasarea fiecărei curse
/// și a fiecărei zile, nu doar totalul perioadei.
/// </summary>
public sealed class UberPayment : Entity
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public Guid PfaRegistrationId { get; set; }

    /// <summary>Importul din care a venit rândul. Ștergerea importului îl ia cu el.</summary>
    public Guid UberCsvImportId { get; set; }

    /// <summary>UUID-ul tranzacției la Uber. Unic pe PFA: același rând din două fișiere e o singură plată.</summary>
    public string TransactionUuid { get; set; } = string.Empty;

    /// <summary>UUID-ul cursei; gol la tranzacțiile fără cursă (bonusuri).</summary>
    public string TripUuid { get; set; } = string.Empty;

    /// <summary>De ex. <c>trip completed order</c>, <c>trip fare adjust order</c>.</summary>
    public string Description { get; set; } = string.Empty;

    public DateTime ProcessedAtUtc { get; set; }

    /// <summary>„Câștigurile tale”: ce rămâne șoferului, după taxa de servicii Uber.</summary>
    public decimal Earnings { get; set; }

    /// <summary>Numerarul încasat de șofer pe tranzacție, pozitiv.</summary>
    public decimal CashCollected { get; set; }

    public User User { get; set; } = null!;
    public PfaRegistration PfaRegistration { get; set; } = null!;
    public UberCsvImport UberCsvImport { get; set; } = null!;
}
