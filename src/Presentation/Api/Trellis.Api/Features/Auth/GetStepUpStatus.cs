using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Authentication;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Features.Auth.GetStepUpStatus;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class GetStepUpStatus : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapGet("auth/step-up", Handle)
        .RequireAuthorization()
        // The step-up filter's first check alone: a token from before the account's cut-off is answered as under step-up.
        .RequireCurrentSession()
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Say what the caller's session satisfies of step-up")
        .WithDescription(
            "Answers whether the caller's session holds a recent sign-in, made with the second factor when the account has one (recentSignIn), "
            + "whether it satisfies the endpoints that ask for the second factor only when one is enrolled (secondFactorIfEnrolled), "
            + "the window in seconds (maxAgeSeconds) and the ways this account can step up (factors), so a client can ask before it shows a form. "
            + "A refresh does not renew a sign-in. An access token issued before the account's sessions were last ended is answered 401 Auth.Unauthenticated with an invalid_token challenge.");

    private static async Task<Results<Ok<StepUpStatusResponse>, ProblemHttpResult>> Handle(
        IQueryHandler<GetStepUpStatusQuery, StepUpStatusResult> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetStepUpStatusQuery(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new StepUpStatusResponse(
                result.Value.Status.RecentSignIn, result.Value.Status.SecondFactorIfEnrolled, result.Value.MaxAgeSeconds, result.Value.Factors))
            : CustomResults.Problem(result.Error);
    }
}
