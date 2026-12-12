using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Hardening;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.RegenerateRecoveryCodes;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class RegenerateRecoveryCodes : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/two-factor/recovery-codes", Handle)
        .RequireAuthorization()
        // A guessable credential in the body (the password), so the strict limiter: per user here, since the caller is signed in.
        .RequireRateLimiting(ApiHardeningExtensions.AuthRateLimitPolicy)
        .RequireStepUp()
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025).
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Replace the caller's recovery codes with ten new ones, with the account's password")
        .WithDescription(
            "Verifies the account's password, then replaces every recovery code with ten new ones, shown this once; the old codes no longer sign in. Sessions are not ended. "
            + "A wrong password is a 400 Auth.CurrentPasswordIncorrect at the field password and counts toward the account lockout; its 403 is a locked account, Auth.AccountLockedOut. "
            + "409 Auth.TwoFactorNotEnabled when two-factor authentication is off, Concurrency.Conflict when the account changed under the request. "
            + "Needs a recent sign-in made with the second factor, else 401 Auth.StepUpRequired with an insufficient_user_authentication challenge. "
            + "Rate limited more strictly than the rest of the API, per user.");

    private static async Task<Results<Ok<RecoveryCodesResponse>, ProblemHttpResult>> Handle(
        RegenerateRecoveryCodesRequest request,
        ICommandHandler<RegenerateRecoveryCodesCommand, IReadOnlyList<string>> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new RegenerateRecoveryCodesCommand(request.Password), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new RecoveryCodesResponse(result.Value))
            : CustomResults.Problem(result.Error);
    }
}
