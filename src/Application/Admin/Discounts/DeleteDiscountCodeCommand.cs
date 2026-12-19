using Application.Abstractions.Messaging;
using Application.Abstractions.Services;
using SharedKernel;

namespace Application.Admin.Discounts;

/// <summary>Șterge definitiv un cod de reducere. Cine îl folosește deja pe abonament păstrează reducerea.</summary>
public sealed record DeleteDiscountCodeCommand(string PromotionCodeId) : ICommand;

internal sealed class DeleteDiscountCodeCommandHandler(IStripeService stripeService) : ICommandHandler<DeleteDiscountCodeCommand>
{
    public async Task<Result> Handle(DeleteDiscountCodeCommand command, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(command.PromotionCodeId))
        {
            return Result.Failure(Error.Problem("Discount.IdMissing", "Codul de reducere nu a fost identificat."));
        }

        await stripeService.DeleteDiscountCodeAsync(command.PromotionCodeId, cancellationToken);
        return Result.Success();
    }
}
