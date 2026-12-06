using Application.Abstractions.Services;
using Application.Payments.Invoicing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Infrastructure.Invoicing;

/// <summary>
/// Emite factura RIDElance pentru o plată încheiată, pe seria noastră, și o trimite în SPV. Prin
/// Oblio nu se mai emite nimic: facturile de acolo sunt doar cele vechi. Nu aruncă niciodată, ca
/// o factură ratată să nu oprească plata; ratările rămân în admin ca facturi eșuate.
/// </summary>
internal sealed class InvoiceGenerator(
    RidelanceInvoiceWriter writer,
    IOptions<RidelanceInvoiceOptions> own,
    ILogger<InvoiceGenerator> logger) : IInvoiceGenerator
{
    public async Task GenerateForPaymentRecordAsync(Guid paymentRecordId, CancellationToken cancellationToken = default)
    {
        if (!Configured("payment", paymentRecordId))
        {
            return;
        }

        try
        {
            await writer.IssueForPaymentAsync(paymentRecordId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while generating the invoice for payment {PaymentId}.", paymentRecordId);
        }
    }

    public async Task GenerateForServiceOrderAsync(Guid serviceOrderId, CancellationToken cancellationToken = default)
    {
        if (!Configured("service order", serviceOrderId))
        {
            return;
        }

        try
        {
            await writer.IssueForOrderAsync(serviceOrderId, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error while generating the invoice for service order {OrderId}.", serviceOrderId);
        }
    }

    private bool Configured(string kind, Guid id)
    {
        if (own.Value.Enabled)
        {
            return true;
        }

        logger.LogWarning("RidelanceInvoicing__Series is not set — no invoice for {Kind} {Id}.", kind, id);
        return false;
    }
}
