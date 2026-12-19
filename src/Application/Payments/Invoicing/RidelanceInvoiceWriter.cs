using Application.Abstractions.Data;
using Domain.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Payments.Invoicing;

/// <summary>
/// Emiterea, reluată dacă două facturi au cerut deodată același număr. Fiecare încercare are contextul
/// ei: cel al apelantului (webhookul Stripe) nu rămâne cu un rând nesalvat.
/// </summary>
public sealed class RidelanceInvoiceWriter(
    IServiceScopeFactory scopes,
    IOptions<RidelanceInvoiceOptions> options,
    ILogger<RidelanceInvoiceWriter> logger)
{
    private const int MaxAttempts = 20;
    private const int CatchUpBatch = 50;

    /// <summary>Cât lăsăm webhookul să-și facă singur factura.</summary>
    private static readonly TimeSpan CatchUpDelay = TimeSpan.FromMinutes(2);

    private static readonly TimeZoneInfo Bucharest = TimeZoneInfo.FindSystemTimeZoneById("Europe/Bucharest");

    public Task IssueForPaymentAsync(Guid paymentRecordId, CancellationToken cancellationToken) =>
        RunAsync<IssuedInvoice?>(issuer => issuer.IssueForPaymentAsync(paymentRecordId, cancellationToken));

    public Task IssueForOrderAsync(Guid serviceOrderId, CancellationToken cancellationToken) =>
        RunAsync<IssuedInvoice?>(issuer => issuer.IssueForOrderAsync(serviceOrderId, cancellationToken));

    public async Task<Result<IssuedInvoice>> StornoAsync(Guid invoiceId, long? amountBani, CancellationToken cancellationToken)
    {
        try
        {
            return await RunAsync(issuer => issuer.StornoAsync(invoiceId, amountBani, cancellationToken));
        }
        catch (DbUpdateException exception)
        {
            logger.LogWarning(exception, "Stornarea facturii {InvoiceId} nu a prins un număr", invoiceId);
            return Result.Failure<IssuedInvoice>(RidelanceInvoiceErrors.NumberTaken);
        }
    }

    /// <summary>
    /// Plățile și comenzile plătite de la data de start încoace, rămase fără factură (de ex. serverul
    /// s-a oprit exact atunci).
    /// </summary>
    public async Task CatchUpAsync(DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (!options.Value.Enabled || options.Value.StartDate is not { } start)
        {
            return;
        }

        DateTime fromUtc = TimeZoneInfo.ConvertTimeToUtc(start.ToDateTime(TimeOnly.MinValue), Bucharest);
        DateTime untilUtc = nowUtc - CatchUpDelay;
        List<Guid> payments;
        List<Guid> orders;
        await using (AsyncServiceScope scope = scopes.CreateAsyncScope())
        {
            IApplicationDbContext db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            payments = await db.PaymentRecords
                .Where(p => p.Status == PaymentStatus.Succeeded && p.AmountBani > 0 && p.CreatedAtUtc >= fromUtc && p.CreatedAtUtc < untilUtc &&
                            !db.IssuedInvoices.Any(i => i.PaymentRecordId == p.Id && i.Status == IssuedInvoiceStatus.Issued))
                .OrderBy(p => p.CreatedAtUtc).Select(p => p.Id).Take(CatchUpBatch).ToListAsync(cancellationToken);
            orders = await db.ServiceOrders
                .Where(o => o.Status == ServiceOrderStatus.Paid && o.AmountBani > 0 && o.PaidAtUtc >= fromUtc && o.PaidAtUtc < untilUtc &&
                            !db.IssuedInvoices.Any(i => i.ServiceOrderId == o.Id && i.Status == IssuedInvoiceStatus.Issued))
                .OrderBy(o => o.PaidAtUtc).Select(o => o.Id).Take(CatchUpBatch).ToListAsync(cancellationToken);
        }

        foreach (Guid id in payments)
        {
            await IssueForPaymentAsync(id, cancellationToken);
        }

        foreach (Guid id in orders)
        {
            await IssueForOrderAsync(id, cancellationToken);
        }
    }

    private async Task<T> RunAsync<T>(Func<RidelanceInvoiceIssuer, Task<T>> issue)
    {
        int attempt = 0;
        while (true)
        {
            attempt++;
            await using AsyncServiceScope scope = scopes.CreateAsyncScope();
            try
            {
                return await issue(scope.ServiceProvider.GetRequiredService<RidelanceInvoiceIssuer>());
            }
            catch (DbUpdateException exception) when (attempt < MaxAttempts)
            {
                logger.LogInformation(exception, "Numărul facturii s-a ocupat între timp; încercarea {Attempt}", attempt);
            }
        }
    }
}
