using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Hardening;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.ConfirmTwoFactor;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class ConfirmTwoFactor : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/two-factor/confirm", Handle)
        .RequireAuthorization()
        // A guessable credential in the body (the password), so the strict limiter: per user here, since the caller is signed in.
        .RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)
        .RequireStepUp()
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025).
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Turn two-factor authentication on with the account's password and a code of the pending key")
        .WithDescription(
            "Verifies the account's password, then the code against the key POST auth/two-factor/setup answered; only then turns two-factor authentication on, "
            + "answers ten recovery codes (shown this once: each signs in once in place of a code) and ends every other session of the caller, "
            + "with a new access + refresh token pair for this client, signed in now with both proofs. "
            + "A wrong password is a 400 Auth.CurrentPasswordIncorrect at the field password and counts toward the account lockout; its 403 is a locked account, Auth.AccountLockedOut. "
            + "A wrong code is a 400 Auth.TwoFactorCodeIncorrect at the field code and is not counted. "
            + "409 Auth.TwoFactorNotSetUp when no key is pending (or it was replaced meanwhile), Auth.TwoFactorAlreadyEnabled when one is on, Concurrency.Conflict when the account changed under the request. "
            + "Needs a recent sign-in (within Authentication:StepUpMinutes), else 401 Auth.StepUpRequired with an insufficient_user_authentication challenge. "
            + "Rate limited more strictly than the rest of the API, per user.");

    private static async Task<Results<Ok<TwoFactorEnabledResponse>, ProblemHttpResult>> Handle(
        ConfirmTwoFactorRequest request,
        ICommandHandler<ConfirmTwoFactorCommand, TwoFactorEnabledResult> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ConfirmTwoFactorCommand(request.Code, request.Password), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TwoFactorEnabledResponse(
                new TokenResponse(result.Value.Tokens.AccessToken, result.Value.Tokens.RefreshToken, result.Value.Tokens.ExpiresInSeconds),
                result.Value.RecoveryCodes))
            : CustomResults.Problem(result.Error);
    }
}
