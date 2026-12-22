using Application.Abstractions.Messaging;
using Application.Admin.DeveloperRewards;
using Infrastructure.Authorization;
using SharedKernel;
using Web.Api.Extensions;
using Web.Api.Infrastructure;

namespace Web.Api.Endpoints.Admin;

/// <summary>Recompensa developerului: calculul, data înțelegerii și trimestrele plătite. Doar ADMIN.</summary>
internal sealed class AdminDeveloperRewardsEndpoints : IEndpoint
{
    public sealed record StartRequest(DateOnly StartDate);

    public sealed record PayRequest(DateOnly PaidOn, long AmountBani);

    public void MapEndpoint(IEndpointRouteBuilder app)
    {
        RouteGroupBuilder group = app.MapGroup("admin/developer-rewards")
            .RequireAuthorization(Permissions.ManageDeveloperRewards)
            .WithTags(Tags.Admin);

        group.MapGet("", async (IQueryHandler<GetDeveloperRewardsQuery, DeveloperRewardsResponse> handler, CancellationToken ct) =>
            (await handler.Handle(new GetDeveloperRewardsQuery(), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapPut("start-date", async (StartRequest request, ICommandHandler<SetDeveloperRewardsStartCommand, DeveloperRewardsResponse> handler, CancellationToken ct) =>
            (await handler.Handle(new SetDeveloperRewardsStartCommand(request.StartDate), ct)).Match(Results.Ok, CustomResults.Problem));

        group.MapPost("quarters/{year:int}/{quarter:int}/pay", async (int year, int quarter, PayRequest request, ICommandHandler<PayDeveloperRewardsQuarterCommand, DeveloperRewardsResponse> handler, CancellationToken ct) =>
            (await handler.Handle(new PayDeveloperRewardsQuarterCommand(year, quarter, request.PaidOn, request.AmountBani), ct)).Match(Results.Ok, CustomResults.Problem));
    }
}
