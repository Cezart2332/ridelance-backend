using Application.Abstractions.Anaf;
using Application.Abstractions.Data;
using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using Application.Accounting.Anaf;
using Domain.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SharedKernel;

namespace Application.Payments.Invoicing;

/// <summary>Setările facturării proprii și dacă se poate trimite în SPV pe CUI-ul firmei.</summary>
/// <param name="SpvAccess">Conexiunea ANAF vede CUI-ul firmei; <c>null</c> = nu s-a putut verifica.</param>
/// <param name="VatPayer">Cum apare firma azi în registrul ANAF; factura e făcută pentru neplătitor.</param>
public sealed record RidelanceInvoicingStatus(
    bool Enabled,
    string? Series,
    bool SendToSpv,
    DateOnly? StartDate,
    string CompanyName,
    string Cui,
    bool? SpvAccess,
    string? SpvError,
    bool? VatPayer);

public sealed record GetRidelanceInvoicingStatusQuery : IQuery<RidelanceInvoicingStatus>;

internal sealed class GetRidelanceInvoicingStatusQueryHandler(
    AnafEFacturaService anaf,
    IAnafEFacturaClient client,
    ICompanyLookupService companies,
    IOptions<RidelanceInvoiceOptions> options) : IQueryHandler<GetRidelanceInvoicingStatusQuery, RidelanceInvoicingStatus>
{
    public async Task<Result<RidelanceInvoicingStatus>> Handle(GetRidelanceInvoicingStatusQuery query, CancellationToken cancellationToken)
    {
        RidelanceInvoiceOptions settings = options.Value;
        (bool? access, string? error) = await AccessAsync(settings.Cui, cancellationToken);
        CompanyLookupResult? company = await companies.FindByCuiAsync(settings.Cui, cancellationToken);
        return new RidelanceInvoicingStatus(
            settings.Enabled, settings.Enabled ? settings.Series : null, settings.SendToSpv, settings.StartDate,
            settings.CompanyName, settings.Cui, access, error, company?.VatPayer);
    }

    /// <summary>O citire din SPV-ul firmei: fără drept, ANAF o refuză. Nu trimite nimic.</summary>
    private async Task<(bool? Access, string? Error)> AccessAsync(string cui, CancellationToken cancellationToken)
    {
        Result<string> token = await anaf.AccessTokenAsync(cancellationToken);
        if (token.IsFailure)
        {
            return (null, token.Error.Description);
        }

        DateTime now = DateTime.UtcNow;
        Result<EFacturaPage> page = await client.ListMessagesAsync(token.Value, cui, now.AddDays(-1), now, 1, cancellationToken);
        if (page.IsFailure)
        {
            return (null, page.Error.Description);
        }

        return (page.Value.Error is null, page.Value.Error);
    }
}

public sealed record InvoiceFile(byte[] Content, string ContentType, string FileName);

public enum InvoiceFileKind
{
    Pdf,
    Xml,
    Archive,
}

public sealed record GetRidelanceInvoiceFileQuery(Guid InvoiceId, InvoiceFileKind Kind) : IQuery<InvoiceFile>;

