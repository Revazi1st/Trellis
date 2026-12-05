using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Application.Features.Auth.RevokeSessions;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class RevokeSessions : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/revoke-all", Handle)
        .RequireAuthorization()
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Sign out everywhere: invalidate all of the caller's refresh tokens")
        .WithDescription(
            "Invalidates every live refresh token belonging to the caller, signing them out on all devices. Use after a suspected token compromise; changing the password does it by itself.");

    private static async Task<Results<NoContent, ProblemHttpResult>> Handle(
        ICommandHandler<RevokeSessionsCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new RevokeSessionsCommand(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.NoContent()
            : CustomResults.Problem(result.Error);
    }
}
