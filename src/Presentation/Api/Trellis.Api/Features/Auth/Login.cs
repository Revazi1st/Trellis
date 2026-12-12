using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Hardening;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.Login;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class Login : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/login", Handle)
        .AllowAnonymous()
        .RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)
        // Result statuses the shape cannot infer on an anonymous endpoint (ADR-0025): the transformer gives them the problem body.
        .Produces(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status403Forbidden)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Exchange credentials for an access + refresh token pair")
        .WithDescription(
            "Validates credentials and returns a short-lived access token plus a single-use refresh token. "
            + "On an account with two-factor authentication a right password alone is answered 401 Auth.SecondFactorRequired, with no token: "
            + "send the request again with twoFactorCode (a code from the authenticator app) or recoveryCode (one of the account's recovery codes, used once), never both (400). "
            + "A wrong code is 401 Auth.SecondFactorIncorrect and counts toward the account lockout as a wrong password does; its 403 is a locked account, Auth.AccountLockedOut. "
            + "Rate limited more strictly than the rest of the API.");

    private static async Task<Results<Ok<TokenResponse>, ProblemHttpResult>> Handle(
        LoginRequest request,
        ICommandHandler<LoginCommand, Trellis.Application.Features.Auth.AuthTokens> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new LoginCommand(request.Email, request.Password, request.TwoFactorCode, request.RecoveryCode), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TokenResponse(result.Value.AccessToken, result.Value.RefreshToken, result.Value.ExpiresInSeconds))
            : CustomResults.Problem(result.Error);
    }
}
