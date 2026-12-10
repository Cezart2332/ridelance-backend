namespace Application.Abstractions.Services;

/// <summary>
/// Cere reluarea importului ledger-ului pentru un PFA, imediat după un eveniment (tranzacții noi din bancă,
/// facturi noi din e-Factura, un Z încărcat, răspunsul adminului), nu doar la importul zilnic. Cererile
/// repetate pentru același PFA se adună într-o singură rulare; importul e idempotent.
/// </summary>
public interface ILedgerRefresh
{
    void Request(Guid pfaId);
}
