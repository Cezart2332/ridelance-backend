using Application.Abstractions.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Infrastructure.BackgroundJobs;

/// <summary>
/// Șterge din oră în oră codurile de reducere folosite complet. Din lista din admin dispar imediat, iar la
/// plată Stripe nu le mai acceptă oricum.
/// </summary>
internal sealed class UsedUpDiscountCodesJob(IServiceScopeFactory scopeFactory, ILogger<UsedUpDiscountCodesJob> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                int deleted = await scope.ServiceProvider.GetRequiredService<IStripeService>().DeleteUsedUpDiscountCodesAsync(stoppingToken);
                if (deleted > 0)
                {
                    logger.LogInformation("Coduri de reducere folosite complet, șterse: {Count}.", deleted);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "UsedUpDiscountCodesJob a eșuat.");
            }

            await Task.Delay(Interval, stoppingToken);
        }
    }
}
