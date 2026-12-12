using Microsoft.AspNetCore.Http.HttpResults;
using Trellis.Api.Common.Endpoints;
using Trellis.Api.Common.Results;
using Trellis.Api.Contracts.Auth;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth.GetTwoFactorStatus;
using Trellis.SharedKernel.Messaging;

namespace Trellis.Api.Features.Auth;

internal sealed class GetTwoFactorStatus : IEndpoint
{
    public static RouteHandlerBuilder Map(IEndpointRouteBuilder app) => app
        .MapGet("auth/two-factor", Handle)
        .RequireAuthorization()
        .WithTags(AuthEndpoints.Tag)
        .WithSummary("Say whether the caller's account has an authenticator")
        .WithDescription(
            "Answers whether two-factor authentication is on (enabled), how many unused recovery codes are left (recoveryCodesLeft, 0 when it is off) "
            + "and whether a role of the account requires a second factor (required: until one is on, the account's sessions carry no permission). "
            + "It never answers the authenticator's key.");

    private static async Task<Results<Ok<TwoFactorStatusResponse>, ProblemHttpResult>> Handle(
        IQueryHandler<GetTwoFactorStatusQuery, TwoFactorStatus> handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.Handle(new GetTwoFactorStatusQuery(), cancellationToken);

        return result.IsSuccess
            ? TypedResults.Ok(new TwoFactorStatusResponse(result.Value.Enabled, result.Value.RecoveryCodesLeft, result.Value.Required))
            : CustomResults.Problem(result.Error);
    }
}
