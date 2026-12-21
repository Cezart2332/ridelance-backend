using System.Globalization;
using System.Threading.Channels;
using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using Application.Accounting.Ledger;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SharedKernel;

namespace Infrastructure.BackgroundJobs;

/// <summary>
/// Reimportul la eveniment (plan registre, faza 3): plata sosită azi se leagă de factura de ieri fără să
/// aștepte importul zilnic. Doar PFA-urile din aria contabilă a lunii (aceeași listă ca importul zilnic);
/// PFAlone e sărit de import. Cererile venite cât rulează se adună: un PFA intră o singură dată.
/// </summary>
internal sealed class LedgerRefreshQueue(IServiceScopeFactory scopeFactory, ILogger<LedgerRefreshQueue> logger) : BackgroundService, ILedgerRefresh
{
    /// <summary>Cât se așteaptă după prima cerere, ca evenimentele aceluiași sync să dea o singură rulare.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(5);

    private readonly Channel<Guid> _requests = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });
    private readonly HashSet<Guid> _pending = [];
    private readonly Lock _gate = new();

    public void Request(Guid pfaId)
    {
        lock (_gate)
        {
            if (!_pending.Add(pfaId))
            {
                return;
            }
        }

        _requests.Writer.TryWrite(pfaId);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (await _requests.Reader.WaitToReadAsync(stoppingToken))
        {
            await Task.Delay(Settle, stoppingToken);
            var batch = new List<Guid>();
            while (_requests.Reader.TryRead(out Guid pfaId))
            {
                batch.Add(pfaId);
            }

            lock (_gate)
            {
                batch.ForEach(id => _pending.Remove(id));
            }

            await RunAsync(batch, stoppingToken);
        }
    }

    private async Task RunAsync(List<Guid> batch, CancellationToken stoppingToken)
    {
        HashSet<Guid> inScope;
        try
        {
            using IServiceScope scope = scopeFactory.CreateScope();
            Result<IReadOnlyList<Guid>> listed = await scope.ServiceProvider
                .GetRequiredService<IQueryHandler<ListLedgerImportPfasQuery, IReadOnlyList<Guid>>>()
                .Handle(new ListLedgerImportPfasQuery(DateTime.UtcNow.ToString("yyyy-MM", CultureInfo.InvariantCulture)), stoppingToken);
            inScope = listed.IsSuccess ? [.. listed.Value] : [];
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            logger.LogError(exception, "Reimportul ledger-ului: lista PFA-urilor nu a putut fi citită.");
            return;
        }

        foreach (Guid pfaId in batch.Where(inScope.Contains))
        {
            try
            {
                using IServiceScope scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ICommandHandler<ReadInvoicesCommand, int>>().Handle(new ReadInvoicesCommand(pfaId), stoppingToken);
                Result<IReadOnlyList<LedgerImportResult>> result = await scope.ServiceProvider
                    .GetRequiredService<ICommandHandler<RunLedgerImportCommand, IReadOnlyList<LedgerImportResult>>>()
                    .Handle(new RunLedgerImportCommand(pfaId), stoppingToken);
                if (result.IsFailure)
                {
                    logger.LogInformation("Reimportul ledger-ului pentru {PfaId} a fost sărit: {Error}", pfaId, result.Error.Description);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogError(exception, "Reimportul ledger-ului pentru {PfaId} a eșuat.", pfaId);
            }
        }
    }
}