internal sealed class GetRidelanceInvoiceFileQueryHandler(
    IApplicationDbContext db,
    IRidelanceInvoicePdf pdf,
    IOptions<RidelanceInvoiceOptions> options) : IQueryHandler<GetRidelanceInvoiceFileQuery, InvoiceFile>
{
    public async Task<Result<InvoiceFile>> Handle(GetRidelanceInvoiceFileQuery query, CancellationToken cancellationToken)
    {
        IssuedInvoice? invoice = await db.IssuedInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == query.InvoiceId, cancellationToken);
        if (invoice is null)
        {
            return Result.Failure<InvoiceFile>(RidelanceInvoiceErrors.NotFound);
        }

        if (invoice.Provider != InvoiceProvider.Ridelance)
        {
            return Result.Failure<InvoiceFile>(RidelanceInvoiceErrors.NotOurs);
        }

        IssuedInvoice? original = invoice.StornoOfInvoiceId is { } id
            ? await db.IssuedInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, cancellationToken)
            : null;
        string name = $"Factura_{invoice.SeriesName}_{invoice.Number}";
        switch (query.Kind)
        {
            case InvoiceFileKind.Pdf:
                return new InvoiceFile(pdf.Render(invoice, original), "application/pdf", $"{name}.pdf");
            case InvoiceFileKind.Archive:
                return invoice.SpvArchive is null
                    ? Result.Failure<InvoiceFile>(RidelanceInvoiceErrors.NotFound)
                    : new InvoiceFile(invoice.SpvArchive, "application/zip", $"{name}_ANAF.zip");
            default:
                break;
        }

        // Cel trimis, dacă a plecat; altfel cel care ar pleca.
        if (invoice.SpvXml is null && InvoiceAddress.Create(invoice.ClientAddress, invoice.ClientCity, invoice.ClientCounty) is null)
        {
            return Result.Failure<InvoiceFile>(RidelanceInvoiceErrors.AddressIncomplete);
        }

        string xml = invoice.SpvXml ?? InvoiceUbl.Build(options.Value, invoice, original);
        return new InvoiceFile(System.Text.Encoding.UTF8.GetBytes(xml), "application/xml", $"{name}.xml");
    }
}

/// <summary>Cum arată factura, cu un client de exemplu. Nu consumă număr.</summary>
public sealed record PreviewRidelanceInvoiceQuery : IQuery<InvoiceFile>;

internal sealed class PreviewRidelanceInvoiceQueryHandler(RidelanceInvoiceIssuer issuer, IRidelanceInvoicePdf pdf) : IQueryHandler<PreviewRidelanceInvoiceQuery, InvoiceFile>
{
    public Task<Result<InvoiceFile>> Handle(PreviewRidelanceInvoiceQuery query, CancellationToken cancellationToken) =>
        Task.FromResult<Result<InvoiceFile>>(new InvoiceFile(pdf.Render(issuer.Sample()), "application/pdf", "Factura_exemplu.pdf"));
}

/// <summary>Rezultatul probei: XML-ul trecut prin validatorul public și, cerut, prin mediul de test ANAF.</summary>
public sealed record RidelanceInvoiceCheck(IReadOnlyList<string> XmlErrors, string? TestState, string? TestUploadId, string? TestError);

public sealed record CheckRidelanceInvoiceCommand(bool UploadToTest) : ICommand<RidelanceInvoiceCheck>;

