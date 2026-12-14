using Domain.Accounting;

namespace Application.Accounting.Ledger;

/// <summary>
/// Canalul de plată (plan registre ca la carte §3.4): „Bancă” doar legat de o tranzacție reală din contul
/// conectat, iar o tranzacție din extras rămâne „Bancă”. Numerarul și cardul personal vin doar din
/// răspunsul omului, niciodată implicit. Excepție: stornările și corecțiile, care copiază operațiunea fără
/// legătura cu extrasul.
/// </summary>
public static class PaymentChannels
{
    public const string BankWithoutTransaction =
        "„Bancă” se folosește doar pentru o tranzacție din extras. Alege numerar sau card / cont neconectat.";

    public const string TransactionNotBank = "O tranzacție din extras rămâne plată „Bancă”.";

    /// <summary>Încălcarea regulii de canal, ca mesaj; null dacă înregistrarea e în regulă.</summary>
    public static string? Violation(LedgerEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Amount == 0 || entry.StornoOfEntryId is not null || entry.CorrectsEntryId is not null)
        {
            return null;
        }

        if (entry.PaymentMethod == PaymentMethod.Bank && entry.BankTransactionId is null)
        {
            return BankWithoutTransaction;
        }

        return entry.BankTransactionId is not null && entry.PaymentMethod != PaymentMethod.Bank ? TransactionNotBank : null;
    }
}
