using Domain.Payments;

namespace Application.Payments.Invoicing;

/// <summary>PDF-ul unei facturi RIDElance.</summary>
public interface IRidelanceInvoicePdf
{
    /// <param name="original">Factura stornată, la un storno.</param>
    byte[] Render(IssuedInvoice invoice, IssuedInvoice? original = null);
}
