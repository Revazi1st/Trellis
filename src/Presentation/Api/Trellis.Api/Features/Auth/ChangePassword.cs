using Microsoft.AspNetCore.Http.HttpResults;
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
        // A filter that asks for a recent, stronger sign-in joins here (ADR-0007's amendment on password change, "Step-up").
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025): the account changed under the request.
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Change the caller's password and revoke every live refresh token they hold")
        .WithDescription(
            "Verifies the current password (a wrong one counts toward the account lockout), sets the new one and revokes every live refresh token of the caller, "
            + "then returns a new access + refresh token pair so that this client stays signed in. Access tokens issued earlier stay valid until they expire. "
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
