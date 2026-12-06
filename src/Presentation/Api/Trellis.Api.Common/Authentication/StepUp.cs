using System.Globalization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Trellis.Api.Common.Http;
using Trellis.Api.Common.Results;
using Trellis.Application.Abstractions;
using Trellis.Application.Features.Auth;
using Trellis.Application.Options;

namespace Trellis.Api.Common.Authentication;

/// <summary>What an endpoint under step-up asks of the caller's session, beyond a valid token (<see cref="StepUpPolicy"/>).</summary>
public enum StepUpRequirement
{
    /// <summary>A session of the account's current epoch, and nothing more: a token from before the account's cut-off is refused.</summary>
    None,

    /// <summary>A sign-in within <c>Authentication:StepUpMinutes</c>, by the second factor when the account has one.</summary>
    RecentSignIn,

    /// <summary>
    /// No second factor on the account, or a sign-in within the window by it: for an endpoint whose body already carries
    /// the password, where asking for the password first would be the same proof twice.
    /// </summary>
    SecondFactorIfEnrolled,
}

/// <summary>
/// The mark of an endpoint under step-up, with its requirement: what the filter reads and what
/// <c>EndpointMetadataTests.StepUpEndpoints</c> holds to its table. It arrives only with the filter, through
/// <see cref="StepUpExtensions.RequireStepUp"/> or <see cref="StepUpExtensions.RequireCurrentSession"/> (the
/// constructor and the filter are not public), so an endpoint that carries one carries the other.
/// </summary>
public sealed class StepUpMetadata
{
    internal StepUpMetadata(StepUpRequirement requirement) => Requirement = requirement;

    public StepUpRequirement Requirement { get; }
}

/// <summary>
/// Step-up, decided before the handler runs (after authentication, authorization and the rate limiter, which are
/// middleware), so a refusal costs no lockout strike. In order:
/// <list type="number">
/// <item>No user id, a token that says nothing of its session, no such account, or a session epoch that is not the
/// account's (the token is from before the account's cut-off): 401 <c>Auth.Unauthenticated</c> with
/// <c>Bearer error="invalid_token"</c>, the answer to any token the API no longer accepts.</item>
/// <item>The endpoint's requirement not satisfied: 401 <see cref="AuthErrors.StepUpRequired"/> with RFC 9470's challenge,
/// <c>insufficient_user_authentication</c>, which says what is missing and the window in seconds (<c>max_age</c>). The
/// description is one of two constants and the header holds nothing a caller sent.</item>
/// <item>Otherwise the endpoint runs.</item>
/// </list>
/// The account is read once per request (<see cref="IIdentityService.GetSessionFactsAsync"/>, one projection), and the
/// verdict is <see cref="StepUpPolicy"/>'s, which the step-up status query shares.
/// </summary>
internal sealed class StepUpFilter : IEndpointFilter
{
    internal const string NotRecentDescription = "A more recent sign-in is required";

    internal const string NoSecondFactorDescription = "A sign-in with a second factor is required";

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpContext http = context.HttpContext;
        StepUpRequirement requirement = http.GetEndpoint()?.Metadata.GetMetadata<StepUpMetadata>()?.Requirement
                                        ?? StepUpRequirement.RecentSignIn;
        ICurrentUser currentUser = http.RequestServices.GetRequiredService<ICurrentUser>();
        IIdentityService identity = http.RequestServices.GetRequiredService<IIdentityService>();
        TimeProvider timeProvider = http.RequestServices.GetRequiredService<TimeProvider>();
        AuthTokenOptions options = http.RequestServices.GetRequiredService<AuthTokenOptions>();

        if (currentUser is not { UserId: { } userId, Session: { } session }
            || await identity.GetSessionFactsAsync(userId, http.RequestAborted) is not { } account)
        {
            return await RefuseTheTokenAsync(http);
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        TimeSpan window = TimeSpan.FromMinutes(options.StepUpMinutes);
        StepUpStatus status = StepUpPolicy.Evaluate(session, account, now, window);

        if (!status.Current)
        {
            // The token is from before the account's cut-off: no valid token here, however recent its sign-in.
            return await RefuseTheTokenAsync(http);
        }

        bool satisfied = requirement switch
        {
            StepUpRequirement.None => true,
            StepUpRequirement.RecentSignIn => status.RecentSignIn,
            StepUpRequirement.SecondFactorIfEnrolled => status.SecondFactorIfEnrolled,
            _ => false,
        };

        if (satisfied)
        {
            return await next(context);
        }

        // Current, and short of the requirement: either the sign-in is not recent, or it is but without the second factor.
        string description = StepUpPolicy.IsRecent(session, now, window) ? NoSecondFactorDescription : NotRecentDescription;
        http.Response.Headers.WWWAuthenticate = string.Create(
            CultureInfo.InvariantCulture,
            $"{JwtBearerDefaults.AuthenticationScheme} error=\"insufficient_user_authentication\", error_description=\"{description}\", max_age=\"{options.StepUpMinutes * 60}\"");
        return CustomResults.Problem(AuthErrors.StepUpRequired);
    }

    /// <summary>The bearer challenge's own answer to a token the API does not accept, written the way the challenge writes it.</summary>
    private static async ValueTask<object?> RefuseTheTokenAsync(HttpContext http)
    {
        http.Response.Headers.WWWAuthenticate = $"{JwtBearerDefaults.AuthenticationScheme} error=\"invalid_token\"";
        await http.WriteProblemAsync(ProblemCatalog.Unauthenticated);
        return TypedResults.Empty;
    }
}

public static class StepUpExtensions
{
    /// <summary>
    /// Puts the endpoint under step-up: the caller must have signed in recently (<c>Authentication:StepUpMinutes</c>),
    /// by the second factor when the account has one, or, with <see cref="StepUpRequirement.SecondFactorIfEnrolled"/>,
    /// only the second factor when one is enrolled. Call it after the endpoint's authorization (and its rate limit), and
    /// give the endpoint its row in <c>EndpointMetadataTests.StepUpEndpoints</c>.
    /// </summary>
    public static RouteHandlerBuilder RequireStepUp(
        this RouteHandlerBuilder builder, StepUpRequirement requirement = StepUpRequirement.RecentSignIn)
        => builder
            .AddEndpointFilter<StepUpFilter>()
            .WithMetadata(new StepUpMetadata(requirement));

    /// <summary>
    /// The filter's first check alone: a token from before the account's cut-off is refused as under step-up
    /// (<see cref="StepUpRequirement.None"/>), for an endpoint that reports on the session rather than changes the account.
    /// </summary>
    public static RouteHandlerBuilder RequireCurrentSession(this RouteHandlerBuilder builder)
        => builder.RequireStepUp(StepUpRequirement.None);
}
