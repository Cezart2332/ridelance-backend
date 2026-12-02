using Application.Abstractions.Authentication;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Accounting.Contracts;
using Application.Accounting.Declarations;
using Application.Accounting.Documents;
using Application.Accounting.Tax;
using Domain.Accounting;
using Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Accounting.Months;

/// <summary>
/// <c>POST /accounting/periods/{period}/process | generate | validate</c> — pornește un job pe toată
/// luna; cu <paramref name="PfaId"/> (<c>/accounting/pfas/{id}/periods/{period}/…</c>) doar pentru un client.
/// </summary>
public sealed record StartMonthJobCommand(BackgroundJobType Type, string Period, Guid? PfaId = null) : ICommand<JobRef>;

internal sealed record MonthJobParameters(string Period, Guid? PfaId = null);

internal sealed record MonthJobResults(List<JobResultItem> Results, List<JobResultItem> Errors);

internal sealed class StartMonthJobCommandHandler(IApplicationDbContext db, IUserContext userContext)
    : ICommandHandler<StartMonthJobCommand, JobRef>
{
    public async Task<Result<JobRef>> Handle(StartMonthJobCommand command, CancellationToken cancellationToken)
    {
        if (!PlatformDocumentSupport.IsValidPeriod(command.Period))
        {
            return Result.Failure<JobRef>(AccountingErrors.InvalidPeriod);
        }

        if (!MonthlyDeclarationPeriod.IsCompleted(command.Period, DateTime.UtcNow))
        {
            return Result.Failure<JobRef>(Error.Problem("Accounting.MonthInProgress", MonthlyDeclarationPeriod.Message));
        }

        var job = new BackgroundJob
        {
            Id = Guid.NewGuid(),
            Type = command.Type,
            Status = BackgroundJobStatus.Queued,
            ParametersJson = AccountingJson.Serialize(new MonthJobParameters(command.Period, command.PfaId)),
            ResultJson = AccountingJson.Serialize(new MonthJobResults([], [])),
            CreatedByUserId = userContext.UserId,
            CreatedAtUtc = DateTime.UtcNow,
        };
        db.BackgroundJobs.Add(job);
        await db.SaveChangesAsync(cancellationToken);
        return new JobRef(job.Id);
    }
}

/// <summary>Rulează un job din coadă (apelat de <c>AccountingJobRunner</c>).</summary>
public sealed record RunMonthJobCommand(Guid JobId) : ICommand;

