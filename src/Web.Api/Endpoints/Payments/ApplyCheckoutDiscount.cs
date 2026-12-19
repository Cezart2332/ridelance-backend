using Application.Abstractions.Messaging;
using Application.Payments.ApplyCheckoutDiscount;
using SharedKernel;
using Web.Api.Extensions;
using Web.Api.Infrastructure;

namespace Web.Api.Endpoints.Payments;

internal sealed class ApplyCheckoutDiscount : IEndpoint
{
    public sealed record Request(string? ClientSecret, string? Code);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        // Public, ca plata serviciilor fără cont: secretul plății, pe care îl are doar cine a
        // pornit-o, ține loc de autorizare.
        app.MapPost("payments/checkout-session/discount", async (
            Request request,
            ICommandHandler<ApplyCheckoutDiscountCommand, DiscountedCheckout> handler,
            CancellationToken cancellationToken) =>
        {
            Result<DiscountedCheckout> result = await handler.Handle(
                new ApplyCheckoutDiscountCommand(request.ClientSecret ?? string.Empty, request.Code ?? string.Empty),
                cancellationToken);

            return result.Match(Results.Ok, CustomResults.Problem);
        })
        .AllowAnonymous()
        .WithTags(Tags.Payments);
    }
}
