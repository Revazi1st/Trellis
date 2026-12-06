using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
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
        // Moves the account's cut-off: a stolen session must not be able to end the owner's, so it asks for a recent sign-in.
        .RequireStepUp()
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Sign out everywhere: invalidate all of the caller's refresh tokens")
        .WithDescription(
            "Ends every session of the caller, on all devices and this one included: the account's sessions end at a cut-off, which also ends a refresh in flight, and every live refresh token is revoked. "
            + "Needs a recent sign-in (within Authentication:StepUpMinutes, made with the second factor when the account has one), else 401 Auth.StepUpRequired with an insufficient_user_authentication challenge; "
            + "an access token issued before the account's sessions were last ended is answered 401 Auth.Unauthenticated. "
            + "Use after a suspected token compromise; changing the password does it by itself.");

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