/// <summary>
/// Joburile lunii (spec B3), PFA cu PFA, cu progresul scris în <see cref="BackgroundJob"/> după
/// fiecare unitate:
/// <list type="bullet">
/// <item><c>process</c>: citirea documentelor rămase în coadă, apoi pre-check-ul fiecărui PFA;</item>
/// <item><c>generate</c>: pentru PFA-urile gata fără declarații, calculul, versiunea 1 și XML-ul;</item>
/// <item><c>validate</c>: validarea pe 3 niveluri a versiunilor curente în <c>GENERATED</c> (B4).</item>
/// </list>
/// </summary>
internal sealed class RunMonthJobCommandHandler(
    IApplicationDbContext db,
    ICommandHandler<RunPlatformDocumentExtractionCommand> extraction,
    DeclarationFiles files,
    DeclarationValidator validator,
    VatRegistration.VatRegistrationService? vatRegistration = null)
    : ICommandHandler<RunMonthJobCommand>
{
    public async Task<Result> Handle(RunMonthJobCommand command, CancellationToken cancellationToken)
    {
        BackgroundJob? job = await db.BackgroundJobs.SingleOrDefaultAsync(j => j.Id == command.JobId, cancellationToken);
        if (job is null)
        {
            return Result.Failure(Error.NotFound("Accounting.JobNotFound", "Jobul nu există."));
        }

        MonthJobParameters parameters = AccountingJson.Deserialize(job.ParametersJson, new MonthJobParameters(string.Empty));
        string period = parameters.Period;
        if (!MonthlyDeclarationPeriod.IsCompleted(period, DateTime.UtcNow))
        {
            job.Status = BackgroundJobStatus.Failed;
            job.FinishedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return Result.Failure(Error.Problem("Accounting.MonthInProgress", MonthlyDeclarationPeriod.Message));
        }
        MonthJobResults results = AccountingJson.Deserialize(job.ResultJson, new MonthJobResults([], []));
        var settings = TaxEngineSettings.ForPeriod(await TaxRuleSet.LoadAsync(db, cancellationToken), period);

        // QA 15: un PFA fără CIF nu intră în lot; apare ca alertă de profil în lista lunii.
        List<ScopePfa> pfas = [.. (await AccountingScope.InPeriodAsync(db, period, cancellationToken, parameters.PfaId)).Where(p => p.HasCui)];
        if (job.Type == BackgroundJobType.GenerateDeclarations)
        {
            List<Guid> ready = await db.PfaMonthChecks
                .Where(c => c.Period == period && c.Status == PfaMonthStatus.Ready)
                .Select(c => c.PfaRegistrationId)
                .ToListAsync(cancellationToken);
            // Și PFA-urile cu o parte din declarații: una amânată (D100 până la certificat sau confirmare) se
            // generează acum. Generarea sare peste tipurile care există deja.
            int monthly = DeclarationTypes.Monthly.Count;
            List<Guid> complete = [.. (await db.Declarations
                    .Where(d => d.Period == period)
                    .Select(d => new { d.PfaRegistrationId, d.Type })
                    .ToListAsync(cancellationToken))
                .GroupBy(d => d.PfaRegistrationId)
                .Where(g => g.Select(d => d.Type).Distinct().Count() >= monthly)
                .Select(g => g.Key)];
            pfas = [.. pfas.Where(p => ready.Contains(p.Id) && !complete.Contains(p.Id))];
        }
        else if (job.Type == BackgroundJobType.ValidateDeclarations)
        {
            List<Guid> generated = await GeneratedVersions(period).Select(v => v.Declaration.PfaRegistrationId).Distinct().ToListAsync(cancellationToken);
            pfas = [.. pfas.Where(p => generated.Contains(p.Id))];
        }
        else if (job.Type != BackgroundJobType.ProcessPeriod)
        {
            job.Status = BackgroundJobStatus.Failed;
            results.Errors.Add(new JobResultItem(null, null, "Tipul de job nu e disponibil încă."));
            job.ResultJson = AccountingJson.Serialize(results);
            job.FinishedAtUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }

        job.Status = BackgroundJobStatus.Running;
        job.ProgressTotal = pfas.Count;
        job.ProgressDone = 0;
        await db.SaveChangesAsync(cancellationToken);

        foreach (ScopePfa pfa in pfas)
        {
            (bool ok, string message) = job.Type switch
            {
                BackgroundJobType.ProcessPeriod => await ProcessAsync(pfa, period, settings, cancellationToken),
                BackgroundJobType.ValidateDeclarations => await ValidateAsync(pfa, period, job.CreatedByUserId, cancellationToken),
                _ => await GenerateAsync(pfa, period, settings, job.CreatedByUserId, cancellationToken),
            };

            (ok ? results.Results : results.Errors).Add(new JobResultItem(pfa.Id, pfa.Name, message));
            job.ProgressDone++;
            job.ResultJson = AccountingJson.Serialize(results);
            await db.SaveChangesAsync(cancellationToken);
        }

        job.Status = BackgroundJobStatus.Completed;
        job.FinishedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        return Result.Success();
    }

    /// <summary>Versiunile curente ale lunii care așteaptă validarea.</summary>
    private IQueryable<DeclarationVersion> GeneratedVersions(string period) =>
        db.DeclarationVersions.Where(v =>
            v.Declaration.Period == period &&
            v.Status == DeclarationStatus.Generated &&
            v.VersionNo == v.Declaration.Versions.Max(other => other.VersionNo));

    private async Task<(bool Ok, string Message)> ValidateAsync(ScopePfa pfa, string period, Guid? userId, CancellationToken cancellationToken)
    {
        List<Guid> versions = await GeneratedVersions(period)
            .Where(v => v.Declaration.PfaRegistrationId == pfa.Id)
            .OrderBy(v => v.Declaration.Type)
            .Select(v => v.Id)
            .ToListAsync(cancellationToken);

        var summaries = new List<string>();
        bool allPassed = true;
        foreach (Guid versionId in versions)
        {
            Result<ValidationRun> run = await validator.ValidateAsync(versionId, userId, cancellationToken);
            allPassed &= run.IsSuccess && run.Value.Passed;
            summaries.Add(run.IsSuccess ? run.Value.Summary : run.Error.Description);
        }

        return (allPassed, string.Join(" ", summaries));
    }

    /// <summary>Deciziile D100 se reiau întâi: un certificat de rezidență pus după procesarea lunii contează.</summary>
    private async Task<(bool Ok, string Message)> GenerateAsync(ScopePfa pfa, string period, TaxEngineSettings settings, Guid? userId, CancellationToken cancellationToken)
    {
        await NonResident.NonResidentSync.SyncAsync(db, pfa.Id, cancellationToken);
        return await DeclarationGeneration.GenerateAsync(
            db, files, pfa, await MonthData.LoadAsync(db, period, [pfa.Id], cancellationToken), settings, userId, cancellationToken);
    }

    private async Task<(bool Ok, string Message)> ProcessAsync(ScopePfa pfa, string period, TaxEngineSettings settings, CancellationToken cancellationToken)
    {
        List<Guid> queued = await db.PlatformDocuments
            .Where(d => d.PfaRegistrationId == pfa.Id && d.Period == period && d.Status == PlatformDocumentStatus.Extracting)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);
        foreach (Guid id in queued)
        {
            await extraction.Handle(new RunPlatformDocumentExtractionCommand(id), cancellationToken);
        }

        // F20: plățile către nerezidenți ale PFA-ului și deciziile lor, înainte de calculul lunii.
        await NonResident.NonResidentSync.SyncAsync(db, pfa.Id, cancellationToken);
        MonthData data = await MonthData.LoadAsync(db, period, [pfa.Id], cancellationToken);
        PreCheckResult result = PreCheck.Evaluate(pfa, data, settings);
        await PreCheck.SaveAsync(db, pfa.Id, period, result, cancellationToken);

        // Rectificări: o lună cu declarație acceptată, cu date schimbate între timp, primește task cu diff-ul.
        if (result.IsReady)
        {
            await Declarations.RectificationTasks.CheckAsync(db, pfa, data, settings, cancellationToken);
        }

        // F04: fără art. 317 activ, declarațiile UE se opresc și PFA-ul intră în onboarding fiscal: task D700.
        if (vatRegistration is not null && result.Reasons.Any(reason => reason.StartsWith(MonthlyTaxEngine.Art317Missing, StringComparison.Ordinal)))
        {
            await vatRegistration.EnsureRequestedAsync(pfa.Id, null, cancellationToken);
        }

        string status = result.Status switch
        {
            PfaMonthStatus.Ready => "Gata",
            PfaMonthStatus.MissingDocuments => "Document lipsă",
            _ => "Necesită verificare",
        };
        return (true, result.Reasons.Count > 0 ? $"{status}: {result.Reasons[0]}" : status);
    }
}

