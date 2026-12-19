using System.Globalization;
using SharedKernel;

namespace Application.Payments.Invoicing;

public static class RidelanceInvoiceErrors
{
    public static readonly Error NotFound = Error.NotFound("Invoice.NotFound", "Factura nu există.");

    public static readonly Error NotOurs = Error.Problem("Invoice.NotOurs", "Factura a fost emisă în Oblio; de acolo se stornează și se trimite.");

    public static readonly Error NotConfigured = Error.Problem("Invoice.NotConfigured", "Facturarea proprie nu e pornită: lipsește seria (RidelanceInvoicing:Series).");

    public static readonly Error CannotStorno = Error.Problem("Invoice.CannotStorno", "Un storno nu se stornează.");

    public static readonly Error AlreadyStorno = Error.Conflict("Invoice.AlreadyStorno", "Factura e deja stornată integral.");

    public static Error StornoAmount(long remainingBani) => Error.Problem(
        "Invoice.StornoAmount",
        $"Suma de stornat trebuie să fie între 0,01 și {(remainingBani / 100m).ToString("N2", CultureInfo.GetCultureInfo("ro-RO"))} lei.");

    public static readonly Error Locked = Error.Conflict("Invoice.Locked", "Factura e în curs de trimitere sau deja în SPV.");

    public static readonly Error NumberTaken = Error.Conflict("Invoice.NumberTaken", "Numărul următor tocmai s-a ocupat. Încearcă din nou.");

    public static readonly Error AddressIncomplete = Error.Problem(
        "Invoice.AddressIncomplete",
        "Scrie strada, localitatea și județul clientului, iar în București și sectorul.");

    public static readonly Error OriginalNotAccepted = Error.Problem("Invoice.OriginalNotAccepted", "Factura stornată nu e încă în SPV; trimite-o întâi pe ea.");
}
