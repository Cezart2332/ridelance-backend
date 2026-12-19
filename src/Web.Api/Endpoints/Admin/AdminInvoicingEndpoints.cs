using Application.Abstractions.Messaging;
using Application.Payments.Invoicing;
using Infrastructure.Authorization;
using SharedKernel;
using Web.Api.Extensions;
using Web.Api.Infrastructure;

namespace Web.Api.Endpoints.Admin;

/// <summary>Facturile RIDElance: setările, fișierele și drumul prin SPV. Lista e comună cu Oblio.</summary>
internal sealed class AdminInvoicingEndpoints : IEndpoint
{
    public sealed record AddressRequest(string? Address, string? City, string? County);

    /// <param name="AmountBani">Gol: tot ce a rămas nestornat.</param>
    public sealed record StornoRequest(long? AmountBani);

    public sealed record CheckRequest(bool UploadToTest);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("admin/invoicing")
            .RequireAuthorization(Permissions.ViewServiceOrders)
            .WithTags(Tags.Admin);

        group.MapGet("status", async (IQueryHandler<GetRidelanceInvoicingStatusQuery, RidelanceInvoicingStatus> handler, CancellationToken ct) =>
            (await handler.Handle(new GetRidelanceInvoicingStatusQuery(), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapGet("preview", async (IQueryHandler<PreviewRidelanceInvoiceQuery, InvoiceFile> handler, CancellationToken ct) =>
            (await handler.Handle(new PreviewRidelanceInvoiceQuery(), ct)).Match(File, CustomResults.Problem));

        group.MapPost("check", async (CheckRequest request, ICommandHandler<CheckRidelanceInvoiceCommand, RidelanceInvoiceCheck> handler, CancellationToken ct) =>
            (await handler.Handle(new CheckRidelanceInvoiceCommand(request.UploadToTest), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapGet("invoices/{id:guid}/{kind}", async (Guid id, string kind, IQueryHandler<GetRidelanceInvoiceFileQuery, InvoiceFile> handler, CancellationToken ct) =>
            Enum.TryParse(kind, ignoreCase: true, out InvoiceFileKind parsed) && Enum.IsDefined(parsed)
                ? (await handler.Handle(new GetRidelanceInvoiceFileQuery(id, parsed), ct)).Match(File, CustomResults.Problem)
                : Results.NotFound());

        // Ce pleacă la ANAF sau schimbă o factură: doar cine gestionează conexiunea ANAF.
        RouteGroupBuilder manage = app.MapGroup("admin/invoicing/invoices/{id:guid}")
            .RequireAuthorization(Permissions.ManageAnaf)
            .WithTags(Tags.Admin);

        manage.MapPost("send", async (Guid id, ICommandHandler<SendRidelanceInvoiceCommand> handler, CancellationToken ct) =>
            (await handler.Handle(new SendRidelanceInvoiceCommand(id), ct)).Match(Results.NoContent, CustomResults.Problem));

        manage.MapPost("confirm", async (Guid id, ICommandHandler<ConfirmRidelanceInvoiceCommand> handler, CancellationToken ct) =>
            (await handler.Handle(new ConfirmRidelanceInvoiceCommand(id), ct)).Match(Results.NoContent, CustomResults.Problem));

        manage.MapPut("address", async (Guid id, AddressRequest request, ICommandHandler<SetRidelanceInvoiceAddressCommand> handler, CancellationToken ct) =>
            (await handler.Handle(new SetRidelanceInvoiceAddressCommand(id, request.Address, request.City, request.County), ct)).Match(Results.NoContent, CustomResults.Problem));

        manage.MapPost("storno", async (Guid id, StornoRequest? request, ICommandHandler<StornoRidelanceInvoiceCommand> handler, CancellationToken ct) =>
            (await handler.Handle(new StornoRidelanceInvoiceCommand(id, request?.AmountBani), ct)).Match(Results.NoContent, CustomResults.Problem));
    }

    private static IResult File(InvoiceFile file) => Results.File(file.Content, file.ContentType, file.FileName);
}
