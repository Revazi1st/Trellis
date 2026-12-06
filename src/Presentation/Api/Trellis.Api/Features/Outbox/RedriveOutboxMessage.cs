using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Idempotency;
using Trellis.Api.Common.Results;
using Trellis.Application.Authorization;
using Trellis.Application.Features.Outbox.RedriveOutboxMessage;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Outbox;

internal sealed class RedriveOutboxMessage : IEndpoint
{
    // No If-Match: a dead letter hands out no version. The write is conditional on the row's lease, and a
    // repeat finds no dead letter (404); the same Idempotency-Key replays the first 204.
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("outbox/dead-letters/{id}/redrive", Handle)
        .RequirePermission(Permissions.Outbox.Operate)
        .RequireIdempotency()
        .WithTags(OutboxEndpoints.Tag)
        .WithSummary("Re-drive a dead-lettered message")
        .WithDescription(
            "Gives a dead-lettered message a fresh retry budget. Handlers that already succeeded for it are not run again. A message that is not dead-lettered answers 404.");

    private static async Task<Results<NoContent, ProblemHttpResult>> Handle(
        Guid id,
        ICommandHandler<RedriveOutboxMessageCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new RedriveOutboxMessageCommand(id), cancellationToken);

        return result.IsSuccess
            ? TypedResults.NoContent()
            : CustomResults.Problem(result.Error);
    }
}
