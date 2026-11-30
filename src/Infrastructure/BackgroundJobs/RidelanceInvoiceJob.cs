using Application.Abstractions.Messaging;
using Application.Payments.Invoicing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Infrastructure.BackgroundJobs;

/// <summary>
/// Facturile RIDElance, la un minut: plățile rămase fără factură, emailurile și drumul prin SPV. Fiecare
/// pas e al lui: un email căzut nu ține pe loc SPV-ul.
/// </summary>
internal sealed class RidelanceInvoiceJob(IServiceScopeFactory scopeFactory, RidelanceInvoiceWriter writer, ILogger<RidelanceInvoiceJob> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await StepAsync("catch-up", () => writer.CatchUpAsync(DateTime.UtcNow, stoppingToken), stoppingToken);
            await StepAsync("email", () => RunAsync(RidelanceInvoiceStep.Email, stoppingToken), stoppingToken);
            await StepAsync("SPV", () => RunAsync(RidelanceInvoiceStep.Spv, stoppingToken), stoppingToken);
            await Task.Delay(Interval, stoppingToken);
        }
    }

    private async Task RunAsync(RidelanceInvoiceStep step, CancellationToken cancellationToken)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ICommandHandler<RunRidelanceInvoiceStepCommand>>()
            .Handle(new RunRidelanceInvoiceStepCommand(step), cancellationToken);
    }

    private async Task StepAsync(string name, Func<Task> step, CancellationToken stoppingToken)
    {
        try
        {
            await step();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "RidelanceInvoiceJob: pasul {Step} a eșuat.", name);
        }
    }
}
