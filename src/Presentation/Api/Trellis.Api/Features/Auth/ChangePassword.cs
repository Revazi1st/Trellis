using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Hardening;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.ChangePassword;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class ChangePassword : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/change-password", Handle)
        .RequireAuthorization()
        // A guessable credential (the current password), so the strict limiter: per user here, since the caller is signed in.
        .RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)
        // The body carries the current password, so only the second factor is asked for, and only when the account has one.
        .RequireStepUp(StepUpRequirement.SecondFactorIfEnrolled)
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025): the account changed under the request.
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Change the caller's password and revoke every live refresh token they hold")
        .WithDescription(
            "Verifies the current password (a wrong one counts toward the account lockout), sets the new one and ends every session of the caller, a refresh in flight included (every live refresh token is revoked), "
            + "then returns a new access + refresh token pair so that this client stays signed in. Access tokens issued earlier stay valid until they expire, except on the endpoints that ask for a recent sign-in. "
            + "On an account with a second factor it asks for a recent sign-in made with that factor (401 Auth.StepUpRequired with an insufficient_user_authentication challenge); on any other the current password is the proof. "
            + "An access token issued before the account's sessions were last ended is answered 401 Auth.Unauthenticated. "
            + "The endpoint asks for no permission: its 403 is a locked account, Auth.AccountLockedOut. "
            + "Rate limited more strictly than the rest of the API, per user.");

    private static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> Handle(
        ChangePasswordRequest request,
        ICommandHandler<ChangePasswordCommand, Trellis.Application.Features.Auth.AuthTokens> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ChangePasswordCommand(request.CurrentPassword, request.NewPassword), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TokenResponse(result.Value.AccessToken, result.Value.RefreshToken, result.Value.ExpiresInSeconds))
            : CustomResults.Problem(result.Error);
    }
}