/// <summary><c>GET /accounting/jobs/{jobId}</c></summary>
public sealed record GetJobQuery(Guid JobId) : IQuery<JobDto>;

internal sealed class GetJobQueryHandler(IApplicationDbContext db) : IQueryHandler<GetJobQuery, JobDto>
{
    public async Task<Result<JobDto>> Handle(GetJobQuery query, CancellationToken cancellationToken)
    {
        BackgroundJob? job = await db.BackgroundJobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == query.JobId, cancellationToken);
        if (job is null)
        {
            return Result.Failure<JobDto>(Error.NotFound("Accounting.JobNotFound", "Jobul nu există."));
        }

        MonthJobResults results = AccountingJson.Deserialize(job.ResultJson, new MonthJobResults([], []));
        StoredFileRef? file = null;
        if (job.FileDocumentId is { } fileId &&
            await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == fileId, cancellationToken) is Document document)
        {
            file = new StoredFileRef(document.Id, document.OriginalFileName, document.ContentType, document.FileSize, string.Empty);
        }

        return new JobDto(
            job.Id,
            job.Type,
            job.Status,
            new JobProgress(job.ProgressDone, job.ProgressTotal),
            results.Results,
            results.Errors,
            job.CreatedAtUtc,
            job.FinishedAtUtc,
            file);
    }
}

/// <summary><c>POST /accounting/periods/{period}/confirm-clean-documents</c> (Decizii pct. 4).</summary>
public sealed record ConfirmCleanDocumentsCommand(string Period) : ICommand<ConfirmBulkResult>;

/// <summary>
/// Confirmă în bloc documentele lunii care așteaptă doar confirmarea (toate verificările trecute),
/// pe toate PFA-urile, apoi reface pre-check-ul celor atinse.
/// </summary>
internal sealed class ConfirmCleanDocumentsCommandHandler(IApplicationDbContext db, IUserContext userContext, IOptions<AccountingOptions> options)
    : ICommandHandler<ConfirmCleanDocumentsCommand, ConfirmBulkResult>
{
    public async Task<Result<ConfirmBulkResult>> Handle(ConfirmCleanDocumentsCommand command, CancellationToken cancellationToken)
    {
        if (!PlatformDocumentSupport.IsValidPeriod(command.Period))
        {
            return Result.Failure<ConfirmBulkResult>(AccountingErrors.InvalidPeriod);
        }

        List<Guid> scope = [.. (await AccountingScope.InPeriodAsync(db, command.Period, cancellationToken)).Select(p => p.Id)];
        List<PlatformDocument> pending = await db.PlatformDocuments
            .Where(d => d.Period == command.Period && scope.Contains(d.PfaRegistrationId) && d.Status == PlatformDocumentStatus.PendingConfirmation)
            .ToListAsync(cancellationToken);

        var confirmed = new List<Guid>();
        var skipped = new List<SkippedItem>();
        foreach (PlatformDocument document in pending)
        {
            Result<IReadOnlyList<DocumentCheck>> result = await PlatformDocumentConfirmation.ConfirmAsync(
                db, document, userContext.UserId, options.Value, "Confirmare în bloc a documentelor fără probleme", cancellationToken);
            if (result.IsSuccess)
            {
                confirmed.Add(document.Id);
            }
            else
            {
                skipped.Add(new SkippedItem(document.Id, result.Error.Description));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        foreach (Guid pfaId in pending.Select(d => d.PfaRegistrationId).Distinct())
        {
            await PreCheck.RefreshIfProcessedAsync(db, pfaId, command.Period, options.Value, cancellationToken);
        }

        return new ConfirmBulkResult(confirmed, skipped);
    }
}