internal sealed class CheckRidelanceInvoiceCommandHandler(
    RidelanceInvoiceIssuer issuer,
    IAnafInvoiceClient client,
    AnafEFacturaService anaf,
    IOptions<RidelanceInvoiceOptions> options) : ICommandHandler<CheckRidelanceInvoiceCommand, RidelanceInvoiceCheck>
{
    private const int StatusReads = 5;
    private static readonly TimeSpan StatusDelay = TimeSpan.FromSeconds(4);

    public async Task<Result<RidelanceInvoiceCheck>> Handle(CheckRidelanceInvoiceCommand command, CancellationToken cancellationToken)
    {
        IssuedInvoice sample = issuer.Sample();
        // Fiecare probă cu numărul ei: ANAF poate refuza același document de două ori.
        sample.SeriesName = "TEST";
        sample.Number = DateTime.UtcNow.ToString("yyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        string xml = InvoiceUbl.Build(options.Value, sample);
        Result<IReadOnlyList<string>> validation = await client.ValidateAsync(xml, cancellationToken);
        if (validation.IsFailure)
        {
            return Result.Failure<RidelanceInvoiceCheck>(validation.Error);
        }

        if (!command.UploadToTest || validation.Value.Count > 0)
        {
            return new RidelanceInvoiceCheck(validation.Value, null, null, null);
        }

        Result<string> token = await anaf.AccessTokenAsync(cancellationToken);
        if (token.IsFailure)
        {
            return Result.Failure<RidelanceInvoiceCheck>(token.Error);
        }

        AnafUpload upload = await client.UploadAsync(token.Value, options.Value.Cui, xml, false, true, cancellationToken);
        if (upload.Outcome != AnafUploadOutcome.Received)
        {
            return new RidelanceInvoiceCheck([], "Rejected", upload.UploadId, upload.Error);
        }

        string? error = null;
        for (int read = 0; read < StatusReads; read++)
        {
            await Task.Delay(StatusDelay, cancellationToken);
            Result<AnafUploadStatus> status = await client.StatusAsync(token.Value, upload.UploadId!, true, cancellationToken);
            error = status.IsFailure ? status.Error.Description : status.Value.Error;
            if (status.IsSuccess && status.Value.State != AnafUploadState.Processing)
            {
                return new RidelanceInvoiceCheck([], status.Value.State.ToString(), upload.UploadId, error);
            }
        }

        return new RidelanceInvoiceCheck([], "Processing", upload.UploadId, error);
    }
}

public sealed record SendRidelanceInvoiceCommand(Guid InvoiceId) : ICommand;

internal sealed class SendRidelanceInvoiceCommandHandler(RidelanceInvoiceDispatcher dispatcher) : ICommandHandler<SendRidelanceInvoiceCommand>
{
    public Task<Result> Handle(SendRidelanceInvoiceCommand command, CancellationToken cancellationToken) =>
        dispatcher.SendNowAsync(command.InvoiceId, cancellationToken);
}

public sealed record ConfirmRidelanceInvoiceCommand(Guid InvoiceId) : ICommand;

internal sealed class ConfirmRidelanceInvoiceCommandHandler(RidelanceInvoiceDispatcher dispatcher) : ICommandHandler<ConfirmRidelanceInvoiceCommand>
{
    public Task<Result> Handle(ConfirmRidelanceInvoiceCommand command, CancellationToken cancellationToken) =>
        dispatcher.ConfirmInSpvAsync(command.InvoiceId, cancellationToken);
}

public sealed record SetRidelanceInvoiceAddressCommand(Guid InvoiceId, string? Address, string? City, string? County) : ICommand;

internal sealed class SetRidelanceInvoiceAddressCommandHandler(RidelanceInvoiceDispatcher dispatcher) : ICommandHandler<SetRidelanceInvoiceAddressCommand>
{
    public Task<Result> Handle(SetRidelanceInvoiceAddressCommand command, CancellationToken cancellationToken) =>
        dispatcher.SetAddressAsync(command.InvoiceId, command.Address, command.City, command.County, cancellationToken);
}

public sealed record StornoRidelanceInvoiceCommand(Guid InvoiceId) : ICommand;

internal sealed class StornoRidelanceInvoiceCommandHandler(RidelanceInvoiceWriter writer) : ICommandHandler<StornoRidelanceInvoiceCommand>
{
    public async Task<Result> Handle(StornoRidelanceInvoiceCommand command, CancellationToken cancellationToken)
    {
        Result<IssuedInvoice> storno = await writer.StornoAsync(command.InvoiceId, cancellationToken);
        return storno.IsFailure ? Result.Failure(storno.Error) : Result.Success();
    }
}

public enum RidelanceInvoiceStep
{
    Email,
    Spv,
}

/// <summary>Un pas al jobului de fundal.</summary>
public sealed record RunRidelanceInvoiceStepCommand(RidelanceInvoiceStep Step) : ICommand;

internal sealed class RunRidelanceInvoiceStepCommandHandler(RidelanceInvoiceDispatcher dispatcher) : ICommandHandler<RunRidelanceInvoiceStepCommand>
{
    public async Task<Result> Handle(RunRidelanceInvoiceStepCommand command, CancellationToken cancellationToken)
    {
        if (command.Step == RidelanceInvoiceStep.Email)
        {
            await dispatcher.SendEmailsAsync(cancellationToken);
        }
        else
        {
            await dispatcher.RunSpvAsync(DateTime.UtcNow, cancellationToken);
        }

        return Result.Success();
    }
}
