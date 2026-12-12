using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Application.Features.Auth.DisableTwoFactor;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class DisableTwoFactor : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapPost("auth/two-factor/disable", Handle)
        .RequireAuthorization()
        // Removes a factor: a stolen session must not be able to, so it asks for a recent sign-in made with that factor.
        .RequireStepUp()
        // The one Result status the shape cannot infer on an endpoint without a route id (ADR-0025).
        .Produces(StatusCodes.Status409Conflict)
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Turn two-factor authentication off and end every session")
        .WithDescription(
            "Removes the authenticator and every recovery code and ends every session of the caller, this one included: the caller signs in again with the password alone. "
            + "409 Auth.TwoFactorNotEnabled when it is already off. "
            + "Needs a recent sign-in made with the second factor (within Authentication:StepUpMinutes), else 401 Auth.StepUpRequired with an insufficient_user_authentication challenge.");

    private static async Task<Results<NoContent, ProblemHttpResult>> Handle(
        ICommandHandler<DisableTwoFactorCommand> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new DisableTwoFactorCommand(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.NoContent()
            : CustomResults.Problem(result.Error);
    }
}
