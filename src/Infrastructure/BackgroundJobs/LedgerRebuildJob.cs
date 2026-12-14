using System.Globalization;
using Application.Abstractions.Messaging;
using Application.Accounting.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Infrastructure.BackgroundJobs;

/// <summary>
/// O singură dată după deploy: registrele PFA-urilor ținute de noi se refac cu regulile curente
/// (<see cref="RebuildLedgerCommand.Version"/>). Fiecare PFA se reface o dată pe versiune; o
/// repornire nu mai schimbă nimic. Lunile închise și ce a decis un om rămân neatinse.
/// </summary>
internal sealed class LedgerRebuildJob(IServiceScopeFactory scopeFactory, ILogger<LedgerRebuildJob> logger) : BackgroundService
{
    /// <summary>Pornirea aplicației nu așteaptă refacerea; rulează înaintea importului zilnic.</summary>
    private static readonly TimeSpan StartDelay = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(StartDelay, stoppingToken);

        HashSet<Guid> pfas = [];
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            IQueryHandler<ListLedgerImportPfasQuery, IReadOnlyList<Guid>> list =
                scope.ServiceProvider.GetRequiredService<IQueryHandler<ListLedgerImportPfasQuery, IReadOnlyList<Guid>>>();
            DateTime now = DateTime.UtcNow;
            foreach (DateTime month in new[] { now.AddMonths(-1), now })
            {
                Result<IReadOnlyList<Guid>> listed = await list.Handle(new ListLedgerImportPfasQuery(month.ToString("yyyy-MM", CultureInfo.InvariantCulture)), stoppingToken);
                if (listed.IsSuccess)
                {
                    pfas.UnionWith(listed.Value);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Refacerea registrelor: lista PFA-urilor nu a putut fi citită.");
            return;
        }

        int rebuilt = 0;
        foreach (Guid pfaId in pfas)
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                Result<LedgerRebuildResult> result = await scope.ServiceProvider
                    .GetRequiredService<ICommandHandler<RebuildLedgerCommand, LedgerRebuildResult>>()
                    .Handle(new RebuildLedgerCommand(pfaId), stoppingToken);
                if (result.IsSuccess && !result.Value.Skipped)
                {
                    rebuilt++;
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Refacerea registrelor pentru {PfaId} a eșuat.", pfaId);
            }
        }

        if (rebuilt > 0)
        {
            logger.LogInformation("Registre refăcute ({Version}): {Count} PFA-uri.", RebuildLedgerCommand.Version, rebuilt);
        }
    }
}
