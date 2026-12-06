using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Outbox;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Outbox.GetOutboxSummary;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Outbox;

internal sealed class GetOutboxSummary : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapGet("outbox", Handle)
        .RequirePermission(Permissions.Outbox.Operate)
        .WithTags(OutboxEndpoints.Tag)
        .WithSummary("Read the outbox's backlog")
        .WithDescription(
            "The outbox's backlog: messages still to dispatch, when the oldest of them was raised, and how many were dead-lettered. With multi-tenancy, the caller's tenant's messages.");

    private static async Task<Results<Ok<OutboxSummaryDto>, ProblemHttpResult>> Handle(
        IQueryHandler<GetOutboxSummaryQuery, OutboxSummary> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetOutboxSummaryQuery(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(result.Value.ToDto())
            : CustomResults.Problem(result.Error);
    }
}
