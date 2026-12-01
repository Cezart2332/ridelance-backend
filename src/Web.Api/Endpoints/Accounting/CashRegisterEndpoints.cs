using System.Globalization;
using Application.Abstractions.Messaging;
using Application.Accounting.CashRegister;
using Application.Accounting.Ledger;
using Microsoft.AspNetCore.Mvc;
using SharedKernel;
using Web.Api.Extensions;
using Web.Api.Infrastructure;

namespace Web.Api.Endpoints.Accounting;

/// <summary>
/// „Casă de marcat” a PFA-ului: rapoartele Z declarate de el și închiderea lunii cu raportul MF. Fiecare
/// rută lucrează pe PFA-ul utilizatorului logat și întoarce starea întreagă.
/// </summary>
internal sealed class CashRegisterEndpoints : IEndpoint
{
    private const int MaxMonthFiles = 10;

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("pfa/cash-register")
            .RequireAuthorization()
            .WithTags(Tags.Accounting);

        group.MapGet(string.Empty, async (IQueryHandler<GetClientCashRegisterQuery, ClientCashRegister> handler, CancellationToken ct) =>
            (await handler.Handle(new GetClientCashRegisterQuery(), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapPost("activate", async (ICommandHandler<ActivateClientCashRegisterCommand, ClientCashRegister> handler, CancellationToken ct) =>
            (await handler.Handle(new ActivateClientCashRegisterCommand(), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapPost("z-reports", (
            [FromForm] string date, [FromForm] string number, [FromForm] string cash, IFormFile? file,
            ICommandHandler<SaveClientZReportCommand, ClientCashRegister> handler, CancellationToken ct) =>
            SaveAsync(null, date, number, cash, file, handler, ct))
            .DisableAntiforgery();

        group.MapPut("z-reports/{id:guid}", (
            Guid id, [FromForm] string date, [FromForm] string number, [FromForm] string cash, IFormFile? file,
            ICommandHandler<SaveClientZReportCommand, ClientCashRegister> handler, CancellationToken ct) =>
            SaveAsync(id, date, number, cash, file, handler, ct))
            .DisableAntiforgery();

        group.MapDelete("z-reports/{id:guid}", async (Guid id, ICommandHandler<DeleteClientZReportCommand, ClientCashRegister> handler, CancellationToken ct) =>
            (await handler.Handle(new DeleteClientZReportCommand(id), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapPut("months/{period}", async (
            string period, [FromForm] string cash, [FromForm] IFormFileCollection files,
            ICommandHandler<CloseClientCashMonthCommand, ClientCashRegister> handler, CancellationToken ct) =>
        {
            if (!TryCash(cash, out decimal amount) || files.Count > MaxMonthFiles)
            {
                return Invalid("Selectează luna și introdu o sumă validă (maximum 10 fișiere).");
            }

            List<LedgerUpload> uploads = [];
            foreach (IFormFile file in files)
            {
                uploads.Add(await ReadAsync(file, ct));
            }

            return (await handler.Handle(new CloseClientCashMonthCommand(period, amount, uploads), ct)).Match(Results.Ok, CustomResults.Problem);
        })
        .DisableAntiforgery();
    }

    private static async Task<IResult> SaveAsync(
        Guid? id, string date, string number, string cash, IFormFile? file,
        ICommandHandler<SaveClientZReportCommand, ClientCashRegister> handler, CancellationToken cancellationToken)
    {
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateOnly day) || !TryCash(cash, out decimal amount))
        {
            return Invalid("Verifică data, numărul Z și suma (maximum două zecimale).");
        }

        LedgerUpload? upload = file is null ? null : await ReadAsync(file, cancellationToken);
        return (await handler.Handle(new SaveClientZReportCommand(id, day, number, amount, upload), cancellationToken))
            .Match(Results.Ok, CustomResults.Problem);
    }

    /// <summary>Suma vine cu punct zecimal, fără separatori de mii.</summary>
    private static bool TryCash(string value, out decimal amount) =>
        decimal.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out amount);

    private static IResult Invalid(string detail) =>
        Results.Problem(title: "CashRegister.Invalid", detail: detail, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<LedgerUpload> ReadAsync(IFormFile file, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, cancellationToken);
        return new LedgerUpload(file.FileName, file.ContentType, buffer.ToArray());
    }
}
