using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using SharedKernel;

namespace Application.Payments.ApplyCheckoutDiscount;

/// <summary>
/// Codul de reducere scris în ecranul de plată. Câmpul din formularul Stripe stă ascuns pe ecranele
/// înguste (telefon, coloana de plată), deci îl cerem noi și spunem și de ce nu merge un cod.
/// </summary>
/// <param name="ClientSecret">Secretul plății deschise: cine îl are e cel care plătește.</param>
public sealed record ApplyCheckoutDiscountCommand(string ClientSecret, string Code) : ICommand<DiscountedCheckout>;

public sealed record DiscountedCheckout(string ClientSecret, long? AmountTotalBani);

internal sealed class ApplyCheckoutDiscountCommandHandler(IStripeService stripeService)
    : ICommandHandler<ApplyCheckoutDiscountCommand, DiscountedCheckout>
{
    public async Task<Result<DiscountedCheckout>> Handle(ApplyCheckoutDiscountCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.Code))
        {
            return Result.Failure<DiscountedCheckout>(Error.Problem("Checkout.DiscountCodeMissing", "Scrie codul de reducere."));
        }

        if (string.IsNullOrWhiteSpace(command.ClientSecret))
        {
            return Result.Failure<DiscountedCheckout>(Closed);
        }

        CheckoutDiscountResult result = await stripeService.ApplyCheckoutDiscountAsync(command.ClientSecret.Trim(), command.Code.Trim(), cancellationToken);

        return result switch
        {
            { Outcome: CheckoutDiscountOutcome.Applied, ClientSecret: { } secret } => new DiscountedCheckout(secret, result.AmountTotalBani),
            { Outcome: CheckoutDiscountOutcome.CodeNotFound } => Result.Failure<DiscountedCheckout>(
                Error.Problem("Checkout.DiscountCodeInvalid", "Codul de reducere nu e valid sau a expirat.")),
            { Outcome: CheckoutDiscountOutcome.AlreadyDiscounted } => Result.Failure<DiscountedCheckout>(
                Error.Problem("Checkout.AlreadyDiscounted", "Plata are deja reducerea pentru avansul plătit. Nu se cumulează cu un cod.")),
            { Outcome: CheckoutDiscountOutcome.AmountTooSmall } => Result.Failure<DiscountedCheckout>(
                Error.Problem("Checkout.DiscountAmountTooSmall", "Cu acest cod ar rămâne de plată sub 2 lei, iar Stripe nu încasează sume atât de mici. Cere un alt cod.")),
            { Outcome: CheckoutDiscountOutcome.NotEligible } => Result.Failure<DiscountedCheckout>(
                Error.Problem("Checkout.DiscountNotEligible", "Codul de reducere nu se poate folosi la plata aceasta.")),
            _ => Result.Failure<DiscountedCheckout>(Closed),
        };
    }

    private static Error Closed =>
        Error.Conflict("Checkout.Closed", "Plata nu mai e deschisă. Întoarce-te și pornește-o din nou.");
}
