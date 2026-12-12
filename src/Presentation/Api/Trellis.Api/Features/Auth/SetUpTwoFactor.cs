using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth.SetUpTwoFactor;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class SetUpTwoFactor : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/two-factor/setup", Handle)
        .RequireAuthorization()
        // Starts a change of the account's sign-in: a stolen session must not be able to, so it asks for a recent sign-in.
        .RequireStepUp()
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025): a factor already on.
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Start setting up an authenticator: answer a new key")
        .WithDescription(
            "Creates a new authenticator key for the caller, pending until POST auth/two-factor/confirm, and answers it once: sharedKey (base32, no padding) "
            + "and authenticatorUri (an otpauth:// address an authenticator app reads, usually from a QR code). Nothing changes at sign-in until the confirmation. "
            + "A second call replaces the pending key, and a code of the first no longer confirms. "
            + "409 Auth.TwoFactorAlreadyEnabled when an authenticator is already on. "
            + "Needs a recent sign-in (within Authentication:StepUpMinutes, made with the second factor when the account has one), else 401 Auth.StepUpRequired with an insufficient_user_authentication challenge.");

    private static async Task<Results<Ok<TwoFactorSetupResponse>, ProblemHttpResult>> Handle(
        ICommandHandler<SetUpTwoFactorCommand, TwoFactorSetup> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new SetUpTwoFactorCommand(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TwoFactorSetupResponse(result.Value.SharedKey, result.Value.AuthenticatorUri))
            : CustomResults.Problem(result.Error);
    }
}
