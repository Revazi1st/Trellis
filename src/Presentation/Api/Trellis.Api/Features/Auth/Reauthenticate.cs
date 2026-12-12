using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Hardening;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.Reauthenticate;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class Reauthenticate : IEndpoint
{
    // Not under step-up: it is the way to satisfy it, and a password is a full proof, so it does not test the token's epoch.
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/reauthenticate", Handle)
        .RequireAuthorization()
        // A guessable credential (the password), so the strict limiter: per user here, since the caller is signed in.
        .RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Prove again who you are and get a fresh token pair")
        .WithDescription(
            "Verifies the signed-in caller's password again and returns a new access + refresh token pair: a new session, signed in now, which satisfies step-up "
            + "(the endpoints that change the account itself answer 401 Auth.StepUpRequired with an insufficient_user_authentication challenge to a sign-in that is not recent). "
            + "A wrong password is a 400 Auth.CurrentPasswordIncorrect at the field password and counts toward the account lockout; its 403 is a locked account, Auth.AccountLockedOut. "
            + "On an account with two-factor authentication a right password alone is a 400 Auth.TwoFactorCodeRequired at the field twoFactorCode: send it again with twoFactorCode or recoveryCode, never both; "
            + "a wrong one is a 400 Auth.TwoFactorCodeIncorrect at the field sent and counts toward the lockout. "
            + "The session the caller held is not ended: a client that replaces it logs the old one out. "
            + "Rate limited more strictly than the rest of the API, per user.");

    private static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> Handle(
        ReauthenticateRequest request,
        ICommandHandler<ReauthenticateCommand, Trellis.Application.Features.Auth.AuthTokens> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new ReauthenticateCommand(request.Password, request.TwoFactorCode, request.RecoveryCode), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TokenResponse(result.Value.AccessToken, result.Value.RefreshToken, result.Value.ExpiresInSeconds))
            : CustomResults.Problem(result.Error);
    }
}
